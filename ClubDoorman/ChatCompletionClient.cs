using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace ClubDoorman;

/// <summary>
/// The one call we need from an OpenAI compatible API: a chat completion with a strict JSON schema.
/// Hand written on purpose, the first request through a full SDK loads about 80 MB of type metadata and JIT code for good.
/// </summary>
internal sealed class ChatCompletionClient(HttpClient http, Uri baseUrl, string apiKey, bool disableThinking = false)
{
    private const int MaxCompletionTokens = 2048;
    private static readonly JsonSerializerOptions WireOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };
    private static readonly JsonSerializerOptions VerdictOptions = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    private readonly Uri _url = new($"{baseUrl.AbsoluteUri.TrimEnd('/')}/chat/completions");

    /// <summary>Makes exactly one attempt; retries are up to the caller.</summary>
    /// <exception cref="HttpRequestException">The endpoint is unreachable.</exception>
    /// <exception cref="InvalidOperationException">The endpoint answered with an error.</exception>
    /// <exception cref="JsonException">The model answered with something other than the requested verdict.</exception>
    public async Task<T> Complete<T>(string model, IReadOnlyList<ChatMessage> messages, CancellationToken ct = default)
        where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _url)
        {
            Content = JsonContent.Create(
                new
                {
                    Model = model,
                    Messages = messages,
                    MaxCompletionTokens,
                    ResponseFormat = new
                    {
                        Type = "json_schema",
                        JsonSchema = new
                        {
                            typeof(T).Name,
                            Strict = true,
                            Schema = VerdictSchema<T>.Value,
                        },
                    },
                    ChatTemplateKwargs = disableThinking ? new { EnableThinking = false } : null,
                },
                options: WireOptions
            ),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        // Send a fixed-length JSON body rather than a chunked request.
        await request.Content.LoadIntoBufferAsync(ct);
        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        // not an HttpRequestException: that one means unreachable, which is routine, while a rejected request is a fault
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"LLM endpoint returned {(int)response.StatusCode}: {body}");

        // OpenRouter reports upstream failures as 200 with an error instead of choices
        if (JsonSerializer.Deserialize<CompletionResponse>(body, WireOptions)?.Choices is not [var choice, ..])
            throw new InvalidOperationException($"LLM endpoint returned no choices: {body}");
        return JsonSerializer.Deserialize<T>(choice.Message.Content ?? "", VerdictOptions)
            ?? throw new JsonException($"LLM returned no verdict: {body}");
    }

    private static class VerdictSchema<T>
    {
        public static readonly JsonElement Value = JsonSerializer.SerializeToElement(
            VerdictOptions.GetJsonSchemaAsNode(
                typeof(T),
                new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true, TransformSchemaNode = MakeStrict }
            )
        );

        // strict mode wants every property required and nothing else allowed
        private static JsonNode MakeStrict(JsonSchemaExporterContext context, JsonNode schema)
        {
            if (schema is JsonObject node && node["properties"] is JsonObject properties)
            {
                node["required"] = new JsonArray([.. properties.Select(x => (JsonNode)x.Key)]);
                node["additionalProperties"] = false;
            }
            return schema;
        }
    }

    private sealed record CompletionResponse(IReadOnlyList<Choice>? Choices);

    private sealed record Choice(AssistantMessage Message);

    private sealed record AssistantMessage(string? Content);
}

internal sealed record ChatMessage
{
    private ChatMessage(string role, object content)
    {
        Role = role;
        Content = content;
    }

    public string Role { get; }

    /// <summary>A string or a list of <see cref="ImagePart"/>, as the API takes either.</summary>
    public object Content { get; }

    public static ChatMessage System(string text) => new("system", text);

    public static ChatMessage User(string text) => new("user", text);

    public static ChatMessage UserImage(byte[] image, string mimeType, ImageDetail detail) =>
        new("user", new[] { new ImagePart(new ImageUrl($"data:{mimeType};base64,{Convert.ToBase64String(image)}", detail)) });
}

internal sealed record ImagePart(ImageUrl ImageUrl)
{
    public string Type { get; } = "image_url";
}

internal sealed record ImageUrl(string Url, ImageDetail Detail);

internal enum ImageDetail
{
    Low,
    High,
}

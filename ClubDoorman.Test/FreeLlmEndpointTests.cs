namespace ClubDoorman.Test;

/// <summary>
/// Talks to the real free-chat endpoint from DOORMAN_FREE_LLM_*: a local llama.cpp or whatever else speaks OpenAI.
/// Ignored when it is not configured, so CI stays green without one.
/// </summary>
public class FreeLlmEndpointTests
{
    [Test]
    public async Task FreeEndpoint_ScoresObviousSpamHigh()
    {
        var settings = Config.FreeLlmSettings.FromEnv();
        if (settings == null)
            Assert.Ignore("DOORMAN_FREE_LLM_URL is not set");

        var api = AiChecks.BuildFreeClient(settings!);
        var prompt = AiChecks.BuildSpamPrompt(
            "ИЩУ 3-4 человек в новую команду! Доход от 200$ в день, обучение бесплатно, пиши в лс +",
            "Чат: Про еду",
            null,
            null,
            false,
            null
        );

        var verdict = await api.Complete<AiChecks.SpamProbability>(settings!.Model, [ChatMessage.User(prompt.Text)]);

        TestContext.Out.WriteLine($"{verdict.Probability}: {verdict.Reason}");
        Assert.That(verdict.Probability, Is.GreaterThan(0.5));
    }
}

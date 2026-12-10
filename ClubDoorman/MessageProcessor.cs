using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace ClubDoorman;

internal enum CheckResult
{
    Pass,
    Suspicious,
    NoMoreAction,
}

internal enum AdminForwardFallbackMessageKind
{
    Text,
    Photo,
    Video,
}

internal sealed record AdminForwardFallbackMessage(
    AdminForwardFallbackMessageKind Kind,
    string? Text = null,
    string? FileId = null,
    string? Caption = null
);

internal class MessageProcessor
{
    private static readonly TimeSpan InChatCaptchaWait = TimeSpan.FromSeconds(30);
    private const string EmojiOnlyCheckPrompt = "Антиспам, у вас одни эмоджи в сообщении. Докажите что вы не бот.";
    private const string EmojiOnlyTimeoutReason = "В сообщении только эмоджи, пользователь не подтвердил что он не бот";
    private const string StickerSetLinkCheckPrompt =
        "Антиспам, в названии вашего стикерпака ссылка на бота или группу. Докажите что вы не бот.";
    private const string StickerSetLinkTimeoutReason =
        "В заголовке стикерпака есть ссылка на бота или группу, пользователь не подтвердил что он не бот";
    private const string RareTypographyNote =
        "99% людей не пользуются этой типографикой, возможно текст был сгенерирован LLM, или это цитата из печатного/журналистского издания";

    private static readonly TimeSpan[] NewcomerBanlistCheckAfterJoin =
    [
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(45),
        TimeSpan.FromHours(2),
        TimeSpan.FromHours(6),
        TimeSpan.FromHours(12),
        TimeSpan.FromHours(24),
    ];

    private readonly ITelegramBotClient _bot;
    private readonly ILogger<MessageProcessor> _logger;
    private readonly SpamHamClassifier _classifier;
    private readonly UserManager _userManager;
    private readonly BadMessageManager _badMessageManager;
    private readonly AiChecks _aiChecks;
    private readonly JevChecks _jevChecks;
    private readonly CaptchaManager _captchaManager;
    private readonly ConcurrentDictionary<long, int> _goodUserMessages = new();

    // ponytail: never pruned, one entry per user who ever tripped a free chat check - swap for a sweeping cache
    // if free chats ever grow enough for that to matter
    private readonly ConcurrentDictionary<(long ChatId, long UserId), DateTime> _freeChatWarnedAt = new();
    private readonly StatisticsReporter _statistics;
    private readonly Config _config;
    private readonly ReactionHandler _reactionHandler;
    private readonly AdminCommandHandler _adminCommandHandler;
    private readonly RecentMessagesStorage _recentMessagesStorage;
    private readonly ConcurrentDictionary<(long ChatId, long UserId), CancellationTokenSource> _newcomersOnWatch = new();
    private readonly HybridCache _hybridCache;
    private readonly SpamDeduplicationCache _spamDeduplicationCache;
    private readonly BioInviteTracker _bioInviteTracker;
    private readonly TelegramInvitePreviews _invitePreviews;
    private User? _me;

    public MessageProcessor(
        ITelegramBotClient bot,
        ILogger<MessageProcessor> logger,
        SpamHamClassifier classifier,
        UserManager userManager,
        BadMessageManager badMessageManager,
        AiChecks aiChecks,
        CaptchaManager captchaManager,
        StatisticsReporter statistics,
        Config config,
        ReactionHandler reactionHandler,
        AdminCommandHandler adminCommandHandler,
        RecentMessagesStorage recentMessagesStorage,
        HybridCache hybridCache,
        SpamDeduplicationCache spamDeduplicationCache,
        BioInviteTracker bioInviteTracker,
        TelegramInvitePreviews invitePreviews,
        JevChecks jevChecks
    )
    {
        _bot = bot;
        _logger = logger;
        _classifier = classifier;
        _userManager = userManager;
        _badMessageManager = badMessageManager;
        _aiChecks = aiChecks;
        _captchaManager = captchaManager;
        _statistics = statistics;
        _config = config;
        _reactionHandler = reactionHandler;
        _adminCommandHandler = adminCommandHandler;
        _recentMessagesStorage = recentMessagesStorage;
        _hybridCache = hybridCache;
        _spamDeduplicationCache = spamDeduplicationCache;
        _bioInviteTracker = bioInviteTracker;
        _invitePreviews = invitePreviews;
        _jevChecks = jevChecks;
    }

    public async Task HandleUpdate(Update update, CancellationToken stoppingToken)
    {
        using var logScope = _logger.BeginScope("Update Id = {Id}", update.Id);
        _me ??= await _bot.GetMe(cancellationToken: stoppingToken);
        if (update.MessageReaction != null)
        {
            await _reactionHandler.HandleReaction(update.MessageReaction);
            return;
        }
        if (update.CallbackQuery != null)
        {
            var cb = update.CallbackQuery;
            if (cb.Data == null)
                return;
            var msg = cb.Message;

            // Route by prefix: an ephemeral captcha lives in the user's chat, but its Message may not look like one
            if (cb.Data.StartsWith("cap", StringComparison.Ordinal))
                await _captchaManager.HandleCaptchaCallback(update);
            else if (msg == null || msg.Chat.Id == _config.AdminChatId || _config.MultiAdminChatMap.Values.Contains(msg.Chat.Id))
                await _adminCommandHandler.HandleAdminCallback(cb.Data, cb);
            return;
        }
        if (update.ChatMember != null)
        {
            if (update.ChatMember.From.Id == _me.Id)
                return;
            _logger.LogDebug("Chat member updated {@ChatMember}", update.ChatMember);
            await HandleChatMemberUpdated(update, stoppingToken);
            return;
        }

        var message = update.EditedMessage ?? update.Message;
        if (message == null)
            return;

        var chat = message.Chat;
        using var _chatScope = _logger.BeginScope("Chat {ChatName}", chat.Title);

        if (chat.Id == _config.AdminChatId || _config.MultiAdminChatMap.Values.Contains(chat.Id))
        {
            await _adminCommandHandler.AdminChatMessage(message, stoppingToken);
            return;
        }

        var admChat = _config.GetAdminChat(chat.Id);
        if (message.SenderChat != null)
        {
            if (message.IsAutomaticForward)
                return;
            if (message.SenderChat.Id == chat.Id)
                return;
            var chatFull = await _bot.GetChat(chat, stoppingToken);
            var linked = chatFull.LinkedChatId;
            if (linked != null && linked == message.SenderChat.Id)
                return;

            _recentMessagesStorage.Add(message.SenderChat.Id, chat.Id, message);
            if (!_config.ChannelsCheckExclusionChats.Contains(chat.Id))
            {
                if (_config.ChannelAutoBan)
                {
                    try
                    {
                        var subs = await _bot.GetChatMemberCount(message.SenderChat.Id, cancellationToken: stoppingToken);
                        if (subs > Consts.BigChannelSubsCount)
                        {
                            _logger.LogDebug("Popular channel {Ch}, not banning", message.SenderChat.Title);
                            return;
                        }
                        await _bot.DeleteMessage(chat, message.MessageId, stoppingToken);
                        await _bot.BanChatSenderChat(chat, message.SenderChat.Id, stoppingToken);
                        var stats = _statistics.Stats.GetOrAdd(chat.Id, new Stats(chat.Title) { Id = chat.Id });
                        stats.Channels++;
                    }
                    catch (Exception e)
                    {
                        _logger.LogWarning(e, "Unable to ban");
                        if (_config.NonFreeChat(chat.Id))
                            await _bot.SendMessage(
                                admChat,
                                $"Не могу удалить или забанить в чате {chat.Title} сообщение от имени канала {message.SenderChat.Title}. Не хватает могущества?",
                                cancellationToken: stoppingToken
                            );
                    }
                    return;
                }

                await DontDeleteButReportMessage(message, "сообщение от канала", stoppingToken);
            }
        }

        var user = message.From!;
        if (_userManager.Approved(user.Id))
        {
            var approvedText = Utils.VisibleText(message);
            if (_config.ApprovedUsersMlSpamCheck && !string.IsNullOrWhiteSpace(approvedText) && !approvedText.Contains("http"))
            {
                var normalized = TextProcessor.NormalizeText(Utils.TextWithLinks(message)!);
                if (normalized.Length >= 10)
                {
                    var (spam, score) = await _classifier.IsSpam(normalized);
                    var reportApprovedHam = spam && _config.NonFreeChat(chat.Id);
                    var (_, datasetReviewStarted) = StartDatasetReview(
                        message,
                        score,
                        useModerationLuna: false,
                        stoppingToken,
                        reportApprovedHam ? _ => ForwardApprovedUserHam(message, score, stoppingToken) : null
                    );
                    if (reportApprovedHam && !datasetReviewStarted)
                        await ForwardApprovedUserHam(message, score, stoppingToken);
                }
            }
            return;
        }
        var clubUser = await _userManager.GetClubUsername(user.Id);
        if (!string.IsNullOrEmpty(clubUser))
        {
            _logger.LogDebug("User is {Name} from club", clubUser);
            return;
        }

        if (chat.Type == ChatType.Private)
        {
            await _bot.SendMessage(
                chat,
                "Привет, я бот-антиспам. Для базовой защиты - просто добавь меня в группу и сделай админом. Для продвинутой - пиши @TiraelSedai.\nhttps://antispam.burm.dev",
                replyParameters: message,
                cancellationToken: stoppingToken
            );
            return;
        }
        if (message.LeftChatMember != null)
        {
            await _bot.DeleteMessage(message.Chat, message.Id, cancellationToken: stoppingToken);
            return;
        }
        if (message.NewChatMembers != null)
        {
            try
            {
                await _bot.DeleteMessage(message.Chat, message.Id, stoppingToken);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Cannot delete join message");
            }
            return;
        }

        if (_me != null && user.Id == _me.Id)
            return;

        if (_captchaManager.IsCaptchaNeeded(chat.Id, user))
        {
            await _bot.DeleteMessage(chat.Id, message.MessageId, stoppingToken);
            return;
        }

        if (await _userManager.InBanlist(user.Id))
        {
            _logger.LogDebug("InBanlist");
            if (_config.BlacklistAutoBan)
            {
                var stats = _statistics.Stats.GetOrAdd(chat.Id, new Stats(chat.Title) { Id = chat.Id });
                stats.BlacklistBanned++;
                var deleteFailed = false;
                try
                {
                    await _bot.DeleteMessage(chat.Id, message.MessageId, stoppingToken);
                }
                catch (ApiRequestException e)
                {
                    _logger.LogInformation(e, "Cannot delete message");
                    deleteFailed = true;
                }
                try
                {
                    await _bot.BanChatMember(chat.Id, user.Id, revokeMessages: false, cancellationToken: stoppingToken);
                }
                catch (ApiRequestException e)
                {
                    _logger.LogInformation(e, "Cannot ban user");
                }

                if (deleteFailed)
                    await NagForDeleteRights(message, stoppingToken);
            }
            else
            {
                await DeleteAndReportMessage(message, "Пользователь в блеклисте спамеров", stoppingToken);
            }
            return;
        }

        if (message.ReplyMarkup != null)
        {
            _logger.LogDebug("Buttons");
            await (
                _config.ButtonAutoBan
                    ? AutoBan(message, "Сообщение с кнопками", stoppingToken)
                    : DeleteAndReportMessage(message, "Сообщение с кнопками", stoppingToken)
            );
            return;
        }
        if (message.Story != null)
        {
            _logger.LogDebug("Stories");
            await DeleteAndReportMessage(message, "Сторис", stoppingToken);
            return;
        }
        if (message.BoostAdded != null)
        {
            _logger.LogDebug("Boost");
            return;
        }

        var quote = message.Quote?.Text != null ? $"> {message.Quote.Text}{Environment.NewLine}" : "";
        var rawText = Utils.VisibleText(message);
        var text = $"{quote}{rawText}";
        // hidden urls belong in the ML/LLM checks, but not in the shape heuristics or in the auto-ban and dedup keys,
        // which should still match a campaign that rotates its link per chat
        var expandedText = $"{quote}{Utils.TextWithLinks(message)}";

        _logger.LogDebug("First-time message, chat {Chat} user {User}, message {Message}", chat.Title, Utils.FullName(user), text);
        using var logScopeName = _logger.BeginScope("User {Usr}", Utils.FullName(user));
        _recentMessagesStorage.Add(user.Id, chat.Id, message);

        var contentResult = await CheckMessageContent(message, user, rawText ?? "", text, expandedText, chat, stoppingToken);
        if (contentResult == CheckResult.NoMoreAction)
            return;

        var (bioResult, userChat) = await CheckUserBio(message, user, stoppingToken);
        if (bioResult == CheckResult.NoMoreAction)
            return;

        // the message survived the ML check, so a free chat may now ask its own endpoint about it - without waiting,
        // a local model takes minutes and all it can do afterwards is post a warning
        if (_config.FreeLlmEnabled(chat.Id))
            FreeChatLlmChecks(message, user, userChat, stoppingToken).FireAndForget(_logger, nameof(FreeChatLlmChecks));

        var profileResult = await CheckUserProfile(message, user, userChat, text, chat, admChat, stoppingToken);
        if (profileResult == CheckResult.NoMoreAction)
            return;

        if (
            update.Message != null
            && update.EditedMessage == null
            && contentResult == CheckResult.Pass
            && bioResult == CheckResult.Pass
            && profileResult == CheckResult.Pass
        )
        {
            await HandleGoodUserCounter(message, user, chat, stoppingToken);
        }
    }

    private async Task<CheckResult> CheckMessageContent(
        Message message,
        User user,
        string rawText,
        string text,
        string expandedText,
        Chat chat,
        CancellationToken stoppingToken
    )
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            _logger.LogDebug("Empty text/caption");
            // Spam packs advertise in the pack title, but sticker-maker bots sign legit packs the same way
            if (
                message.Sticker?.SetName is { } stickerSetName
                && await GetStickerSetTitle(stickerSetName, stoppingToken) is { } stickerSetTitle
                && SimpleFilters.HasBotOrInviteLink(stickerSetTitle)
            )
            {
                _logger.LogDebug("StickerSetLink");
                return await ChallengeOrDelete(
                    message,
                    StickerSetLinkCheckPrompt,
                    $"{StickerSetLinkTimeoutReason}: {stickerSetTitle}",
                    stoppingToken
                );
            }
            if (message.Photo != null && _config.LlmEnabled(chat.Id))
            {
                var spamCheck = await _aiChecks.GetSpamProbability(message);
                if (spamCheck.Probability >= Consts.LlmLowProbability)
                {
                    var reason = $"LLM думает что это спам {spamCheck.Probability * 100}%{Environment.NewLine}{spamCheck.Reason}";
                    if (spamCheck.Probability >= Consts.LlmHighProbability && !_config.MarketologsChats.Contains(chat.Id))
                    {
                        await DeleteAndReportMessage(message, reason, stoppingToken);
                        return CheckResult.NoMoreAction;
                    }
                    await DontDeleteButReportMessage(message, reason, stoppingToken);
                    return CheckResult.Suspicious;
                }
            }
            else if (message.Dice != null)
            {
                return CheckResult.Pass;
            }
            else if (!_config.NonFreeChat(chat.Id))
            {
                return CheckResult.Pass;
            }
            else
            {
                await DontDeleteButReportMessage(
                    message,
                    "пустое сообщение/подпись (вероятно картинка/видео/кружок/голосовуха)",
                    stoppingToken
                );
                return CheckResult.Suspicious;
            }
            return CheckResult.Pass;
        }
        if (_badMessageManager.KnownBadMessage(text))
        {
            _logger.LogDebug("KnownBadMessage");
            await HandleBadMessage(message, user, stoppingToken);
            return CheckResult.NoMoreAction;
        }
        var normalized = TextProcessor.NormalizeText(expandedText);
        var lookalike = SimpleFilters.FindAllRussianWordsWithLookalikeSymbolsInNormalizedText(normalized);
        if (lookalike.Count > 2)
        {
            _logger.LogDebug("lookalike");
            var tailMessage = lookalike.Count > 5 ? ", и другие" : "";
            var reason = $"Были найдены слова маскирующиеся под русские: {string.Join(", ", lookalike.Take(5))}{tailMessage}";
            if (!_config.LookAlikeAutoBan || _config.MarketologsChats.Contains(chat.Id))
            {
                await DeleteAndReportMessage(message, reason, stoppingToken);
                return CheckResult.NoMoreAction;
            }

            await AutoBan(message, reason, stoppingToken);
            return CheckResult.NoMoreAction;
        }

        if (SimpleFilters.HasUnwantedChars(normalized))
        {
            const string reason = "В этом сообщении необычные буквы";

            if (_config.MarketologsChats.Contains(chat.Id))
            {
                await DontDeleteButReportMessage(message, reason, stoppingToken);
                return CheckResult.Suspicious;
            }
            if (_config.LlmEnabled(chat.Id))
            {
                var spamCheck = await _aiChecks.GetSpamProbability(message);
                if (spamCheck.Probability >= Consts.LlmHighProbability)
                {
                    await AutoBan(message, $"{reason}{Environment.NewLine}{spamCheck.Reason}", stoppingToken);
                    return CheckResult.NoMoreAction;
                }
                await DeleteAndReportMessage(message, $"{reason}{Environment.NewLine}{spamCheck.Reason}", stoppingToken);
                return CheckResult.NoMoreAction;
            }
            await DeleteAndReportMessage(message, reason, stoppingToken);
            return CheckResult.NoMoreAction;
        }

        if (!_config.EmojiCheckDisabledChats.Contains(chat.Id) && SimpleFilters.HasOnlyEmojis(rawText))
        {
            _logger.LogDebug("EmojiOnlyMessage");
            return await ChallengeOrDelete(message, EmojiOnlyCheckPrompt, EmojiOnlyTimeoutReason, stoppingToken);
        }

        if (!_config.EmojiCheckDisabledChats.Contains(chat.Id) && SimpleFilters.TooManyEmojis(text))
        {
            _logger.LogDebug("TooManyEmojis");
            const string reason = "В этом сообщении многовато эмоджи";

            if (_config.MarketologsChats.Contains(chat.Id))
            {
                await DontDeleteButReportMessage(message, reason, stoppingToken);
                return CheckResult.Suspicious;
            }
            if (text.Length > 10 && _config.LlmEnabled(chat.Id))
            {
                var spamCheck = await _aiChecks.GetSpamProbability(message);
                if (spamCheck.Probability >= Consts.LlmHighProbability)
                {
                    await AutoBan(message, $"{reason}{Environment.NewLine}{spamCheck.Reason}", stoppingToken);
                    return CheckResult.NoMoreAction;
                }
                await DeleteAndReportMessage(message, $"{reason}{Environment.NewLine}{spamCheck.Reason}", stoppingToken);
                return CheckResult.NoMoreAction;
            }
            await DeleteAndReportMessage(message, reason, stoppingToken);
            return CheckResult.NoMoreAction;
        }

        if (SimpleFilters.HasStopWords(normalized))
        {
            await DeleteAndReportMessage(message, "В этом сообщении есть стоп-слова", stoppingToken);
            return CheckResult.NoMoreAction;
        }
        _logger.LogDebug("Normalized:\n {Norm}", normalized);
        var (spam, score) = await _classifier.IsSpam(normalized);
        var lowConfidenceHam =
            score is > -0.5f and <= Consts.ClassifierSpamScoreThreshold && _config.LowConfidenceHamForward && _config.NonFreeChat(chat.Id);
        var (luna, datasetReviewStarted) = StartDatasetReview(
            message,
            score,
            _config.LlmEnabled(chat.Id) && (score > Consts.ClassifierSpamScoreThreshold || message.From != null),
            stoppingToken,
            lowConfidenceHam ? spamCheck => ForwardManualDatasetReview(message, user, score, spamCheck, stoppingToken) : null
        );
        if (score > Consts.ClassifierSpamScoreThreshold)
        {
            var reason = $"ML решил что это спам, скор {score}";
            if (score > 3 && _config.HighConfidenceAutoBan && !_config.MarketologsChats.Contains(chat.Id))
            {
                await AutoBan(message, reason, stoppingToken);
                return CheckResult.NoMoreAction;
            }
            if (_config.LlmEnabled(chat.Id))
            {
                var spamCheck = luna == null ? await _aiChecks.GetSpamProbability(message) : await luna;

                if (_config.MarketologsChats.Contains(chat.Id))
                {
                    await DontDeleteButReportMessage(message, $"{reason}{Environment.NewLine}{spamCheck.Reason}", stoppingToken);
                    return CheckResult.Suspicious;
                }
                var llmScore = $"{Environment.NewLine}LLM оценивает вероятность спама в {spamCheck.Probability * 100}%:";
                if (score < Consts.ClassifierLlmOverrideScoreThreshold && spamCheck.IsAvailable && spamCheck.Probability <= 0.1)
                {
                    await DontDeleteButReportMessage(message, $"{reason}{llmScore}{Environment.NewLine}{spamCheck.Reason}", stoppingToken);
                    return CheckResult.Suspicious;
                }
                if (ShouldAutoBanMlSpam(score, spamCheck.Probability))
                {
                    await AutoBan(message, $"{reason}{llmScore}{Environment.NewLine}{spamCheck.Reason}", stoppingToken);
                    return CheckResult.NoMoreAction;
                }
                await DeleteAndReportMessage(message, $"{reason}{llmScore}{Environment.NewLine}{spamCheck.Reason}", stoppingToken);
                return CheckResult.NoMoreAction;
            }
            await DeleteAndReportMessage(message, reason, stoppingToken);
            return CheckResult.NoMoreAction;
        }

        if (_config.LlmEnabled(chat.Id) && message.From != null)
        {
            var spamCheck = luna == null ? await _aiChecks.GetSpamProbability(message) : await luna;
            if (spamCheck.Probability >= Consts.LlmLowProbability)
            {
                var reason = $"LLM думает что это спам {spamCheck.Probability * 100}%{Environment.NewLine}{spamCheck.Reason}";
                if (
                    score < Consts.ClassifierSpamScoreThreshold
                    && spamCheck.Probability >= Consts.LlmHighProbability
                    && !datasetReviewStarted
                )
                {
                    // Below the ambiguous ML band, confident Luna spam is still worth a Jev check before asking admins.
                    if (DatasetReviewEnabled(chat))
                        RunDatasetReview(
                            message,
                            score,
                            Task.FromResult(spamCheck),
                            _config.LowConfidenceHamForward
                                ? _ => ForwardHighConfidenceLlmSpam(message, user, score, spamCheck, stoppingToken)
                                : null,
                            stoppingToken
                        );
                    else if (_config.LowConfidenceHamForward)
                        await ForwardHighConfidenceLlmSpam(message, user, score, spamCheck, stoppingToken);
                }
                if (spamCheck.Probability >= Consts.LlmHighProbability && !_config.MarketologsChats.Contains(chat.Id))
                {
                    await DeleteAndReportMessage(message, reason, stoppingToken);
                    return CheckResult.NoMoreAction;
                }
                await DontDeleteButReportMessage(message, reason, stoppingToken);
                return CheckResult.Suspicious;
            }
        }
        if (lowConfidenceHam && !datasetReviewStarted)
            await ForwardLowConfidenceHam(message, user, score, stoppingToken);

        if (SimpleFilters.HasOnlyHelloWord(text))
        {
            await DeleteAndReportMessage(message, "в этом сообщении написано привет и больше ничего, обычно это спамер", stoppingToken);
            return CheckResult.NoMoreAction;
        }

        _logger.LogDebug("Classifier thinks its ham, score {Score}", score);

        if (text.Length > 10)
        {
            var duplicates = _spamDeduplicationCache.AddAndCheck(
                text,
                chat.Id,
                chat.Title,
                message.Id,
                user.Id,
                user.FirstName,
                user.LastName
            );

            if (duplicates.Count > 0)
            {
                const string reason = "точно такое же сообщение было недавно в других чатах, в которых есть Швейцар, это подозрительно";

                await DontDeleteButReportMessage(message, reason, stoppingToken);

                foreach (var dup in duplicates)
                {
                    await DontDeleteButReportMessage(
                        new Message
                        {
                            Id = (int)dup.MessageId,
                            Chat = new Chat { Id = dup.ChatId, Title = dup.ChatTitle },
                            From = new User
                            {
                                Id = dup.UserId,
                                FirstName = dup.UserFirstName,
                                LastName = dup.UserLastName,
                            },
                        },
                        reason,
                        stoppingToken
                    );
                }
                return CheckResult.Suspicious;
            }
        }

        // rawText, not text: a quoted reply carries someone else's typography
        if (SimpleFilters.HasEmDash(rawText))
        {
            await DontDeleteButReportMessage(
                message,
                $"В сообщении есть длинное тире.{Environment.NewLine}{RareTypographyNote}",
                stoppingToken
            );
            return CheckResult.Suspicious;
        }

        if (SimpleFilters.HasGuillemets(rawText))
        {
            await DontDeleteButReportMessage(
                message,
                $"В сообщении есть кавычки-ёлочки.{Environment.NewLine}{RareTypographyNote}",
                stoppingToken
            );
            return CheckResult.Suspicious;
        }

        return CheckResult.Pass;
    }

    private (Task<AiChecks.SpamProbability>? Luna, bool Started) StartDatasetReview(
        Message message,
        float score,
        bool useModerationLuna,
        CancellationToken stoppingToken,
        Func<AiChecks.SpamProbability?, Task>? onNoConsensus = null
    )
    {
        if (!(score is > -0.5f and < 0.5f) || !DatasetReviewEnabled(message.Chat))
            return (null, false);

        var luna = useModerationLuna ? _aiChecks.GetSpamProbability(message).AsTask() : null;
        RunDatasetReview(message, score, luna, onNoConsensus, stoppingToken);
        return (luna, true);
    }

    private bool DatasetReviewEnabled(Chat chat) => _jevChecks.Enabled && !_config.DatasetReviewDisabledChats.Contains(chat.Id);

    private void RunDatasetReview(
        Message message,
        float score,
        Task<AiChecks.SpamProbability>? luna,
        Func<AiChecks.SpamProbability?, Task>? onNoConsensus,
        CancellationToken stoppingToken
    ) =>
        Task.Run(
                async () =>
                {
                    try
                    {
                        var added = await AddConsensusExample(message, score, luna, stoppingToken);
                        if (!added && !stoppingToken.IsCancellationRequested && onNoConsensus != null)
                            await onNoConsensus(luna == null ? null : await luna);
                    }
                    finally
                    {
                        _logger.LogDebug(
                            "Spam/ham dataset review finished for chat {ChatId} message {MessageId}",
                            message.Chat.Id,
                            message.Id
                        );
                    }
                },
                stoppingToken
            )
            .FireAndForget(_logger, "Background spam/ham dataset review failed");

    private async Task ForwardApprovedUserHam(Message message, float score, CancellationToken stoppingToken)
    {
        var chat = message.Chat;
        var forward = await _bot.ForwardMessage(_config.AdminChatId, chat, message.MessageId, cancellationToken: stoppingToken);
        await _bot.SendMessage(
            _config.AdminChatId,
            $"ML решил что это спам, скор {score}, но пользователь в доверенных. Возможно стоит добавить в ham, чат {chat.Title} {Utils.LinkToMessage(chat, message.MessageId)}",
            replyParameters: forward,
            cancellationToken: stoppingToken
        );
    }

    private Task ForwardManualDatasetReview(
        Message message,
        User user,
        float score,
        AiChecks.SpamProbability? spamCheck,
        CancellationToken stoppingToken
    )
    {
        if (spamCheck == null || spamCheck.Probability < Consts.LlmLowProbability)
            return ForwardLowConfidenceHam(message, user, score, stoppingToken);
        if (score < Consts.ClassifierSpamScoreThreshold && spamCheck.Probability >= Consts.LlmHighProbability)
            return ForwardHighConfidenceLlmSpam(message, user, score, spamCheck, stoppingToken);
        return Task.CompletedTask;
    }

    private Task ForwardLowConfidenceHam(Message message, User user, float score, CancellationToken stoppingToken) =>
        ForwardToFallbackAdmin(
            message,
            user,
            $"Классифаер думает что это НЕ спам, но конфиденс низкий: скор {score}. " + "Хорошая идея - добавить сообщение в датасет.",
            stoppingToken
        );

    private Task ForwardHighConfidenceLlmSpam(
        Message message,
        User user,
        float score,
        AiChecks.SpamProbability spamCheck,
        CancellationToken stoppingToken
    ) =>
        ForwardToFallbackAdmin(
            message,
            user,
            $"LLM считает сообщение спамом с высокой уверенностью ({spamCheck.Probability * 100}%), "
                + $"но классифаер пока не считает его спамом: скор {score}. "
                + $"Хорошая идея - добавить сообщение в датасет.{Environment.NewLine}"
                + $"Причина LLM: {spamCheck.Reason}",
            stoppingToken
        );

    private async Task<bool> AddConsensusExample(
        Message message,
        float score,
        Task<AiChecks.SpamProbability>? luna,
        CancellationToken stoppingToken
    )
    {
        try
        {
            var consensus = await _aiChecks.GetSpamConsensus(message, _jevChecks, luna, stoppingToken);
            if (consensus == null)
                return false;

            var label = consensus.IsSpam ? "spam" : "ham";
            var reason =
                $"ML score: {score}; Jev: {label} {consensus.JevConfidence:P1}; Luna: {label} {consensus.LunaConfidence:P1}."
                + $"\nПричина Luna: {consensus.Reason}";
            await _adminCommandHandler.AddAutomaticExample(message, consensus.IsSpam, reason, stoppingToken);
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Spam/ham dataset review failed for chat {ChatId} message {MessageId}", message.Chat.Id, message.Id);
        }
        return false;
    }

    private async Task<CheckResult> ChallengeOrDelete(Message message, string prompt, string timeoutReason, CancellationToken stoppingToken)
    {
        bool confirmed;
        try
        {
            confirmed = await _captchaManager.ChallengeInChat(message, prompt, InChatCaptchaWait, stoppingToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Unable to send in-chat captcha");
            confirmed = false;
        }

        if (confirmed || stoppingToken.IsCancellationRequested)
            return CheckResult.NoMoreAction;

        await DeleteAndReportMessage(message, timeoutReason, stoppingToken);
        return CheckResult.NoMoreAction;
    }

    private async Task<string?> GetStickerSetTitle(string setName, CancellationToken stoppingToken)
    {
        try
        {
            return (await _bot.GetStickerSet(setName, stoppingToken)).Title;
        }
        catch (ApiRequestException e)
        {
            _logger.LogInformation(e, "Cannot get sticker set {SetName}", setName);
            return null;
        }
    }

    private async Task<(CheckResult Result, ChatFullInfo? UserChat)> CheckUserBio(
        Message message,
        User user,
        CancellationToken stoppingToken
    )
    {
        ChatFullInfo userChat;
        try
        {
            userChat = await _bot.GetChat(user.Id, cancellationToken: stoppingToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Unable to fetch chat info for bio check");
            return (CheckResult.Pass, null);
        }
        var bio = userChat.Bio;
        if (string.IsNullOrEmpty(bio))
            return (CheckResult.Pass, userChat);
        if (MyRegexes.CryptoPrivatkiBio().IsMatch(bio))
        {
            await AutoBan(message, "крипто-приватки в описании профиля", stoppingToken);
            return (CheckResult.NoMoreAction, userChat);
        }
        if (MyRegexes.BlacklistedBioMention().IsMatch(bio))
        {
            await AutoBan(message, "запрещённое упоминание в описании профиля", stoppingToken);
            return (CheckResult.NoMoreAction, userChat);
        }
        var invites = await _invitePreviews.GetFromBio(bio, stoppingToken);
        var inviteResult = _bioInviteTracker.Observe(message, bio, invites);
        try
        {
            await _bioInviteTracker.Report(
                inviteResult,
                warning => DontDeleteButReportMessage(warning.Message, warning.Reason, stoppingToken)
            );
        }
        catch (Exception e) when (e is ApiRequestException or HttpRequestException)
        {
            _logger.LogWarning(e, "Unable to report shared bio invite warning");
        }
        return (inviteResult.IsShared ? CheckResult.Suspicious : CheckResult.Pass, userChat);
    }

    internal async Task<CheckResult> CheckUserProfile(
        Message message,
        User user,
        ChatFullInfo? userChat,
        string text,
        Chat chat,
        long admChat,
        CancellationToken stoppingToken
    )
    {
        if (!_config.LlmEnabled(message.Chat.Id) || message.From == null)
            return CheckResult.Pass;
        // the profile was never looked at, so this message must not count towards auto approval either
        if (userChat == null)
            return CheckResult.Suspicious;

        var replyToRecentPost =
            message.ReplyToMessage?.IsAutomaticForward == true && DateTime.UtcNow - message.ReplyToMessage.Date < TimeSpan.FromMinutes(10);
        var profile = await _aiChecks.GetAttentionBaitProbability(
            message.Chat.Id,
            message.From,
            userChat,
            async (x, changedChat) =>
            {
                var alreadyBanned = await _userManager.InBanlist(message.From.Id);
                if (alreadyBanned)
                {
                    await AutoBan(message, $"{x}{Environment.NewLine}Теперь в банлисте", stoppingToken);
                    return;
                }
                // changedChat is the snapshot the watcher just fetched, so the re-check sees the new profile
                var (ascore, _, _) = await _aiChecks.GetAttentionBaitProbability(
                    message.Chat.Id,
                    message.From,
                    changedChat,
                    cancellationToken: stoppingToken
                );
                if (ascore.EroticProbability > Consts.LlmLowProbability)
                    await AutoBan(message, $"{x}{Environment.NewLine}эротика или полиция нравов", stoppingToken);
                else
                    await DontDeleteButReportMessage(message, x, stoppingToken);
            },
            cancellationToken: stoppingToken
        );
        if (profile.Review is { Confirmed: true } review)
        {
            await AutoBan(message, review.Reason, stoppingToken);
            return CheckResult.NoMoreAction;
        }
        var (attention, photo, bio) = profile;
        _logger.LogDebug("GetAttentionBaitProbability, result = {@Prob}", attention);
        var erotic = attention.EroticProbability >= Consts.LlmLowProbability;
        var money = attention.GamblingProbability >= Consts.LlmLowProbability;
        var nonHuman = attention.NonPersonProbability >= Consts.LlmLowProbability;
        var selfPromo = attention.SelfPromotionProbability >= Consts.LlmLowProbability;
        if (!erotic && !money && !nonHuman && !selfPromo)
            return CheckResult.Pass;

        ReplyParameters? replyParams = null;
        var textForReport = text;
        if (message.ReplyToMessage != null)
            textForReport = $"{text}{Environment.NewLine}реплай на {Utils.LinkToMessage(message.Chat, message.ReplyToMessage.MessageId)}";

        var reportCacheKey = $"user_reported_{chat.Id}_{user.Id}";
        var shouldReport = await _hybridCache.GetOrCreateAsync(
            reportCacheKey,
            _ => ValueTask.FromResult(true),
            new HybridCacheEntryOptions { LocalCacheExpiration = TimeSpan.FromHours(8) },
            cancellationToken: stoppingToken
        );
        if (shouldReport)
            if (photo.Length != 0)
            {
                using var ms = new MemoryStream(photo);
                var photoMsg = await _bot.SendPhoto(
                    admChat,
                    new InputFileStream(ms),
                    $"{bio}{Environment.NewLine}Сообщение:{Environment.NewLine}{textForReport}{Environment.NewLine}{Utils.LinkToMessage(message.Chat, message.MessageId)}",
                    cancellationToken: stoppingToken
                );
                replyParams = photoMsg;
            }
            else
            {
                var textMsg = await _bot.SendMessage(
                    admChat,
                    $"{bio}{Environment.NewLine}Сообщение:{Environment.NewLine}{textForReport}{Environment.NewLine}{Utils.LinkToMessage(message.Chat, message.MessageId)}",
                    cancellationToken: stoppingToken
                );
                replyParams = textMsg;
            }

        if (replyToRecentPost)
            _logger.LogDebug("It's a reply to recent post, high alert");
        var bioInvite = bio.Contains("t.me/+") || bio.Contains("bot?start");
        var bioObscured = SimpleFilters.FindAllRussianWordsWithLookalikeSymbols(bio).Count > 0;

        bool highErotic =
            attention.EroticProbability >= Consts.LlmHighProbability
            || (replyToRecentPost && attention.EroticProbability >= Consts.LlmLowProbability);
        bool highGambling = attention.GamblingProbability >= Consts.LlmHighProbability;
        bool highNonHuman = attention.NonPersonProbability >= Consts.LlmHighProbability;
        bool highSelfPromo = attention.SelfPromotionProbability >= Consts.LlmHighProbability && (bioInvite || bioObscured);
        var delete = highErotic || highGambling || highNonHuman || highSelfPromo;
        if (_config.MarketologsChats.Contains(chat.Id))
            delete = highErotic || highGambling;

        var msg = "Сообщение НЕ удалено";
        if (delete)
        {
            msg = "Сообщение УДАЛЕНО. Даём ридонли на 10 минут. Причина: ";
            if (highErotic)
                msg += "подозрение на эротику\n";
            if (highGambling)
                msg += "подозрение на быстрый заработок\n";
            if (highNonHuman)
                msg += "подозрение на бизнес-аккаунт\n";
            if (highSelfPromo)
                msg += "подозрение на селф-промо и ссылка на вступление в группу или маскировочные буквы в био\n";
        }

        if (attention.EroticProbability >= Consts.LlmLowProbability)
            msg += $"{Environment.NewLine}Вероятность что этот профиль связан с эротикой/порно: {attention.EroticProbability * 100}%";
        if (attention.GamblingProbability >= Consts.LlmLowProbability)
            msg +=
                $"{Environment.NewLine}Вероятность что этот профиль предлагает быстрый заработок: {attention.GamblingProbability * 100}%";
        if (attention.NonPersonProbability >= Consts.LlmLowProbability)
            msg +=
                $"{Environment.NewLine}Вероятность что этот профиль не человека, а бизнес-аккаунта:  {attention.NonPersonProbability * 100} %";
        if (attention.SelfPromotionProbability >= Consts.LlmLowProbability)
            msg +=
                $"{Environment.NewLine}Вероятность что этот профиль имеет элементы само-продвижения (включая невинные, типа личного блога): {attention.SelfPromotionProbability * 100} %";
        msg = $"{msg}{Environment.NewLine}{attention.Reason}";

        string? restoreKey = null;
        if (delete)
            restoreKey = $"restore_{IdGenerator.NextBase62()}";
        var keyboard = new List<InlineKeyboardButton> { new(Consts.BanButton) { CallbackData = $"banNoMark_{message.Chat.Id}_{user.Id}" } };
        if (delete)
        {
            keyboard.Add(new InlineKeyboardButton(Consts.OkButton) { CallbackData = $"attOk_{user.Id}_{restoreKey}" });
            keyboard.Add(new InlineKeyboardButton(Consts.ApproveButton) { CallbackData = $"approve_{user.Id}_{restoreKey}" });
        }
        else
        {
            keyboard.Add(new(Consts.OkButton) { CallbackData = $"attOk_{user.Id}" });
            keyboard.Add(new InlineKeyboardButton(Consts.ApproveButton) { CallbackData = $"approve_{user.Id}" });
        }

        if (shouldReport)
        {
            await _bot.SendMessage(
                admChat,
                msg,
                replyMarkup: new InlineKeyboardMarkup(keyboard),
                replyParameters: replyParams,
                cancellationToken: stoppingToken
            );
            await _hybridCache.SetAsync(
                reportCacheKey,
                false,
                new HybridCacheEntryOptions { LocalCacheExpiration = TimeSpan.FromHours(8) },
                cancellationToken: stoppingToken
            );
        }

        if (delete)
        {
            var deletedInfo = new DeletedMessageInfo(
                restoreKey!,
                chat.Id,
                user.Id,
                user.FirstName,
                user.LastName,
                user.Username,
                message.Text,
                message.Caption,
                message.Photo?.LastOrDefault()?.FileId,
                message.Video?.FileId,
                message.ReplyToMessage?.MessageId,
                DeletionReason.UserProfile
            );
            _logger.LogDebug(
                "Storing deletedInfo in cache: key={RestoreKey}, chatId={ChatId}, userId={UserId}",
                restoreKey,
                chat.Id,
                user.Id
            );
            await _hybridCache.SetAsync(
                restoreKey!,
                deletedInfo,
                new HybridCacheEntryOptions { LocalCacheExpiration = TimeSpan.FromHours(24) },
                cancellationToken: stoppingToken
            );
            await _bot.DeleteMessage(chat, message.Id, cancellationToken: stoppingToken);
            await _bot.RestrictChatMember(
                chat,
                user.Id,
                new ChatPermissions(false),
                untilDate: DateTime.UtcNow.AddMinutes(10),
                cancellationToken: stoppingToken
            );
            return CheckResult.NoMoreAction;
        }

        return CheckResult.Suspicious;
    }

    private static readonly TimeSpan FreeChatWarningLifetime = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan FreeChatWarningCooldown = TimeSpan.FromHours(12);

    /// <summary>
    /// The first warning about a user in a chat wins, the next one waits out twelve hours. Without this every later
    /// message from the same user reposts the same warning: the profile verdict is cached in the free chat for twelve
    /// hours, so the check stops asking the LLM during that period, and a burst of messages resolves it all at once.
    /// </summary>
    internal static bool TryClaimWarning(
        ConcurrentDictionary<(long ChatId, long UserId), DateTime> warnedAt,
        (long ChatId, long UserId) key,
        DateTime now
    ) => TryClaimWarning(warnedAt, key, now, FreeChatWarningCooldown);

    internal static bool TryClaimWarning(
        ConcurrentDictionary<(long ChatId, long UserId), DateTime> warnedAt,
        (long ChatId, long UserId) key,
        DateTime now,
        TimeSpan cooldown
    )
    {
        if (warnedAt.TryAdd(key, now))
            return true;
        if (!warnedAt.TryGetValue(key, out var last))
            return warnedAt.TryAdd(key, now);
        return now - last >= cooldown && warnedAt.TryUpdate(key, now, last);
    }

    internal static string BuildFreeChatWarning(string reason) =>
        $"{reason}{Environment.NewLine}{Environment.NewLine}Проверки в базовом режиме выполняются легковесными моделями и могут содержать ошибки. Для более точного анализа переходите на PRO тариф.";

    internal static string BuildFreeChatAdminReport(Chat chat, User user, int messageId, string reason)
    {
        var username = user.Username == null ? "" : $" @{user.Username}";
        return $"Сработала LLM-проверка free-чата{Environment.NewLine}{reason}{Environment.NewLine}"
            + $"Юзер {Utils.FullName(user)}{username} из чата {chat.Title}{Environment.NewLine}{Utils.LinkToMessage(chat, messageId)}";
    }

    /// <summary>
    /// LLM checks for a free chat: a small local model is too dumb to ban or delete anything, so it only ever warns
    /// the chat and reports to the fallback admin chat.
    /// </summary>
    private async Task FreeChatLlmChecks(Message message, User user, ChatFullInfo? userChat, CancellationToken stoppingToken)
    {
        if (userChat != null)
        {
            var (attention, _, _) = await _aiChecks.GetAttentionBaitProbability(
                message.Chat.Id,
                user,
                userChat,
                cancellationToken: stoppingToken
            );
            if (attention.EroticProbability >= Consts.LlmHighProbability)
            {
                await WarnFreeChat(message, user, $"Профиль с подозрением на эротику. {attention.Reason}", stoppingToken);
                return;
            }
            if (attention.GamblingProbability >= Consts.LlmHighProbability)
            {
                await WarnFreeChat(message, user, $"Профиль с подозрением на быстрый заработок. {attention.Reason}", stoppingToken);
                return;
            }
        }

        var spamCheck = await _aiChecks.GetSpamProbability(message);
        if (spamCheck.Probability >= Consts.LlmHighProbability)
            await WarnFreeChat(message, user, $"Сообщение с подозрением на спам. {spamCheck.Reason}", stoppingToken);
    }

    private async Task WarnFreeChat(Message message, User user, string reason, CancellationToken stoppingToken)
    {
        var chat = message.Chat;
        var warned = (chat.Id, user.Id);
        if (!TryClaimWarning(_freeChatWarnedAt, warned, DateTime.UtcNow))
        {
            _logger.LogDebug("Free chat LLM warning: {User} was warned in {Chat} recently", Utils.FullName(user), chat.Title);
            return;
        }

        // the report goes first and starts with the forward: a forward that fails means the message is already gone,
        // and then there is nothing left to reply to
        Message forward;
        try
        {
            forward = await _bot.ForwardMessage(_config.AdminChatId, chat.Id, message.MessageId, cancellationToken: stoppingToken);
        }
        catch (ApiRequestException e)
        {
            // somebody else deleted the message, that is not a warning we got to spend: give the claim back
            _freeChatWarnedAt.TryRemove(warned, out _);
            _logger.LogInformation(e, "Free chat LLM warning: cannot forward the message, dropping the warning");
            return;
        }

        await _bot.SendMessage(
            _config.AdminChatId,
            BuildFreeChatAdminReport(chat, user, message.MessageId, reason),
            replyParameters: forward,
            cancellationToken: stoppingToken
        );

        var warning = await _bot.SendMessage(
            chat.Id,
            BuildFreeChatWarning(reason),
            replyParameters: message,
            cancellationToken: stoppingToken
        );
        _bot.DeleteMessageLater(warning, FreeChatWarningLifetime, _logger, stoppingToken)
            .FireAndForget(_logger, nameof(Utils.DeleteMessageLater));
    }

    private async Task HandleGoodUserCounter(Message message, User user, Chat chat, CancellationToken stoppingToken)
    {
        var fullName = Utils.FullName(user);
        var lookalikeInName = SimpleFilters.FindAllRussianWordsWithLookalikeSymbols(fullName);
        if (lookalikeInName.Count > 0 && _config.NonFreeChat(chat.Id) && !await _userManager.IsHalfApproved(user.Id))
        {
            var reason = $"В имени пользователя найдены слова с маскирующимися символами: {string.Join(", ", lookalikeInName)}";
            await DontDeleteButReportMessageWithApprove(message, user.Id, reason, stoppingToken);
            return;
        }

        var goodInteractions = _goodUserMessages.AddOrUpdate(user.Id, 1, (_, oldValue) => oldValue + 1);
        if (goodInteractions >= 3)
        {
            _logger.LogInformation(
                "User {FullName} behaved well for the last {Count} messages, approving",
                Utils.FullName(user),
                goodInteractions
            );
            await _userManager.Approve(user.Id);
            _goodUserMessages.TryRemove(user.Id, out _);
        }
    }

    internal static bool ShouldAutoBanMlSpam(float score, double llmProbability) =>
        llmProbability >= Consts.LlmHighProbability || (score > 1f && llmProbability >= 0.85);

    private async Task AutoBan(Message message, string reason, CancellationToken stoppingToken)
    {
        var user = message.From!;
        var fullName = Utils.FullName(user);
        var chat = message.Chat;
        _logger.LogDebug("Autoban. Chat: {Chat} {Id} User: {User}", chat.Title, chat.Id, fullName);
        var admChat = _config.AdminChatId;
        if (_config.NonFreeChat(chat.Id))
        {
            var forward = await _bot.ForwardMessage(admChat, chat.Id, message.MessageId, cancellationToken: stoppingToken);
            await _bot.SendMessage(
                admChat,
                $"Авто-бан: {reason}{Environment.NewLine}Юзер {fullName} из чата {chat.Title}{Environment.NewLine}{Utils.LinkToMessage(chat, message.MessageId)}",
                replyParameters: forward,
                cancellationToken: stoppingToken
            );
        }
        var deleteFailed = false;
        try
        {
            await _bot.DeleteMessage(chat, message.MessageId, cancellationToken: stoppingToken);
        }
        catch (ApiRequestException e)
        {
            _logger.LogInformation(e, "Autoban: cannot delete message");
            deleteFailed = true;
        }
        var stats = _statistics.Stats.GetOrAdd(chat.Id, new Stats(chat.Title) { Id = chat.Id });
        stats.Autoban++;
        try
        {
            await _bot.BanChatMember(chat, user.Id, revokeMessages: false, cancellationToken: stoppingToken);
        }
        catch (ApiRequestException e)
        {
            _logger.LogInformation(e, "Autoban: cannot ban user");
        }
        if (deleteFailed)
            await NagForDeleteRights(message, stoppingToken);
    }

    private const string NoRightsNag =
        "Распознал это как спам, но у меня нет прав удалять сообщения. "
        + "Дайте мне права на удаление и бан, или если больше не нуждаетесь в моих услугах "
        + "- удалите меня из чата. Спасибо.";

    private static readonly TimeSpan NagSelfDeleteAfter = TimeSpan.FromMinutes(30);

    // Только для free-чатов: если автобан не смог удалить сообщение (нет прав), ждём 5 сек
    // (вдруг удалит другой бот), затем постим публичный реплай с просьбой выдать права.
    // Реплай на исходный спам сам служит проверкой существования: если сообщение уже удалено,
    // SendMessage бросит ApiRequestException и мы просто выйдем.
    private async Task NagForDeleteRights(Message message, CancellationToken stoppingToken)
    {
        var chat = message.Chat;
        if (_config.NonFreeChat(chat.Id))
            return;

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            var nag = await _bot.SendMessage(chat.Id, NoRightsNag, replyParameters: message, cancellationToken: stoppingToken);
            _bot.DeleteMessageLater(nag, NagSelfDeleteAfter, _logger, stoppingToken)
                .FireAndForget(_logger, nameof(Utils.DeleteMessageLater));
        }
        catch (ApiRequestException e)
        {
            _logger.LogInformation(e, "Cannot post public nag reply");
        }
    }

    private void WatchNewcomer(Chat chat, User user, CancellationToken stoppingToken)
    {
        if (!_config.BlacklistAutoBan)
            return;

        var key = (chat.Id, user.Id);
        StopWatchingNewcomer(key);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        if (!_newcomersOnWatch.TryAdd(key, cts))
        {
            cts.Dispose();
            return;
        }

        CheckNewcomerBanlistLater(chat, user, key, cts, cts.Token).FireAndForget(_logger, nameof(CheckNewcomerBanlistLater));
    }

    private void StopWatchingNewcomer((long ChatId, long UserId) key)
    {
        if (!_newcomersOnWatch.TryRemove(key, out var cts))
            return;

        cts.Cancel();
        cts.Dispose();
    }

    private async Task CheckNewcomerBanlistLater(
        Chat chat,
        User user,
        (long ChatId, long UserId) key,
        CancellationTokenSource cts,
        CancellationToken stoppingToken
    )
    {
        try
        {
            var previousCheck = TimeSpan.Zero;
            foreach (var checkAfter in NewcomerBanlistCheckAfterJoin)
            {
                await Task.Delay(checkAfter - previousCheck, stoppingToken);
                previousCheck = checkAfter;

                if (!await _userManager.InBanlist(user.Id))
                    continue;

                _logger.LogInformation(
                    "Newcomer in banlist. Chat {ChatId} {ChatTitle}, User {UserId} {User}, Joined check {Hours}h",
                    chat.Id,
                    chat.Title,
                    user.Id,
                    Utils.FullName(user),
                    checkAfter.TotalHours
                );

                try
                {
                    var stats = _statistics.Stats.GetOrAdd(chat.Id, new Stats(chat.Title) { Id = chat.Id });
                    stats.BlacklistBanned++;
                    await _bot.BanChatMember(chat.Id, user.Id, revokeMessages: false, cancellationToken: stoppingToken);
                }
                catch (Exception e)
                {
                    _logger.LogWarning(e, "Unable to ban newcomer from delayed banlist check");
                    if (_config.NonFreeChat(chat.Id))
                    {
                        await _bot.SendMessage(
                            _config.GetAdminChat(chat.Id),
                            $"Не могу забанить нового участника из блеклиста. Не хватает могущества? Сходите забаньте руками, чат {chat.Title}",
                            cancellationToken: stoppingToken
                        );
                    }
                }

                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            _logger.LogWarning(e, nameof(CheckNewcomerBanlistLater));
        }
        finally
        {
            if (_newcomersOnWatch.TryGetValue(key, out var currentCts) && ReferenceEquals(currentCts, cts))
                _newcomersOnWatch.TryRemove(key, out _);
            cts.Dispose();
        }
    }

    private async Task HandleBadMessage(Message message, User user, CancellationToken stoppingToken)
    {
        try
        {
            var chat = message.Chat;
            var stats = _statistics.Stats.GetOrAdd(chat.Id, new Stats(chat.Title) { Id = chat.Id });
            stats.KnownBadMessage++;
            await _bot.DeleteMessage(chat, message.MessageId, stoppingToken);
            await _bot.BanChatMember(chat.Id, user.Id, cancellationToken: stoppingToken);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Unable to ban");
        }
    }

    private async Task HandleChatMemberUpdated(Update update, CancellationToken stoppingToken)
    {
        var chatMember = update.ChatMember;
        Debug.Assert(chatMember != null);
        var newChatMember = chatMember.NewChatMember;
        var key = (chatMember.Chat.Id, newChatMember.User.Id);
        switch (newChatMember.Status)
        {
            case ChatMemberStatus.Member:
            {
                if (chatMember.OldChatMember.Status == ChatMemberStatus.Left)
                {
                    _logger.LogDebug(
                        "New chat member in chat {Chat}: {First} {Last} @{Username}; Id = {Id}",
                        chatMember.Chat.Title,
                        newChatMember.User.FirstName,
                        newChatMember.User.LastName,
                        newChatMember.User.Username,
                        newChatMember.User.Id
                    );
                    await _captchaManager.IntroFlow(newChatMember.User, chatMember.Chat);
                    WatchNewcomer(chatMember.Chat, newChatMember.User, stoppingToken);
                }
                break;
            }
            case ChatMemberStatus.Kicked or ChatMemberStatus.Restricted:
                StopWatchingNewcomer(key);
                if (!_config.NonFreeChat(chatMember.Chat.Id))
                    break;

                var action = newChatMember.Status == ChatMemberStatus.Kicked ? "забанил(а)" : "дал(а) ридонли";
                var user = newChatMember.User;
                var messages = _recentMessagesStorage.Get(user.Id, chatMember.Chat.Id);
                var lastMessage = messages.Count > 0 ? messages[^1] : null;
                var lastMessageText = lastMessage == null ? null : Utils.TextWithLinks(lastMessage);
                var tailMessage = string.IsNullOrWhiteSpace(lastMessageText)
                    ? "Если его забанили за спам, а ML не распознал спам - киньте его сообщение сюда."
                    : $"Его/её последним сообщением было:{Environment.NewLine}{lastMessageText}";
                var mentionAt = user.Username != null ? $" @{user.Username}" : "";
                await _bot.SendMessage(
                    _config.GetAdminChat(chatMember.Chat.Id),
                    $"В чате {chatMember.Chat.Title} юзеру {Utils.FullName(user)}{mentionAt} {action} {Utils.FullName(chatMember.From)}. {tailMessage}",
                    cancellationToken: stoppingToken
                );
                break;
            case ChatMemberStatus.Left:
                StopWatchingNewcomer(key);
                break;
        }
    }

    private async Task ForwardToFallbackAdmin(Message message, User user, string reason, CancellationToken stoppingToken)
    {
        var chat = message.Chat;
        var forward = await ForwardOrSendAdminFallback(_config.AdminChatId, message, stoppingToken);
        var postLink = Utils.LinkToMessage(chat, message.MessageId);
        await _bot.SendMessage(
            _config.AdminChatId,
            $"{reason}{Environment.NewLine}Юзер {Utils.FullName(user)} из чата {chat.Title}{Environment.NewLine}{postLink}",
            replyParameters: forward,
            cancellationToken: stoppingToken
        );
    }

    private async Task DontDeleteButReportMessage(Message message, string? reason = null, CancellationToken stoppingToken = default)
    {
        _logger.LogDebug("DontDeleteButReportMessage");
        if (!_config.NonFreeChat(message.Chat.Id))
            return;
        var fromChat = message.SenderChat;
        var user = message.From!;
        var admChat = _config.GetAdminChat(message.Chat.Id);
        if (await ForwardUndeletedOrSendAdminFallback(admChat, message, stoppingToken) is not { } forward)
            return;
        var callbackData = fromChat == null ? $"ban_{message.Chat.Id}_{user.Id}" : $"banchan_{message.Chat.Id}_{fromChat.Id}";

        var postLink = Utils.LinkToMessage(message.Chat, message.MessageId);
        var reply = "";
        if (message.ReplyToMessage != null)
            reply = $"{Environment.NewLine}реплай на {Utils.LinkToMessage(message.Chat, message.ReplyToMessage.MessageId)}";

        var msg =
            reason
            ?? "Это подозрительное сообщение - например, картинка/видео/кружок/голосовуха без подписи от 'нового' юзера, или сообщение от канала";
        var editedMessageNote = message.EditDate != null ? $"{Environment.NewLine}Проверка редактированного сообщения (не оригинала)" : "";
        await _bot.SendMessage(
            admChat,
            $"Сообщение НЕ удалено{editedMessageNote}{Environment.NewLine}{msg}{Environment.NewLine}Юзер {Utils.FullName(user)} из чата {message.Chat.Title}{Environment.NewLine}{postLink}{reply}",
            replyParameters: forward.Message,
            replyMarkup: new InlineKeyboardMarkup(
                new InlineKeyboardButton(Consts.BanButton) { CallbackData = callbackData },
                new InlineKeyboardButton(Consts.OkButton) { CallbackData = "noop" }
            ),
            cancellationToken: stoppingToken
        );
    }

    private async Task DontDeleteButReportMessageWithApprove(
        Message message,
        long userId,
        string? reason = null,
        CancellationToken stoppingToken = default
    )
    {
        _logger.LogDebug("DontDeleteButReportMessageWithApprove");
        var user = message.From!;
        var admChat = _config.GetAdminChat(message.Chat.Id);
        if (await ForwardUndeletedOrSendAdminFallback(admChat, message, stoppingToken) is not { } forward)
            return;

        var postLink = Utils.LinkToMessage(message.Chat, message.MessageId);
        var reply = "";
        if (message.ReplyToMessage != null)
            reply = $"{Environment.NewLine}реплай на {Utils.LinkToMessage(message.Chat, message.ReplyToMessage.MessageId)}";

        var msg =
            reason
            ?? "Это подозрительное сообщение - например, картинка/видео/кружок/голосовуха без подписи от 'нового' юзера, или сообщение от канала";
        await _bot.SendMessage(
            admChat,
            $"Сообщение НЕ удалено{Environment.NewLine}{msg}{Environment.NewLine}Юзер {Utils.FullName(user)} из чата {message.Chat.Title}{Environment.NewLine}{postLink}{reply}",
            replyParameters: forward.Message,
            replyMarkup: new InlineKeyboardMarkup(
                new InlineKeyboardButton(Consts.BanButton) { CallbackData = $"banNoMark_{message.Chat.Id}_{user.Id}" },
                new InlineKeyboardButton(Consts.OkButton) { CallbackData = $"attOk_{userId}" },
                new InlineKeyboardButton(Consts.ApproveButton) { CallbackData = $"approve_{userId}" }
            ),
            cancellationToken: stoppingToken
        );
    }

    private async Task DeleteAndReportMessage(Message message, string reason, CancellationToken stoppingToken)
    {
        _logger.LogDebug("DeleteAndReportMessage");
        var admChat = _config.GetAdminChat(message.Chat.Id);

        var user = message.From!;
        var fromChat = message.SenderChat;
        Message? forward = null;
        if (_config.NonFreeChat(message.Chat.Id))
            forward = await ForwardOrSendAdminFallback(admChat, message, stoppingToken);

        var restoreKey = $"restore_{IdGenerator.NextBase62()}";
        _logger.LogDebug("DeleteAndReportMessage: generated restoreKey={RestoreKey}", restoreKey);
        var deletedInfo = new DeletedMessageInfo(
            restoreKey,
            message.Chat.Id,
            user.Id,
            user.FirstName,
            user.LastName,
            user.Username,
            message.Text,
            message.Caption,
            message.Photo?.LastOrDefault()?.FileId,
            message.Video?.FileId,
            message.ReplyToMessage?.MessageId
        );
        await _hybridCache.SetAsync(
            restoreKey,
            deletedInfo,
            new HybridCacheEntryOptions { LocalCacheExpiration = TimeSpan.FromHours(24) },
            cancellationToken: stoppingToken
        );
        _logger.LogDebug(
            "Stored deletedInfo in cache: key={RestoreKey}, chatId={ChatId}, userId={UserId}",
            restoreKey,
            message.Chat.Id,
            user.Id
        );

        var deletionMessagePart = $"Причина: {reason}";
        try
        {
            await _bot.DeleteMessage(message.Chat.Id, message.MessageId, cancellationToken: stoppingToken);
            await _bot.RestrictChatMember(
                message.Chat.Id,
                user!.Id,
                new ChatPermissions(false),
                untilDate: DateTime.UtcNow.AddMinutes(10),
                cancellationToken: stoppingToken
            );
            deletionMessagePart = $"Сообщение УДАЛЕНО. Даём ридонли на 10 минут. {deletionMessagePart}";
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Unable to delete");
            deletionMessagePart = $"Сообщение НЕ удалено или юзеру не дали ридонли (не хватило могущества?). {deletionMessagePart}";
        }

        if (!_config.NonFreeChat(message.Chat.Id))
            return;

        var callbackDataBan = fromChat == null ? $"ban_{message.Chat.Id}_{user.Id}" : $"banchan_{message.Chat.Id}_{fromChat.Id}";
        var postLink = Utils.LinkToMessage(message.Chat, message.MessageId);
        var reply = "";
        if (message.ReplyToMessage != null)
            reply = $"{Environment.NewLine}реплай на {Utils.LinkToMessage(message.Chat, message.ReplyToMessage.MessageId)}";

        var row = new List<InlineKeyboardButton>([
            new InlineKeyboardButton(Consts.BanButton) { CallbackData = callbackDataBan },
            new InlineKeyboardButton(Consts.RestoreButton) { CallbackData = restoreKey },
            new InlineKeyboardButton(Consts.ApproveButton) { CallbackData = $"approve_{user.Id}_{restoreKey}" },
        ]);

        var username = user.Username == null ? "" : $" @{user.Username}";
        await _bot.SendMessage(
            admChat,
            $"{deletionMessagePart}{Environment.NewLine}Юзер {Utils.FullName(user)}{username} из чата {message.Chat.Title}{Environment.NewLine}{postLink}{reply}",
            replyParameters: forward,
            replyMarkup: new InlineKeyboardMarkup(row),
            cancellationToken: stoppingToken
        );
    }

    internal static AdminForwardFallbackMessage? BuildAdminForwardFallbackMessage(Message message)
    {
        if (message.Photo?.LastOrDefault()?.FileId is { Length: > 0 } photoFileId)
            return new AdminForwardFallbackMessage(AdminForwardFallbackMessageKind.Photo, FileId: photoFileId, Caption: message.Caption);

        if (message.Video?.FileId is { Length: > 0 } videoFileId)
            return new AdminForwardFallbackMessage(AdminForwardFallbackMessageKind.Video, FileId: videoFileId, Caption: message.Caption);

        if (message.Text is { Length: > 0 } text)
            return new AdminForwardFallbackMessage(AdminForwardFallbackMessageKind.Text, Text: text);

        if (message.Caption is { Length: > 0 } caption)
            return new AdminForwardFallbackMessage(AdminForwardFallbackMessageKind.Text, Text: caption);

        return null;
    }

    private sealed record AdminForward(Message? Message);

    /// <summary>
    /// Like <see cref="ForwardOrSendAdminFallback"/>, but returns null when the message is already gone from the chat
    /// (e.g. deleted by its author or another bot while we waited for the LLM), so there is nothing left to report.
    /// </summary>
    private async Task<AdminForward?> ForwardUndeletedOrSendAdminFallback(ChatId admChat, Message message, CancellationToken stoppingToken)
    {
        try
        {
            return new AdminForward(
                await _bot.ForwardMessage(admChat, message.Chat.Id, message.MessageId, cancellationToken: stoppingToken)
            );
        }
        catch (ApiRequestException are) when (IsMessageGone(are))
        {
            _logger.LogInformation("Message is already deleted from the chat, not reporting it");
            return null;
        }
        catch (ApiRequestException are)
        {
            _logger.LogInformation(are, "Cannot forward");
        }

        return new AdminForward(await SendAdminFallback(admChat, message, stoppingToken));
    }

    private static bool IsMessageGone(ApiRequestException e) =>
        e.Message is "Bad Request: message to forward not found" or "Bad Request: MESSAGE_ID_INVALID";

    private async Task<Message?> ForwardOrSendAdminFallback(ChatId admChat, Message message, CancellationToken stoppingToken)
    {
        try
        {
            return await _bot.ForwardMessage(admChat, message.Chat.Id, message.MessageId, cancellationToken: stoppingToken);
        }
        catch (ApiRequestException are)
        {
            _logger.LogInformation(are, "Cannot forward");
        }

        return await SendAdminFallback(admChat, message, stoppingToken);
    }

    private async Task<Message?> SendAdminFallback(ChatId admChat, Message message, CancellationToken stoppingToken)
    {
        var fallback = BuildAdminForwardFallbackMessage(message);
        if (fallback == null)
        {
            _logger.LogInformation("Cannot build fallback message for admin chat");
            return null;
        }

        try
        {
            return fallback.Kind switch
            {
                AdminForwardFallbackMessageKind.Photo => await _bot.SendPhoto(
                    admChat,
                    new InputFileId(fallback.FileId!),
                    caption: fallback.Caption,
                    cancellationToken: stoppingToken
                ),
                AdminForwardFallbackMessageKind.Video => await _bot.SendVideo(
                    admChat,
                    new InputFileId(fallback.FileId!),
                    caption: fallback.Caption,
                    cancellationToken: stoppingToken
                ),
                _ => await _bot.SendMessage(admChat, fallback.Text!, cancellationToken: stoppingToken),
            };
        }
        catch (ApiRequestException are)
        {
            _logger.LogInformation(are, "Cannot send fallback message to admin chat");
            return null;
        }
    }
}

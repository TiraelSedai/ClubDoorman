namespace ClubDoorman;

internal static class ModerationLog
{
    /// <summary>
    /// One template for every ban, deletion and report decided by the checks, so they can be filtered and counted by {Action}.
    /// Banlist bans, admin button bans and restores are not here, they log their own lines.
    /// </summary>
    public static void LogModeration(
        this ILogger logger,
        string action,
        long chatId,
        string? chatTitle,
        long userId,
        string userName,
        int messageId,
        string reason
    ) =>
        logger.LogInformation(
            "{Action}. Chat {ChatId} {ChatTitle}, user {UserId} {User}, message {MessageId}: {Reason}",
            action,
            chatId,
            chatTitle,
            userId,
            userName,
            messageId,
            reason
        );
}

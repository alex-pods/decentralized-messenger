namespace Messenger.Api.Services;

internal sealed record SecretChatOptions(bool Enabled, TimeSpan Retention)
{
    internal static SecretChatOptions Read(IConfiguration config)
    {
        var days = config.GetValue<int?>("MESSENGER_SECRET_RETENTION_DAYS") ?? 30;
        if (days is < 1 or > 365)
            throw new InvalidOperationException("MESSENGER_SECRET_RETENTION_DAYS must be between 1 and 365.");
        return new(config.GetValue<bool>("MESSENGER_SECRET_CHATS"), TimeSpan.FromDays(days));
    }
}

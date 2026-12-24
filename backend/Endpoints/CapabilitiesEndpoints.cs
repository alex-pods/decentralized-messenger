using Messenger.Api.Antispam;
using Messenger.Api.Services;

namespace Messenger.Api.Endpoints;

internal static class CapabilitiesEndpoints
{
    internal sealed class PublicRead;

    internal static void MapCapabilitiesEndpoints(this WebApplication app)
    {
        app.MapGet("/capabilities", (AntispamService antispam, AntispamMediaCatalog media, SecretChatOptions secret) => Results.Ok(new
        {
            message_relay = true,
            secret_chat = secret.Enabled ? Messenger.SecretChats.SecretChatWire.Version : 0,
            antispam = new { enabled = antispam.Enabled, protocol = 1, concentration = antispam.Enabled && media.Available }
        }))
        .WithMetadata(new PublicRead())
        .WithSummary("Возможности сервера");
    }
}

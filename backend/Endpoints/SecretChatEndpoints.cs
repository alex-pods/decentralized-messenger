using System.Text.Json;
using Messenger.Api.Common.Errors;
using Messenger.Api.Repositories;
using Messenger.Api.Services;
using Messenger.Identifiers;
using Messenger.SecretChats;

namespace Messenger.Api.Endpoints;

internal static class SecretChatEndpoints
{
    internal sealed class BoundedBody;

    internal static void MapSecretChats(this WebApplication app)
    {
        if (!app.Services.GetRequiredService<SecretChatOptions>().Enabled) return;
        var group = app.MapGroup("/secret").WithMetadata(new BoundedBody());
        group.MapPost("/challenge", (HttpContext http, SecretDeviceProof proof) =>
            Results.Ok(proof.Issue(CurrentUser.GetId(http))));
        group.MapPost("/request", Execute);
    }

    static async Task<IResult> Execute(SecretRequest request, HttpContext http, SecretDeviceProof proof, SecretChatsRepository store)
    {
        if (!SecretChatWire.IsHex(request.DeviceId, 64) || !SecretChatWire.IsHex(request.Nonce, 64) ||
            request.Content is not { Length: > 0 and <= 24000 } ||
            request.Operation is not ("register" or "devices" or "list" or "invite" or "accept" or "confirm" or "send" or "read"))
            throw Invalid();
        var user = CurrentUser.GetId(http);
        var device = request.DeviceId;
        if (request.Operation == "register")
        {
            var registration = Body<SecretRegistration>(request);
            if (!OlmValue(registration.SigningKey, 32) || !OlmValue(registration.ExchangeKey, 32))
                throw Invalid();
            proof.Verify(user, request, registration.AuthKey);
            await store.Register(user, device, registration);
            return Results.NoContent();
        }

        var key = await store.AuthKey(user, device)
            ?? throw AppException.Unauthorized("Не удалось подтвердить устройство.");
        proof.Verify(user, request, key);
        switch (request.Operation)
        {
            case "devices":
                var target = Body<SecretDirectory>(request).UserId;
                if (!EntityIds.IsUser(target) || target == user) throw Invalid();
                return Results.Ok(await store.Devices(target));
            case "list":
                return Results.Ok(await store.List(device));
            case "invite":
                var invitation = Body<SecretInvite>(request);
                CheckChat(invitation.ChatId);
                if (!SecretChatWire.IsHex(invitation.RecipientDeviceId, 64) ||
                    !SecretChatWire.IsSuite(invitation.Suite)) throw Invalid();
                return Results.Ok(await store.Invite(user, device, invitation));
            case "accept":
                var acceptance = Body<SecretAccept>(request);
                CheckChat(acceptance.ChatId);
                var suite = await store.Suite(acceptance.ChatId) ?? throw Invalid();
                if (!PrekeyValue(acceptance.Prekey, suite) || !OlmValue(acceptance.Signature, 64)) throw Invalid();
                return Results.Ok(await store.Accept(device, acceptance));
            case "confirm":
                var confirmation = Body<SecretConfirm>(request);
                CheckChat(confirmation.ChatId);
                if (confirmation.Bootstrap is { } bootstrap) CheckPacket(confirmation.ChatId, bootstrap);
                return Results.Ok(await store.Confirm(device, confirmation));
            case "send":
                var post = Body<SecretPost>(request);
                CheckChat(post.ChatId);
                CheckPacket(post.ChatId, post.Packet);
                return Results.Ok(await store.Post(device, post));
            case "read":
                var read = Body<SecretRead>(request);
                CheckChat(read.ChatId);
                if (read.After < 0) throw Invalid();
                return Results.Ok(await store.Read(device, read));
            default:
                throw Invalid();
        }
    }

    static T Body<T>(SecretRequest request) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(request.Content, SecretChatWire.Json) ?? throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
    }

    static void CheckChat(string id)
    {
        if (!EntityIds.IsChat(id)) throw Invalid();
    }

    static void CheckPacket(string chat, SecretPacket? packet)
    {
        if (packet == null || !EntityIds.IsMessageInChat(packet.Id, chat) || packet.Kind is not (0 or 1) ||
            packet.Ciphertext is not { Length: > 0 and <= SecretChatWire.CiphertextLimit })
            throw Invalid();
        var decoded = new byte[packet.Ciphertext.Length];
        if (!Convert.TryFromBase64String(packet.Ciphertext, decoded, out var length) ||
            length < 32 || Convert.ToBase64String(decoded.AsSpan(0, length)) != packet.Ciphertext)
            throw Invalid();
    }

    /// Prekey shape depends on the room's suite: an unpadded Curve25519 key
    /// for "olm", a padded ML-KEM-768 encapsulation key for "pq1".
    static bool PrekeyValue(string? value, string suite) =>
        suite == SecretChatWire.Pq1Suite
            ? SecretChatWire.Base64(value, SecretChatWire.PrekeyBytes(suite))
            : OlmValue(value, SecretChatWire.PrekeyBytes(suite));

    static bool OlmValue(string? value, int bytes)
    {
        var padding = (3 - bytes % 3) % 3;
        return value != null && !value.Contains('=') && SecretChatWire.Base64(value + new string('=', padding), bytes);
    }

    static AppException Invalid() => AppException.BadRequest("Некорректный запрос секретного чата.");
}

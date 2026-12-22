using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Messenger.Api.Common.Errors;
using Messenger.Identity;
using Microsoft.AspNetCore.Http.Features;

namespace Messenger.Api.Replication;

internal sealed partial class ReplicationNode
{
    private readonly SemaphoreSlim changeGate = new(1, 1);
    private readonly Guid revision = Guid.NewGuid();
    private volatile bool restartRequested;
    internal bool RestartRequested => restartRequested;
    private sealed record Change(Guid Revision, string? Role, string? Source, int Interval, bool PreviousStopped);

    private async Task Admin(HttpContext context, bool promote)
    {
        if (options.AdminToken == null)
            throw AppException.NotFound("Управление репликацией отключено.");
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()),
                Encoding.UTF8.GetBytes("Bearer " + options.AdminToken)))
            throw AppException.Unauthorized("Неверный ключ администратора.");
        if (!promote && HttpMethods.IsGet(context.Request.Method))
        {
            await context.Response.WriteAsJsonAsync(new
            {
                revision, role = options.Role, status, interval = options.Interval,
                source = options.Source == null ? null : new Uri(options.Source, "../").AbsoluteUri.TrimEnd('/')
            });
            return;
        }
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.StatusCode = 405;
            return;
        }
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = 4096;
        if (!context.Request.HasJsonContentType() || context.Request.ContentLength > 4096)
            throw AppException.BadRequest("Неверный формат настроек.");
        Change? change;
        try { change = await context.Request.ReadFromJsonAsync<Change>(); }
        catch (JsonException) { throw AppException.BadRequest("Неверный формат настроек."); }
        if (change == null || change.Revision != revision || restartRequested)
            throw AppException.Conflict("refresh", "Настройки изменились. Обновите состояние узла.");
        if (!await changeGate.WaitAsync(TimeSpan.FromSeconds(3), context.RequestAborted))
            throw AppException.Conflict("busy", "Идёт синхронизация. Повторите после завершения.");
        try
        {
            if (restartRequested) throw AppException.Conflict("busy", "Сервер перезапускается.");
            var settings = await ValidateChange(change, promote, context.RequestAborted);
            var temp = options.SettingsFile + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(settings), context.RequestAborted);
                File.Move(temp, options.SettingsFile, overwrite: true);
            }
            finally { File.Delete(temp); }
            restartRequested = true;
        }
        finally { changeGate.Release(); }

        context.Response.StatusCode = 202;
        try { await context.Response.WriteAsJsonAsync(new { restarting = true }); }
        finally { context.RequestServices.GetRequiredService<IHostApplicationLifetime>().StopApplication(); }
    }

    private async Task<NodeSettings> ValidateChange(Change change, bool promote, CancellationToken ct)
    {
        if (promote)
        {
            if (!options.IsReplica || !change.PreviousStopped || status.LastSuccessUtc == null)
                throw AppException.Conflict("not_ready", "Нужна полная копия и подтверждение остановки прежнего сервера.");
            try { await CheckPromotion(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                or CryptographicException or Microsoft.Data.Sqlite.SqliteException or JsonException)
            {
                throw AppException.Conflict("corrupt", "Копия не прошла проверку. Дождитесь успешной синхронизации.");
            }
            return new("primary", null, 30, true);
        }

        if ((change.Role is "primary" or "standalone") && !options.IsReplica)
            return new(change.Role, null, 30, false);
        if (change.Role != "replica" || !(options.IsReplica || options.IsSetup))
            throw AppException.Conflict("invalid_role", "Нельзя заменить рабочую базу репликой или повысить её сменой режима.");
        if (change.Interval is < 1 or > 86400)
            throw AppException.BadRequest("Интервал должен быть от 1 до 86 400 секунд.");
        Uri source;
        try { source = ReplicationOptions.ParseSource(change.Source); }
        catch (InvalidOperationException) { throw AppException.BadRequest("Укажите HTTPS-адрес основного сервера."); }
        if (source != options.Source) await VerifySource(source, ct);
        return new("replica", change.Source, change.Interval, false);
    }

    // Do not forward the shared pull credential to a newly entered URL before it proves its identity.
    private async Task VerifySource(Uri source, CancellationToken ct)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { BaseAddress = source, Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 8192 };
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(ServerIdentityProof.NonceSize);
            using var response = await client.PostAsJsonAsync("../" + ServerIdentityProof.Path,
                new { nonce = Convert.ToBase64String(nonce) }, ct);
            response.EnsureSuccessStatusCode();
            using var proof = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(identity.PublicKey), out _);
            if (!verifier.VerifyData(ServerIdentityProof.Payload(nonce),
                proof.RootElement.GetProperty("signature").GetBytesFromBase64(), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw AppException.BadRequest("Ключ подписи основного сервера не совпадает.");
            client.DefaultRequestHeaders.Authorization = new("Bearer", options.Token);
            using var state = await client.GetAsync("status", ct);
            if (!state.IsSuccessStatusCode)
                throw AppException.BadRequest("Проверьте роль основного сервера и общий токен репликации.");
            using var details = JsonDocument.Parse(await state.Content.ReadAsByteArrayAsync(ct));
            if (details.RootElement.GetProperty("role").GetString() != "primary")
                throw AppException.BadRequest("По этому адресу нет основного сервера.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
            or KeyNotFoundException or FormatException or CryptographicException or InvalidOperationException)
        {
            throw AppException.BadRequest("Не удалось проверить основной сервер. Проверьте адрес и подключение.");
        }
    }
}

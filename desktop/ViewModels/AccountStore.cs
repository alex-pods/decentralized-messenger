using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MessengerDesktop;

public sealed record AccountIdentity(string Scope, string UserId)
{
    public static AccountIdentity Create(string server, string userId, string? serverFingerprint = null) =>
        new(serverFingerprint == null ? "url:" + AccountStore.NormalizeServer(server) : "key:" + serverFingerprint, userId);
}

public sealed record StoredAccount(
    string Server,
    string UserId,
    string Tag,
    string DisplayName,
    string Token,
    bool NeedsLogin = false,
    string? ServerFingerprint = null)
{
    public AccountIdentity Identity => AccountIdentity.Create(Server, UserId, ServerFingerprint);

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Server = {Server}, UserId = {UserId}, Tag = {Tag}, DisplayName = {DisplayName}, NeedsLogin = {NeedsLogin}");
        return true;
    }
}

public sealed class AccountData
{
    public List<StoredAccount> Accounts { get; set; } = new();
    public AccountIdentity? ActiveAccount { get; set; }
    [JsonIgnore] public string? Warning { get; set; }
}

public static class AccountStore
{
    public const int MaxAccounts = 5;

    static readonly object Gate = new();
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    static string? _pendingLoadWarning;

    internal static string FilePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "messenger-desktop", "accounts.json");

    static string LegacyFilePath => SessionStore.FilePath;
    static AppDatabase Database => AppDatabase.ForFile(FilePath);

    public static AccountData Load()
    {
        lock (Gate)
        {
            using var storageLock = LocalEncryptedFile.Lock(FilePath);
            return LoadLocked();
        }
    }

    public static string? TakeLoadWarning()
    {
        lock (Gate)
        {
            var warning = _pendingLoadWarning;
            _pendingLoadWarning = null;
            return warning;
        }
    }

    internal static string? LegacyServerForLogin()
    {
        if (!File.Exists(LegacyFilePath)) return null;
        try
        {
            var saved = LocalEncryptedFile.ReadJson<SessionStore.Saved>(LegacyFilePath);
            return string.IsNullOrWhiteSpace(saved.Server) ? null : saved.Server;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or CryptographicException)
        {
            return null;
        }
    }

    public static async Task<bool> MigrateLegacyAsync(
        Func<SessionStore.Saved, CancellationToken, Task<(ProfileDto Profile, string? Fingerprint, string Address)>> getProfile,
        CancellationToken cancellationToken = default)
    {
        lock (Gate)
        {
            if (!File.Exists(LegacyFilePath)) return false;
            if (Database.Exists(FilePath))
            {
                _ = SessionStore.Load(); // Seal a remaining legacy session even when accounts already exist.
                return false;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var saved = LocalEncryptedFile.ReadJson<SessionStore.Saved>(LegacyFilePath);
        if (string.IsNullOrWhiteSpace(saved.Server) || string.IsNullOrWhiteSpace(saved.Token))
            throw new InvalidDataException("В старой сессии отсутствуют сервер или токен");

        var (profile, fingerprint, address) = await getProfile(saved, cancellationToken);
        if (!Messenger.Identifiers.EntityIds.IsUser(profile.Id))
            throw new InvalidDataException("Сервер не вернул идентификатор пользователя для старой сессии");
        var account = new StoredAccount(
            NormalizeServer(address), profile.Id, profile.Tag ?? "", profile.DisplayName ?? "", saved.Token,
            ServerFingerprint: fingerprint);
        lock (Gate)
        {
            using var storageLock = LocalEncryptedFile.Lock(FilePath);
            if (Database.Exists(FilePath)) return false;
            SaveLocked(new AccountData { Accounts = [account], ActiveAccount = account.Identity });
            var warning = DeleteLegacyFileIfPresent();
            if (warning is not null) throw new IOException(warning);
        }
        return true;
    }

    public static StoredAccount? Find(AccountIdentity identity) =>
        Load().Accounts.FirstOrDefault(account => account.Identity == identity);

    public static AccountData AddOrUpdate(StoredAccount account, bool makeActive = true, AccountIdentity? replace = null)
    {
        lock (Gate)
        {
            using var storageLock = LocalEncryptedFile.Lock(FilePath);
            var data = LoadLocked();
            var normalized = account with { Server = NormalizeServer(account.Server) };
            if (string.IsNullOrWhiteSpace(normalized.Server) || !Messenger.Identifiers.EntityIds.IsUser(normalized.UserId) ||
                string.IsNullOrWhiteSpace(normalized.Token))
                throw new ArgumentException("Для аккаунта нужны сервер, корректный UserId и токен", nameof(account));
            if (replace != null && replace != normalized.Identity)
            {
                data.Accounts.RemoveAll(item => item.Identity == replace);
                if (data.ActiveAccount == replace) data.ActiveAccount = normalized.Identity;
            }
            var index = data.Accounts.FindIndex(item => item.Identity == normalized.Identity);
            if (index < 0 && data.Accounts.Count >= MaxAccounts)
                throw new InvalidOperationException($"Можно добавить не более {MaxAccounts} аккаунтов");
            if (index < 0) data.Accounts.Add(normalized);
            else data.Accounts[index] = normalized;
            if (makeActive) data.ActiveAccount = normalized.Identity;
            SaveLocked(data);
            data.Warning ??= DeleteLegacyFileIfPresent();
            return data;
        }
    }

    public static StoredAccount? MarkNeedsLogin(AccountIdentity identity)
    {
        lock (Gate)
        {
            using var storageLock = LocalEncryptedFile.Lock(FilePath);
            var data = LoadLocked();
            var index = data.Accounts.FindIndex(account => account.Identity == identity);
            if (index < 0) return null;
            data.Accounts[index] = data.Accounts[index] with { NeedsLogin = true };
            SaveLocked(data);
            return data.Accounts[index];
        }
    }

    public static StoredAccount? Remove(AccountIdentity identity)
    {
        lock (Gate)
        {
            using var storageLock = LocalEncryptedFile.Lock(FilePath);
            var data = LoadLocked();
            var index = data.Accounts.FindIndex(account => account.Identity == identity);
            if (index < 0) return null;
            var wasActive = data.ActiveAccount == identity;
            data.Accounts.RemoveAt(index);
            if (wasActive)
            {
                var count = data.Accounts.Count;
                var start = count == 0 ? 0 : index % count;
                var ordered = data.Accounts.Skip(start).Concat(data.Accounts.Take(start)).ToList();
                var selectedNext = ordered.FirstOrDefault(account => !account.NeedsLogin) ?? ordered.FirstOrDefault();
                data.ActiveAccount = selectedNext?.Identity;
            }
            else if (data.ActiveAccount is { } active && !data.Accounts.Any(account => account.Identity == active))
                data.ActiveAccount = (data.Accounts.FirstOrDefault(account => !account.NeedsLogin) ??
                    data.Accounts.FirstOrDefault())?.Identity;
            SaveLocked(data);
            return wasActive && data.ActiveAccount is { } next
                ? data.Accounts.FirstOrDefault(account => account.Identity == next)
                : null;
        }
    }

    internal static string NormalizeServer(string? server)
    {
        var value = server?.Trim().TrimEnd('/') ?? "";
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return value;
        var builder = new UriBuilder(uri) { Host = uri.Host.ToLowerInvariant() };
        return builder.Uri.AbsoluteUri.TrimEnd('/');
    }

    static AccountData LoadLocked()
    {
        if (!Database.Exists(FilePath)) return new();
        AccountData data;
        try
        {
            data = Normalize(Database.ReadJson<AccountData>(FilePath, Json, ReadAccountData));
        }
        catch (Exception ex) when (File.Exists(FilePath) && ex is JsonException or InvalidDataException)
        {
            var corruptPath = QuarantineCorruptFile();
            var warning = $"Список аккаунтов повреждён. Копия сохранена в {Path.GetFileName(corruptPath)}.";
            _pendingLoadWarning ??= warning;
            return new AccountData
            {
                Warning = warning
            };
        }
        return data;
    }

    static AccountData Normalize(AccountData data)
    {
        var accounts = new List<StoredAccount>();
        var warnings = new List<string>();
        foreach (var account in data.Accounts ?? [])
        {
            if (account is null)
            {
                warnings.Add("В списке были пропущены пустые записи.");
                continue;
            }
            if ((!Messenger.Identifiers.EntityIds.IsUser(account.UserId) && !IsNumericLegacyId(account.UserId)) || string.IsNullOrWhiteSpace(account.Server))
            {
                warnings.Add("В списке были пропущены записи с некорректной идентичностью.");
                continue;
            }
            var normalized = account with { Server = NormalizeServer(account.Server) };
            if (string.IsNullOrWhiteSpace(normalized.Token))
            {
                normalized = normalized with { NeedsLogin = true };
                warnings.Add($"Для аккаунта @{normalized.Tag} требуется повторный вход (токен отсутствует).");
            }
            var duplicate = accounts.FindIndex(item => item.Identity == normalized.Identity);
            if (duplicate >= 0)
            {
                accounts[duplicate] = normalized;
                warnings.Add("Повторяющиеся записи аккаунтов объединены.");
            }
            else
            {
                accounts.Add(normalized);
                if (accounts.Count == MaxAccounts + 1)
                    warnings.Add($"В файле больше {MaxAccounts} аккаунтов; лишние записи сохранены.");
            }
        }
        var active = data.ActiveAccount;
        if (active is not null && !accounts.Any(account => account.Identity == active))
            active = accounts.FirstOrDefault()?.Identity;
        return new AccountData
        {
            Accounts = accounts,
            ActiveAccount = active ?? accounts.FirstOrDefault()?.Identity,
            Warning = string.Join(Environment.NewLine, new[] { data.Warning, string.Join(Environment.NewLine, warnings) }
                .Where(message => !string.IsNullOrWhiteSpace(message)))
        };
    }

    internal static bool IsNumericLegacyId(string? id) =>
        id is { Length: > 0 and <= 19 } && id.All(char.IsAsciiDigit);

    static LocalHistoryKey AccountKey(bool create) => new(FilePath + ".key", "accounts", create);

    static AccountData ReadAccountData()
    {
        if (JsonNode.Parse(File.ReadAllText(FilePath)) is not JsonObject node)
            throw new InvalidDataException("Файл аккаунтов пуст или повреждён");
        if (node.ContainsKey("Encrypted"))
        {
            if (node["Encrypted"] is not JsonValue sealedData || node["Version"]?.GetValue<int>() != 1)
                throw new CryptographicException("Неподдерживаемая версия файла аккаунтов");
            try { return AccountKey(create: false).Decrypt<AccountData>("records", Convert.FromBase64String(sealedData.GetValue<string>())); }
            catch (FileNotFoundException ex) { throw new CryptographicException("Ключ файла аккаунтов недоступен", ex); }
            catch (FormatException ex) { throw new CryptographicException("Повреждён зашифрованный файл аккаунтов", ex); }
        }

        // Older versions keyed accounts by URL and stored numeric user IDs.
        if (node["Accounts"] is JsonArray accounts)
            foreach (var account in accounts.OfType<JsonObject>()) NormalizeLegacyId(account);
        if (node["ActiveAccount"] is JsonObject active)
        {
            NormalizeLegacyId(active);
            if (active["Scope"] == null && active["Server"] is JsonValue server)
                active["Scope"] = "url:" + NormalizeServer(server.GetValue<string>());
        }
        return node.Deserialize<AccountData>(Json) ?? throw new InvalidDataException("Файл аккаунтов пуст");
    }

    static void NormalizeLegacyId(JsonObject record)
    {
        if (record["UserId"] is JsonValue id && id.TryGetValue<long>(out var numeric))
            record["UserId"] = numeric.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    static void SaveLocked(AccountData data) => Database.WriteJson(FilePath, Normalize(data), Json);

    static string QuarantineCorruptFile()
    {
        var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff");
        var corruptPath = FilePath + ".corrupt-" + timestamp;
        while (File.Exists(corruptPath))
            corruptPath = FilePath + ".corrupt-" + timestamp + "-" + Guid.NewGuid().ToString("N");
        var damaged = File.ReadAllBytes(FilePath);
        try { LocalEncryptedFile.WriteBytes(corruptPath, damaged); }
        finally { CryptographicOperations.ZeroMemory(damaged); }
        File.Delete(FilePath);
        return corruptPath;
    }

    static string? DeleteLegacyFileIfPresent()
    {
        if (string.Equals(FilePath, LegacyFilePath, StringComparison.OrdinalIgnoreCase) || !File.Exists(LegacyFilePath))
            return null;
        try
        {
            LocalEncryptedFile.Delete(LegacyFilePath);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Не удалось удалить старый файл сессии: " + ex.Message;
        }
    }

}

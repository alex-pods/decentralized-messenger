using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MessengerDesktop.SelfHosting;

internal sealed record DeployTarget(string Host, int SshPort, string? Key, string? AuthMode, string Secret,
    string Name, string PublicHost, bool Sudo)
{
    internal string Address => new UriBuilder("https", PublicHost) { Path = "/api/" + Name }.Uri.AbsoluteUri;
}

internal static class DeployTool
{
    internal static async Task<JsonElement> Run(DeployTarget target)
    {
        if (!Regex.IsMatch(target.Host, @"\A(?:[A-Za-z0-9][A-Za-z0-9_.-]*@)?[A-Za-z0-9][A-Za-z0-9_.-]*\z"))
            throw new ArgumentException("Укажите SSH-алиас или адрес в формате user@host.");
        if (!Regex.IsMatch(target.Name, @"\A[a-z][a-z0-9-]{0,47}\z"))
            throw new ArgumentException("Имя инстанса должно начинаться с латинской буквы. Допустимы строчные буквы, цифры и дефис.");
        if (target.SshPort is < 1 or > 65535)
            throw new ArgumentException("Порт SSH должен быть от 1 до 65535.");
        if (target.PublicHost.Length > 253 || target.PublicHost.Contains('%') ||
            (!IPAddress.TryParse(target.PublicHost, out _) &&
             !Regex.IsMatch(target.PublicHost, @"\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z](?:[a-z0-9-]{0,61}[a-z0-9])?\z")))
            throw new ArgumentException("Укажите публичный IP или домен сервера.");
        if (target.AuthMode != null && (!target.Host.Contains('@') || target.Secret.Length == 0))
            throw new ArgumentException("Укажите user@host и пароль или парольную фразу.");
        var start = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "python" : "python3",
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["PYTHONUTF8"] = "1";
        void Add(params string[] values)
        {
            foreach (var value in values) start.ArgumentList.Add(value);
        }
        Add(Path.Combine(AppContext.BaseDirectory, "SelfHosting", "deploy.py"), "--desktop-json", "--host", target.Host,
            "--ssh-port", target.SshPort.ToString(CultureInfo.InvariantCulture));
        if (target.Key != null) Add("--key", target.Key);
        if (target.AuthMode != null) Add("--secret-stdin", target.AuthMode);
        if (target.Sudo) Add("--sudo");
        Add("deploy", "--branch", "dev", "--name", target.Name, "--public-host", target.PublicHost,
            "--install-runtime", "--secret-chats", "--accept-build");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить deploy.py.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (target.AuthMode != null)
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { secret = target.Secret }));
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        var details = await error;
        if (target.Secret.Length != 0) details = details.Replace(target.Secret, "[скрыто]", StringComparison.Ordinal);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(string.Join("\n", details.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(5)));
        const string prefix = "MESSENGER_DEPLOY_RESULT ";
        var result = (await output).Split('\n').LastOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal));
        if (result == null) throw new InvalidOperationException("Утилита не вернула результат.");
        return JsonSerializer.Deserialize<JsonElement>(result[prefix.Length..]);
    }

    internal static async Task VerifyApi(string address, string fingerprint, CancellationToken cancellationToken)
    {
        using var api = new MessengerClient(address, expectedFingerprint: fingerprint);
        var health = await api.Send<JsonElement>(HttpMethod.Get, "health", null, cancellationToken);
        if (!health.TryGetProperty("status", out var status) || status.GetString() != "ok")
            throw new InvalidOperationException("Бэкенд не прошёл проверку по адресу API.");
    }
}

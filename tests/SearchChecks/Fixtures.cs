using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Messenger.Api.Search;

internal sealed class EmbeddingsFixture : IDisposable
{
    readonly HttpListener _listener = new();
    readonly CancellationTokenSource _stop = new();
    public string Url { get; }
    public bool Fail { get; set; }
    public bool BadVector { get; set; }
    public string Model { get; set; } = "multilingual-e5-small-614241f6-qint8-v1";
    public TaskCompletionSource? PassageGate { get; set; }
    public TaskCompletionSource? PassageEntered { get; set; }
    public int QueryDelay { get; set; }
    public EmbeddingsFixture()
    {
        Url = "http://127.0.0.1:" + Port();
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
                try { _ = Handle(await _listener.GetContextAsync()); }
                catch (Exception) when (_stop.IsCancellationRequested) { break; }
        });
    }
    public static int Port()
    {
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start(); var port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop(); return port;
    }
    public static float[] Vector(string text)
    {
        var value = text.ToLowerInvariant();
        var category = value.Contains("дедлайн") || value.Contains("курсов") || value.Contains("сдать") ? 1
            : value.Contains("встреч") || value.Contains("понедельник") ? 2 : value.Contains("модель") ? 3 : 0;
        var result = new float[384]; result[category] = 1; return result;
    }
    async Task Handle(HttpListenerContext context)
    {
        try
        {
            using var body = await JsonDocument.ParseAsync(context.Request.InputStream, cancellationToken: _stop.Token);
            var root = body.RootElement;
            if (root.GetProperty("kind").GetString() == "passage" && PassageGate is { } gate)
            {
                PassageEntered?.TrySetResult();
                await gate.Task.WaitAsync(_stop.Token);
            }
            else if (QueryDelay > 0) await Task.Delay(QueryDelay, _stop.Token);
            if (Fail) { context.Response.StatusCode = 503; context.Response.Close(); return; }
            var items = root.GetProperty("texts").EnumerateArray().Select((t, i) => new EmbeddingPart(i, 0,
                BadVector ? new float[2] : Vector(t.GetString()!))).ToArray();
            context.Response.ContentType = "application/json";
            await JsonSerializer.SerializeAsync(context.Response.OutputStream, new EmbeddingResponse(Model, items),
                new JsonSerializerOptions(JsonSerializerDefaults.Web), _stop.Token);
            context.Response.Close();
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or OperationCanceledException or ObjectDisposedException) { }
    }
    public void Dispose() { _stop.Cancel(); _listener.Close(); _stop.Dispose(); }
}

internal sealed class BackendHost(string dll, string folder, string embeddings) : IDisposable
{
    Process? _process;
    readonly System.Collections.Concurrent.ConcurrentQueue<string> _diagnostics = new();
    public string Diagnostics => string.Join(" | ", _diagnostics.TakeLast(15));
    readonly int _port = EmbeddingsFixture.Port();
    public string Base => "http://127.0.0.1:" + _port + "/messenger";
    public string Database => Path.Combine(folder, "server.db");
    public string Key { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    public string Model { get; set; } = "multilingual-e5-small-614241f6-qint8-v1";
    public async Task Start(bool enabled = true)
    {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = folder, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(Path.GetFullPath(dll));
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["ASPNETCORE_URLS"] = "http://127.0.0.1:" + _port, ["Db"] = Database,
            ["MESSENGER_KEY"] = Key, ["MESSENGER_FILES"] = Path.Combine(folder, "files"),
            ["MESSENGER_DEV_SEED"] = "false", ["MESSENGER_ANTISPAM"] = "false", ["MESSENGER_PATH_BASE"] = "/messenger",
            ["MESSENGER_EMBEDDINGS_URL"] = embeddings, ["MESSENGER_SEARCH"] = enabled.ToString(),
            ["MESSENGER_EMBEDDINGS_MODEL"] = Model, ["Logging__LogLevel__Default"] = "Warning"
        }) start.Environment[key] = value;
        _process = Process.Start(start)!;
        _process.OutputDataReceived += (_, e) => { if (e.Data != null) _diagnostics.Enqueue(e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data != null) _diagnostics.Enqueue(e.Data); };
        // Drain output, but never dump raw requests/session tokens on failure.
        _process.BeginOutputReadLine(); _process.BeginErrorReadLine();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        for (var i = 0; i < 100; i++)
        {
            if (_process.HasExited) throw new Exception("Temporary backend failed during startup: " + Diagnostics);
            try { if ((await http.GetAsync(Base + "/health")).IsSuccessStatusCode) return; } catch (HttpRequestException) { }
            await Task.Delay(100);
        }
        throw new Exception("Temporary backend did not start");
    }
    public void Stop()
    {
        if (_process == null) return;
        if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        _process.WaitForExit(); _process.Dispose(); _process = null;
    }
    public void Dispose() => Stop();
}

internal sealed class DelayedContextTransport : DelegatingHandler
{
    public TaskCompletionSource? Gate { get; set; }
    public TaskCompletionSource? Entered { get; set; }
    public DelayedContextTransport() : base(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri!.AbsolutePath.EndsWith("/messages/context") && Gate is { } gate)
        {
            Entered?.TrySetResult();
            await gate.Task.WaitAsync(ct);
        }
        return await base.SendAsync(request, ct);
    }
}

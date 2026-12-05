using System.Diagnostics;
using System.Security.Cryptography;
using MessengerDesktop;
using MessengerDesktop.Attachments.Composer;

// Optional: pass the built Messenger.Api.dll. All data belongs to this test process.
internal static class BackendRoundTrip
{
    internal static async Task Run(string backendDll, string folder)
    {
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            ArgumentList = { Path.GetFullPath(backendDll), "--urls", "http://127.0.0.1:0" }
        };
        info.Environment["MESSENGER_KEY"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        info.Environment["Db"] = Path.Combine(folder, "api.db");
        info.Environment["MESSENGER_FILES"] = Path.Combine(folder, "files");
        info.Environment["MESSENGER_SERVER_IDENTITY_KEY_FILE"] = Path.Combine(folder, "identity.key");
        info.Environment["MESSENGER_ANTISPAM"] = "false";
        using var server = Process.Start(info)!;
        try
        {
            var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.OutputDataReceived += (_, e) =>
            {
                const string prefix = "Now listening on: ";
                if (e.Data?.Trim().StartsWith(prefix) == true) ready.TrySetResult(e.Data.Trim()[prefix.Length..]);
                if (e.Data == null) ready.TrySetException(new Exception("Backend exited before listening"));
            };
            server.BeginOutputReadLine();
            string url = await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var wire = new DropReplies();
            using var client = new MessengerClient(url, handler: wire);
            await client.Register("composer", "test-password");
            await client.Login("composer", "test-password");
            string chat = await client.CreateGroup("Attachments", []);
            string parent = await client.SendMessage(chat, "Parent");
            var draft = new AttachmentDraft(client, chat, "Пакет", parent);
            // Exercise the actual multipart limit, including ten maximum-sized parts.
            for (int i = 0; i < AttachmentDraft.MaxFiles; i++)
            {
                byte[] bytes = RandomNumberGenerator.GetBytes(AttachmentDraft.MaxBytes);
                draft.Add([new($"Файл {i}.bin", "application/octet-stream", bytes)]);
            }
            wire.DropCreate = wire.DropUpload = true;
            for (int i = 0; i < 2; i++)
            {
                try { await draft.Send(default); }
                catch (HttpRequestException ex) when (ex.Message == "Test lost response") { continue; }
                throw new Exception("Expected lost response after server commit");
            }
            var id = await draft.Send(default);
            var history = await client.GetMessages(chat);
            if (history.Count != 2) throw new Exception("Duplicate message");
            var sent = history.Single(m => m.Id == id);
            if (sent.Text != "Пакет" || sent.ReplyToId != parent || sent.Attachments?.Count != 10)
                throw new Exception("Wrong caption, reply or batch count");
            foreach (var attachment in sent.Attachments)
            {
                var original = draft.Files.Single(f => f.Name == attachment.FileName);
                var download = await client.GetAttachment(attachment.Id);
                if (!download.AsSpan().SequenceEqual(original.Bytes)) throw new Exception("Attachment changed");
            }
            Console.WriteLine("OK SQLite backend: lost create and upload responses, 10 × 10 MiB round trip, one reply and one batch");
        }
        finally
        {
            if (!server.HasExited) server.Kill(entireProcessTree: true);
            await server.WaitForExitAsync();
        }
    }

    private sealed class DropReplies() : DelegatingHandler(new HttpClientHandler { UseProxy = false })
    {
        internal bool DropCreate, DropUpload;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var response = await base.SendAsync(req, ct);
            if (req.Method != HttpMethod.Post || !response.IsSuccessStatusCode) return response;
            string path = req.RequestUri!.AbsolutePath;
            if (DropCreate && path.EndsWith("/messages")) DropCreate = false;
            else if (DropUpload && path.EndsWith("/attachments")) DropUpload = false;
            else return response;
            response.Dispose();
            throw new HttpRequestException("Test lost response");
        }
    }
}

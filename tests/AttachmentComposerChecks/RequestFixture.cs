using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using MessengerDesktop;

internal sealed class RequestFixture : HttpMessageHandler
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    internal List<JsonElement> Creates { get; } = [];
    internal List<(string Path, List<(string Name, string Mime, byte[] Bytes)> Parts)> Uploads { get; } = [];
    internal bool LoseCreate, LoseUpload, WrongBatch, Blocked;
    internal TaskCompletionSource? HoldUpload;
    internal const string Chat = "000000000000000000000000000000000000000000000001";
    internal const string Message = Chat + ".10000000000000000000000000000000";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var path = req.RequestUri!.PathAndQuery;
        object response;
        if (path == "/identity/proof")
        {
            var nonce = (await req.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("nonce").GetBytesFromBase64();
            var payload = "messenger-server-identity-v1\0"u8.ToArray().Concat(nonce).ToArray();
            response = new { public_key = _key.ExportSubjectPublicKeyInfo(), signature = _key.SignData(payload, HashAlgorithmName.SHA256) };
        }
        else if (path == "/antispam/status") response = new { enabled = true, required = Blocked };
        else if (path == $"/chats/{Chat}/messages")
        {
            Creates.Add(await req.Content!.ReadFromJsonAsync<JsonElement>(ct));
            if (LoseCreate) { LoseCreate = false; throw new HttpRequestException("Create response lost"); }
            response = new { message_id = Message };
        }
        else if (path == $"/messages/{Message}/attachments?single_batch=true")
        {
            List<(string Name, string Mime, byte[] Bytes)> parts = [];
            foreach (var part in (MultipartFormDataContent)req.Content!)
            {
                var header = part.Headers.ContentDisposition!;
                if (header.Name?.Trim('"') != "file") throw new Exception("Wrong form field");
                parts.Add((header.FileNameStar ?? header.FileName!.Trim('"'), part.Headers.ContentType!.MediaType!,
                    await part.ReadAsByteArrayAsync(ct)));
            }
            Uploads.Add((path, parts));
            if (HoldUpload != null) await HoldUpload.Task.WaitAsync(ct);
            if (LoseUpload) { LoseUpload = false; throw new HttpRequestException("Upload response lost"); }
            response = parts.Select(p => new AttachmentDto { MessageId = Message, FileName = WrongBatch ? "wrong" : p.Name,
                FileType = p.Mime, FileSizeBytes = p.Bytes.Length }).ToArray();
        }
        else throw new Exception($"Unexpected request {path}");
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _key.Dispose();
        base.Dispose(disposing);
    }
}

using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Messenger.Api.Search;

public sealed record EmbeddingPart(int Document, int Part, float[] Vector);
public sealed record EmbeddingResponse(string Model, IReadOnlyList<EmbeddingPart> Items);

public sealed class EmbeddingClient(SearchOptions options) : IDisposable
{
    readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromSeconds(30) };

    public async Task<EmbeddingResponse> Encode(IReadOnlyList<string> texts, bool query, CancellationToken ct)
    {
        // Fixed Content-Length is required by the bounded private inference server.
        using var content = new StringContent(System.Text.Json.JsonSerializer.Serialize(
            new { texts, kind = query ? "query" : "passage", model = options.Model }), System.Text.Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(new Uri(options.Endpoint.AbsoluteUri.TrimEnd('/') + "/embed"), content, ct);
        response.EnsureSuccessStatusCode();
        // A bounded response also protects the API from an incorrectly configured inference service.
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > 2 * 1024 * 1024) throw new InvalidDataException("Embedding response too large");
            buffer.Write(chunk, 0, read);
        }
        var result = System.Text.Json.JsonSerializer.Deserialize<EmbeddingResponse>(buffer.ToArray(),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("Missing embeddings");
        if (result.Model != options.Model || result.Items.Count == 0 || result.Items.Count > texts.Count * 32 ||
            query && result.Items.Count != 1)
            throw new InvalidDataException("Wrong embedding model or batch");
        var seen = new HashSet<(int, int)>();
        foreach (var item in result.Items)
        {
            if (item.Document < 0 || item.Document >= texts.Count || item.Part < 0 || item.Part >= 32 ||
                !seen.Add((item.Document, item.Part)) || item.Vector.Length != options.Dimensions ||
                item.Vector.Any(v => !float.IsFinite(v))) throw new InvalidDataException("Invalid embedding");
            var norm = Math.Sqrt(item.Vector.Sum(v => (double)v * v));
            if (norm < .9 || norm > 1.1) throw new InvalidDataException("Embedding is not normalized");
            for (var i = 0; i < item.Vector.Length; i++) item.Vector[i] /= (float)norm;
        }
        if (Enumerable.Range(0, texts.Count).Any(i => !result.Items.Any(v => v.Document == i) ||
            !result.Items.Where(v => v.Document == i).Select(v => v.Part).Order().SequenceEqual(
                Enumerable.Range(0, result.Items.Count(v => v.Document == i)))))
            throw new InvalidDataException("Incomplete embedding batch");
        return result;
    }
    public void Dispose() => _http.Dispose();
}

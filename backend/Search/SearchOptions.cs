namespace Messenger.Api.Search;

public sealed record SearchOptions(bool Enabled, Uri Endpoint, string Model, int Dimensions, double MinScore)
{
    public static SearchOptions Read(IConfiguration config)
    {
        var enabled = !string.Equals(config["MESSENGER_SEARCH"], "false", StringComparison.OrdinalIgnoreCase);
        var url = config["MESSENGER_EMBEDDINGS_URL"] ?? "http://127.0.0.1:8091";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Invalid MESSENGER_EMBEDDINGS_URL");
        return new(enabled, uri, config["MESSENGER_EMBEDDINGS_MODEL"] ?? "multilingual-e5-small-614241f6-qint8-v1", 384, .72);
    }
}

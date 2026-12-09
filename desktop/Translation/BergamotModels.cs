using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;

namespace MessengerDesktop.Translation;

internal sealed class BergamotModels(string cacheDirectory, HttpClient http)
{
    static readonly Uri Mozilla = new("https://storage.googleapis.com/moz-fx-translations-data--303e-prod-translations-data/");
    const string ConfigName = "config.yml";

    public async Task<string[]> GetConfigsAsync(string from, string to, IProgress<string> progress, CancellationToken token)
    {
        var direct = $"{from}-{to}";
        string[] viaEnglish = from == "en" || to == "en" ? [] : [$"{from}-en", $"en-{to}"];
        if (CachedConfig(direct) is { } directConfig) return [directConfig];
        if (viaEnglish is [var first, var second] &&
            CachedConfig(first) is { } firstConfig && CachedConfig(second) is { } secondConfig)
            return [firstConfig, secondConfig];

        progress.Report("Загрузка моделей перевода Mozilla…");
        var registry = await http.GetFromJsonAsync<Registry>(new Uri(Mozilla, "db/models.json"), token).ConfigureAwait(false)
            ?? throw new InvalidDataException("Пустой каталог моделей Mozilla.");
        string[] directions = ReleaseModel(registry, direct) != null ? [direct] : viaEnglish;
        if (directions.Length == 0 || directions.Any(direction =>
                CachedConfig(direction) == null && ReleaseModel(registry, direction) == null))
            throw new TranslationException("Для этой пары языков пока нет модели Mozilla. Выберите другой язык.");

        var configs = new List<string>(directions.Length);
        foreach (var direction in directions)
            configs.Add(CachedConfig(direction) ??
                await DownloadAsync(direction, ReleaseModel(registry, direction)!, token).ConfigureAwait(false));
        return configs.ToArray();
    }

    static ModelFiles? ReleaseModel(Registry registry, string direction)
    {
        if (!registry.Models.TryGetValue(direction, out var models)) return null;
        return models.FirstOrDefault(model => model.ReleaseStatus == "Release Desktop")?.Files ??
               models.FirstOrDefault(model => model.ReleaseStatus == "Release")?.Files;
    }

    string? CachedConfig(string direction)
    {
        var parent = Path.Combine(cacheDirectory, direction);
        if (!Directory.Exists(parent)) return null;
        foreach (var directory in Directory.EnumerateDirectories(parent, "model-*"))
        {
            var config = Path.Combine(directory, ConfigName);
            if (File.Exists(config) && File.Exists(Path.Combine(directory, "model.bin")) &&
                File.Exists(Path.Combine(directory, "lex.bin")) && File.Exists(Path.Combine(directory, "source.spm")) &&
                (!File.Exists(Path.Combine(directory, "split-vocab")) || File.Exists(Path.Combine(directory, "target.spm"))))
                return config;
        }
        return null;
    }

    async Task<string> DownloadAsync(string direction, ModelFiles files, CancellationToken token)
    {
        var parent = Path.Combine(cacheDirectory, direction);
        var id = Guid.NewGuid().ToString("N");
        var staging = Path.Combine(parent, ".download-" + id);
        var installed = Path.Combine(parent, "model-" + id);
        Directory.CreateDirectory(staging);
        try
        {
            await DownloadFileAsync(direction, staging, "model.bin", files.Model, token).ConfigureAwait(false);
            await DownloadFileAsync(direction, staging, "lex.bin", files.LexicalShortlist, token).ConfigureAwait(false);
            await DownloadFileAsync(direction, staging, "source.spm", files.Vocab ?? files.SrcVocab, token).ConfigureAwait(false);
            if (files.Vocab == null)
            {
                await DownloadFileAsync(direction, staging, "target.spm", files.TrgVocab, token).ConfigureAwait(false);
                File.WriteAllText(Path.Combine(staging, "split-vocab"), "");
            }

            var precision = files.Model!.Path.Contains(".alphas.", StringComparison.Ordinal) ? "int8shiftAlphaAll" : "int8shiftAll";
            var vocab = files.Vocab == null ? "[source.spm, target.spm]" : "[source.spm, source.spm]";
            var config = $"""
                relative-paths: true
                models: [model.bin]
                vocabs: {vocab}
                shortlist: [lex.bin, false]
                beam-size: 1
                normalize: 1.0
                word-penalty: 0
                max-length-break: 128
                mini-batch-words: 1024
                workspace: 128
                max-length-factor: 2.0
                skip-cost: true
                cpu-threads: 0
                quiet: true
                quiet-translation: true
                gemm-precision: {precision}
                """;
            await File.WriteAllTextAsync(Path.Combine(staging, ConfigName), config, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, installed);
            return Path.Combine(installed, ConfigName);
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    async Task DownloadFileAsync(string direction, string directory, string name, ModelAsset? asset, CancellationToken token)
    {
        if (asset == null || !Uri.TryCreate(Mozilla, asset.Path, out var uri) || uri.Host != Mozilla.Host ||
            uri.Scheme != Mozilla.Scheme || !uri.AbsolutePath.StartsWith(Mozilla.AbsolutePath + $"models/{direction}/", StringComparison.Ordinal) ||
            !uri.AbsolutePath.EndsWith(".gz", StringComparison.Ordinal))
            throw new InvalidDataException("В каталоге Mozilla отсутствует файл модели.");

        var path = Path.Combine(directory, name);
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var compressed = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var unpacked = new GZipStream(compressed, CompressionMode.Decompress);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true);
        await unpacked.CopyToAsync(file, token).ConfigureAwait(false);
        if (file.Length == 0 || asset.UncompressedSize is { } size && file.Length != size)
            throw new InvalidDataException("Файл модели скачался не полностью.");
        if (asset.UncompressedHash is { } hash)
        {
            file.Position = 0;
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
            if (!actual.Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Контрольная сумма файла модели не совпала.");
        }
    }

    sealed record Registry(Dictionary<string, Model[]> Models);
    sealed record Model(string? ReleaseStatus, ModelFiles Files);
    sealed record ModelFiles(ModelAsset? Model, ModelAsset? LexicalShortlist, ModelAsset? Vocab, ModelAsset? SrcVocab, ModelAsset? TrgVocab);
    sealed record ModelAsset(string Path, long? UncompressedSize, string? UncompressedHash);
}

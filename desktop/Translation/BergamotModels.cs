using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace MessengerDesktop.Translation;

internal sealed class BergamotModels(string cacheDirectory, HttpClient http)
{
    static readonly Uri Mozilla = new("https://storage.googleapis.com/moz-fx-translations-data--303e-prod-translations-data/");
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    const string ConfigName = "config.yml";
    const string ManifestName = "manifest.json";

    // MessageTranslator serializes access, including cache inspection and installation.
    readonly Dictionary<string, Validation> _validated = new();

    internal sealed record Route(string From, string To, Step[] Steps)
    {
        public bool RequiresDownload => Steps.Any(step => step.Download != null);
        public long? DownloadSize => TotalSize(Steps.Where(step => step.Download != null).Select(step => step.Download!.Size));
    }

    internal sealed record Step(string Direction, Download? Download = null);

    internal sealed record Download(string Id, Asset[] Files, bool Repair)
    {
        public long? Size => TotalSize(Files.Select(file => file.CompressedSize));
    }

    internal sealed record Asset(string Name, Uri Url, long? UncompressedSize, string? UncompressedHash,
        long? CompressedSize = null);

    internal readonly record struct TransferProgress(long DownloadedBytes, long? TotalBytes);

    internal async Task<Route> PrepareAsync(string from, string to, CancellationToken token)
    {
        if (from == to) return new(from, to, []);
        var direct = $"{from}-{to}";
        string[] pivot = from == "en" || to == "en" ? [] : [$"{from}-en", $"en-{to}"];
        var cached = new Dictionary<string, (string? Config, bool Damaged)>();
        cached[direct] = await FindCachedAsync(direct, token).ConfigureAwait(false);
        if (cached[direct].Config != null) return new(from, to, [new(direct)]);

        foreach (var direction in pivot)
            cached[direction] = await FindCachedAsync(direction, token).ConfigureAwait(false);
        if (pivot.Length != 0 && pivot.All(direction => cached[direction].Config != null))
            return new(from, to, pivot.Select(direction => new Step(direction)).ToArray());

        Registry registry;
        try
        {
            registry = await http.GetFromJsonAsync<Registry>(new Uri(Mozilla, "db/models.json"), Json, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("Empty Mozilla model registry.");
            if (registry.Models == null) throw new InvalidDataException("Missing models in Mozilla model registry.");
        }
        catch (HttpRequestException ex) when (cached.Values.Any(item => item.Damaged) && ex.StatusCode == null)
        {
            throw new TranslationException("Локальная модель повреждена. Подключитесь к интернету, чтобы скачать её заново.", ex);
        }

        string[] directions = ReleaseModel(registry, direct) != null ? [direct] : pivot;
        if (directions.Length == 0 || directions.Any(direction =>
                cached[direction].Config == null && ReleaseModel(registry, direction) == null))
        {
            var damaged = cached.Values.Any(item => item.Damaged);
            throw new TranslationException(damaged
                ? "Локальная модель повреждена, а в каталоге Mozilla нет подходящей замены."
                : "Для этой пары языков пока нет модели Mozilla. Выберите другой язык.");
        }

        var steps = new List<Step>(directions.Length);
        foreach (var direction in directions)
        {
            if (cached[direction].Config != null)
            {
                steps.Add(new(direction));
                continue;
            }

            var files = ReleaseModel(registry, direction)!;
            var assets = new List<Asset>
            {
                CreateAsset(direction, "model.bin", files.Model),
                CreateAsset(direction, "lex.bin", files.LexicalShortlist),
                CreateAsset(direction, "source.spm", files.SrcVocab ?? files.Vocab)
            };
            if (files.SrcVocab != null || files.TrgVocab != null)
                assets.Add(CreateAsset(direction, "target.spm", files.TrgVocab ?? files.Vocab));

            var withSizes = await Task.WhenAll(assets.Select(asset => ReadSizeAsync(asset, token))).ConfigureAwait(false);
            steps.Add(new(direction, new(files.Model!.Path, withSizes, cached[direction].Damaged)));
        }
        return new(from, to, steps.ToArray());
    }

    internal async Task<string[]> GetConfigsAsync(Route route, bool downloadApproved,
        IProgress<TransferProgress> progress, CancellationToken token)
    {
        if (route.RequiresDownload && !downloadApproved)
            throw new TranslationException("Подтвердите скачивание моделей в окне перевода.");

        var configs = new string[route.Steps.Length];
        var downloads = new List<(int Index, Step Step)>();
        for (var index = 0; index < route.Steps.Length; index++)
        {
            var step = route.Steps[index];
            var cached = await FindCachedAsync(step.Direction, token).ConfigureAwait(false);
            if (cached.Config is { } config)
                configs[index] = config;
            else if (step.Download == null)
                throw new TranslationException(cached.Damaged
                    ? "Локальная модель повреждена. Нажмите «Перевести», чтобы подготовить повторную загрузку."
                    : "Локальная модель отсутствует. Нажмите «Перевести», чтобы подготовить загрузку.");
            else
                downloads.Add((index, step));
        }

        if (downloads.Count > 0)
        {
            var transfer = new Transfer(downloads.SelectMany(item => item.Step.Download!.Files), progress);
            foreach (var (index, step) in downloads)
                configs[index] = await InstallAsync(step.Direction, step.Download!, transfer, token).ConfigureAwait(false);
        }
        return configs;
    }

    static ModelFiles? ReleaseModel(Registry registry, string direction)
    {
        if (!registry.Models.TryGetValue(direction, out var models)) return null;
        return models.FirstOrDefault(model => model.ReleaseStatus == "Release Desktop")?.Files ??
               models.FirstOrDefault(model => model.ReleaseStatus == "Release")?.Files;
    }

    static Asset CreateAsset(string direction, string name, RegistryAsset? asset)
    {
        if (asset == null || !Uri.TryCreate(Mozilla, asset.Path, out var uri) || uri.Scheme != Mozilla.Scheme ||
            uri.Authority != Mozilla.Authority || uri.UserInfo.Length != 0 ||
            !uri.AbsolutePath.StartsWith(Mozilla.AbsolutePath + $"models/{direction}/", StringComparison.Ordinal) ||
            !uri.AbsolutePath.EndsWith(".gz", StringComparison.Ordinal))
            throw new InvalidDataException("Missing or invalid asset in Mozilla model registry.");
        return new(name, uri, asset.UncompressedSize, asset.UncompressedHash);
    }

    async Task<Asset> ReadSizeAsync(Asset asset, CancellationToken token)
    {
        // A metadata-only request. The registry currently lists uncompressed sizes only.
        using var request = new HttpRequestMessage(HttpMethod.Head, asset.Url);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return asset with { CompressedSize = response.Content.Headers.ContentLength };
            Trace.TraceInformation("Bergamot asset size unavailable (HTTP {0}).", (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Trace.TraceInformation("Bergamot asset size request timed out.");
        }
        catch (HttpRequestException ex)
        {
            MessageTranslator.LogFailure("asset size lookup", ex);
        }
        return asset;
    }

    async Task<(string? Config, bool Damaged)> FindCachedAsync(string direction, CancellationToken token)
    {
        var parent = Path.Combine(cacheDirectory, direction);
        if (!Directory.Exists(parent)) return (null, false);
        var damaged = false;
        foreach (var directory in new DirectoryInfo(parent).EnumerateDirectories("model-*").OrderByDescending(item => item.LastWriteTimeUtc))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (await ValidateAsync(direction, directory.FullName, token).ConfigureAwait(false))
                    return (Path.Combine(directory.FullName, ConfigName), damaged);
                damaged = true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException or InvalidDataException)
            {
                MessageTranslator.LogFailure("model cache validation", ex);
                _validated.Remove(directory.FullName);
                damaged = true;
            }
        }
        return (null, damaged);
    }

    async Task<bool> ValidateAsync(string direction, string directory, CancellationToken token)
    {
        var path = Path.Combine(directory, ManifestName);
        if (!File.Exists(path))
        {
            // Previous releases installed atomically and checked the registry hash when provided.
            // Retain their offline usability and record a local integrity baseline on first use.
            if (Path.GetFileName(directory).StartsWith("model-v1-", StringComparison.Ordinal) || _validated.ContainsKey(directory))
                return false;
            await RecordLegacyModelAsync(direction, directory, token).ConfigureAwait(false);
        }

        var manifestStamp = Stamp(path);
        if (_validated.TryGetValue(directory, out var previous) && previous.ManifestStamp == manifestStamp)
        {
            var unchanged = previous.Files.All(file => file.Value == Stamp(Path.Combine(directory, file.Key)));
            if (unchanged) return previous.Valid;
        }

        var manifest = JsonSerializer.Deserialize<InstalledModel>(await File.ReadAllTextAsync(path, token).ConfigureAwait(false), Json);
        if (manifest == null || manifest.Direction != direction || string.IsNullOrWhiteSpace(manifest.Id) || manifest.Files == null)
            throw new InvalidDataException("Invalid Bergamot model manifest.");
        var names = RequiredFiles(manifest.SplitVocab).Append(ConfigName).ToArray();
        if (manifest.Files.Length != names.Length || names.Any(name => manifest.Files.Count(file => file?.Name == name) != 1))
            throw new InvalidDataException("Invalid Bergamot model file list.");

        var stamps = new Dictionary<string, FileStamp>(names.Length);
        var valid = true;
        foreach (var entry in manifest.Files)
        {
            var filePath = Path.Combine(directory, entry.Name);
            var stamp = Stamp(filePath);
            stamps.Add(entry.Name, stamp);
            if (stamp.Size <= 0 || stamp.Size != entry.Size || entry.ExpectedSize is { } size && stamp.Size != size)
            {
                valid = false;
                continue;
            }

            // Only hash once per process or after a file's stats change.
            if (previous is { Valid: true } && previous.ManifestStamp == manifestStamp &&
                previous.Files.TryGetValue(entry.Name, out var knownStamp) && knownStamp == stamp) continue;
            var hash = await HashAsync(filePath, token).ConfigureAwait(false);
            if (!hash.Equals(entry.Hash, StringComparison.OrdinalIgnoreCase) ||
                (entry.ExpectedHash != null && !hash.Equals(entry.ExpectedHash, StringComparison.OrdinalIgnoreCase)) ||
                stamp != Stamp(filePath))
                valid = false;
        }
        if (manifestStamp != Stamp(path)) return false;
        _validated[directory] = new(manifestStamp, stamps, valid);
        if (!valid) Trace.TraceWarning("Bergamot model cache failed integrity validation.");
        return valid;
    }

    async Task RecordLegacyModelAsync(string direction, string directory, CancellationToken token)
    {
        var configPath = Path.Combine(directory, ConfigName);
        var split = File.Exists(Path.Combine(directory, "split-vocab"));
        var config = await File.ReadAllTextAsync(configPath, token).ConfigureAwait(false);
        if (!string.Equals(config.ReplaceLineEndings("\n"), Configuration(split, alpha: true).ReplaceLineEndings("\n"), StringComparison.Ordinal) &&
            !string.Equals(config.ReplaceLineEndings("\n"), Configuration(split, alpha: false).ReplaceLineEndings("\n"), StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected legacy model configuration.");

        var entries = new List<InstalledFile>();
        var stamps = new Dictionary<string, FileStamp>();
        foreach (var name in RequiredFiles(split).Append(ConfigName))
        {
            var filePath = Path.Combine(directory, name);
            var stamp = Stamp(filePath);
            if (stamp.Size <= 0) throw new InvalidDataException("Missing or empty legacy model file.");
            var hash = await HashAsync(filePath, token).ConfigureAwait(false);
            if (stamp != Stamp(filePath)) throw new InvalidDataException("Legacy model file changed during validation.");
            entries.Add(new(name, stamp.Size, hash));
            stamps.Add(name, stamp);
        }

        var temporary = Path.Combine(directory, ".manifest-" + Guid.NewGuid().ToString("N"));
        try
        {
            await WriteManifestAsync(temporary, new(direction, "legacy:" + Path.GetFileName(directory), split, entries.ToArray()), token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(directory, ManifestName);
            File.Move(temporary, path, overwrite: true);
            _validated[directory] = new(Stamp(path), stamps, true);
        }
        finally { CleanUp(() => File.Delete(temporary)); }
    }

    async Task<string> InstallAsync(string direction, Download download, Transfer progress, CancellationToken token)
    {
        var parent = Path.Combine(cacheDirectory, direction);
        var id = Guid.NewGuid().ToString("N");
        var staging = Path.Combine(parent, ".download-" + id);
        var installed = Path.Combine(parent, "model-v1-" + id);
        Directory.CreateDirectory(staging);
        try
        {
            var entries = new List<InstalledFile>(download.Files.Length + 1);
            foreach (var asset in download.Files)
                entries.Add(await DownloadFileAsync(staging, asset, progress, token).ConfigureAwait(false));

            var split = download.Files.Any(file => file.Name == "target.spm");
            var configPath = Path.Combine(staging, ConfigName);
            await File.WriteAllTextAsync(configPath, Configuration(split, download.Id.Contains(".alphas.", StringComparison.Ordinal)), token)
                .ConfigureAwait(false);
            entries.Add(new(ConfigName, Stamp(configPath).Size, await HashAsync(configPath, token).ConfigureAwait(false)));
            await WriteManifestAsync(Path.Combine(staging, ManifestName), new(direction, download.Id, split, entries.ToArray()), token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, installed);
            _validated[installed] = new(Stamp(Path.Combine(installed, ManifestName)),
                entries.ToDictionary(entry => entry.Name, entry => Stamp(Path.Combine(installed, entry.Name))), true);
            return Path.Combine(installed, ConfigName);
        }
        finally
        {
            CleanUp(() => { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); });
        }
    }

    async Task<InstalledFile> DownloadFileAsync(string staging, Asset asset, Transfer progress, CancellationToken token)
    {
        var archive = Path.Combine(staging, "download.gz");
        var path = Path.Combine(staging, asset.Name);
        using var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var expectedBytes = response.Content.Headers.ContentLength ?? asset.CompressedSize;
        progress.BeginFile(asset, expectedBytes);
        await using var compressed = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        long received = 0;
        await using (var temporary = File.Create(archive))
        {
            var buffer = new byte[81920];
            int count;
            while ((count = await compressed.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                await temporary.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                received += count;
                progress.AddBytes(count);
            }
        }
        if (received < 18 || expectedBytes is { } expected && received != expected)
            throw new InvalidDataException("Incomplete compressed Bergamot model asset.");
        progress.EndFile(asset, received);

        var gzipSize = new byte[sizeof(uint)];
        await using (var input = File.OpenRead(archive))
        {
            // Mozilla serves single-member gzip files. Check the trailer as well as GZipStream's CRC.
            input.Seek(-gzipSize.Length, SeekOrigin.End);
            await input.ReadExactlyAsync(gzipSize, token).ConfigureAwait(false);
            input.Position = 0;
            await using var unpacked = new GZipStream(input, CompressionMode.Decompress);
            await using var file = File.Create(path);
            await unpacked.CopyToAsync(file, token).ConfigureAwait(false);
        }
        File.Delete(archive);

        var size = Stamp(path).Size;
        if (size <= 0 || (uint)size != BinaryPrimitives.ReadUInt32LittleEndian(gzipSize) ||
            asset.UncompressedSize is { } expectedSize && size != expectedSize)
            throw new InvalidDataException("Incorrect uncompressed Bergamot model asset size.");
        var hash = await HashAsync(path, token).ConfigureAwait(false);
        if (asset.UncompressedHash != null && !hash.Equals(asset.UncompressedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Bergamot model asset does not match the Mozilla checksum.");
        return new(asset.Name, size, hash, received, asset.UncompressedSize, asset.UncompressedHash);
    }

    static string Configuration(bool split, bool alpha) => $"""
        relative-paths: true
        models: [model.bin]
        vocabs: {(split ? "[source.spm, target.spm]" : "[source.spm, source.spm]")}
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
        gemm-precision: {(alpha ? "int8shiftAlphaAll" : "int8shiftAll")}
        """;

    static string[] RequiredFiles(bool split) => split
        ? ["model.bin", "lex.bin", "source.spm", "target.spm"]
        : ["model.bin", "lex.bin", "source.spm"];

    static Task WriteManifestAsync(string path, InstalledModel manifest, CancellationToken token) =>
        File.WriteAllTextAsync(path, JsonSerializer.Serialize(manifest, Json), token);

    static FileStamp Stamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc) : new(-1, default, default);
    }

    static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
    }

    static void CleanUp(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageTranslator.LogFailure("temporary model cleanup", ex);
        }
    }

    internal static long? TotalSize(IEnumerable<long?> sizes)
    {
        long total = 0;
        foreach (var size in sizes)
        {
            if (size == null) return null;
            total += size.Value;
        }
        return total;
    }

    sealed class Transfer(IEnumerable<Asset> assets, IProgress<TransferProgress> progress)
    {
        readonly Dictionary<Asset, long?> _sizes = assets.ToDictionary(asset => asset, asset => asset.CompressedSize);
        readonly Stopwatch _lastReport = Stopwatch.StartNew();
        long _downloaded;
        long? _total;

        public void BeginFile(Asset asset, long? size) => SetSize(asset, size);
        public void EndFile(Asset asset, long size) => SetSize(asset, size);

        public void AddBytes(int count)
        {
            _downloaded += count;
            if (_lastReport.ElapsedMilliseconds >= 100) Report();
        }

        void SetSize(Asset asset, long? size)
        {
            _sizes[asset] = size;
            _total = TotalSize(_sizes.Values);
            Report();
        }

        void Report()
        {
            progress.Report(new(_downloaded, _total));
            _lastReport.Restart();
        }
    }

    sealed record Registry(Dictionary<string, Model[]> Models);
    sealed record Model(string? ReleaseStatus, ModelFiles Files);
    sealed record ModelFiles(RegistryAsset? Model, RegistryAsset? LexicalShortlist, RegistryAsset? Vocab,
        RegistryAsset? SrcVocab, RegistryAsset? TrgVocab);
    sealed record RegistryAsset(string Path, long? UncompressedSize, string? UncompressedHash);
    sealed record InstalledModel(string Direction, string Id, bool SplitVocab, InstalledFile[] Files);
    sealed record InstalledFile(string Name, long Size, string Hash, long? CompressedSize = null,
        long? ExpectedSize = null, string? ExpectedHash = null);
    readonly record struct FileStamp(long Size, DateTime Modified, DateTime Created);
    sealed record Validation(FileStamp ManifestStamp, Dictionary<string, FileStamp> Files, bool Valid);
}

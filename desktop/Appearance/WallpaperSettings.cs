using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace MessengerDesktop.Appearance;

// Wallpapers belong to this installation. Shared theme documents contain colors only.
public sealed record WallpaperSettings(string Kind = "none", string? ImageId = null, double Blur = 0)
{
    public static WallpaperSettings Current { get; private set; } = new();
    public static event Action? Changed;
    internal static string DirectoryPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "messenger-desktop", "wallpapers");
    static string SettingsPath => Path.Combine(DirectoryPath, "wallpaper.json");
    internal static AppDatabase Database => AppDatabase.ForFile(DirectoryPath);
    public static readonly (string Id, string Label)[] Presets =
        [("none", "Без фона"), ("topography", "Рельеф"), ("endless-clouds", "Волны"), ("jupiter", "Орбиты")];
    internal const int MaxBytes = 20 * 1024 * 1024;

    static bool ValidId(string? value) => value != null && Regex.IsMatch(value, "\\A[a-f0-9]{64}\\z");
    internal string? ImagePath => Kind == "custom" && ValidId(ImageId) ? Path.Combine(DirectoryPath, ImageId + ".png") : null;

    internal static WallpaperSettings Normalize(WallpaperSettings value)
    {
        if (!double.IsFinite(value.Blur) || value.Blur < 0 || value.Blur > 20) value = value with { Blur = 0 };
        if (value.Kind == "custom") return value.ImagePath is { } path && Database.Exists(path) ? value : new();
        return Presets.Any(p => p.Id == value.Kind) ? value with { ImageId = null } : new();
    }

    public static void Apply(WallpaperSettings value)
    {
        Current = Normalize(value);
        Changed?.Invoke();
    }

    public static void Restore()
    {
        Apply(Read());
        if (!Directory.Exists(DirectoryPath)) return;
        try
        {
            foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*.png"))
            {
                if (!ValidId(Path.GetFileNameWithoutExtension(path))) continue;
                try
                {
                    CryptographicOperations.ZeroMemory(ReadImage(path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or CryptographicException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static WallpaperSettings Read()
    {
        try { return ReadSaved(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException) { return new(); }
    }

    static WallpaperSettings ReadSaved()
    {
        try { return Normalize(Database.ReadJson<WallpaperSettings>(SettingsPath)); }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    internal static void Save(WallpaperSettings? value = null) =>
        Database.WriteJson(SettingsPath, Normalize(value ?? Current));

    internal static void SaveAppearance()
    {
        using var gate = LocalEncryptedFile.Lock(Database.DatabasePath);
        var selected = Normalize(Current);
        if (Current.Kind == "custom" && selected.ImagePath == null)
            throw new InvalidDataException("Выбранное изображение больше недоступно.");
        if (selected.ImagePath is { } path && File.Exists(path)) CryptographicOperations.ZeroMemory(ReadImage(path));
        Database.Write((ThemeSettings.FilePath, JsonSerializer.SerializeToUtf8Bytes(ThemeSettings.Current)),
            (SettingsPath, JsonSerializer.SerializeToUtf8Bytes(selected)));
    }

    internal static byte[] ReadImage(string path) => Database.ReadBytes(path, () => LocalEncryptedFile.ReadBytes(path, bytes =>
        bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
        string.Equals(Path.GetFileNameWithoutExtension(path), Convert.ToHexString(SHA256.HashData(bytes)),
            StringComparison.OrdinalIgnoreCase), MaxBytes, sealLegacy: false), MaxBytes);

    internal static async Task<WallpaperSettings> Import(Stream source, CancellationToken cancellation = default)
    {
        // Bound even streams without Length. Validate dimensions before allocating decoded pixels.
        using var bytes = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellation)) > 0)
        {
            if (bytes.Length + read > MaxBytes) throw new InvalidDataException("Выберите изображение размером до 20 МБ.");
            await bytes.WriteAsync(buffer.AsMemory(0, read), cancellation);
        }
        return await Task.Run(() => ImportBytes(bytes.ToArray()), cancellation);
    }

    static WallpaperSettings ImportBytes(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec == null || codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp))
            throw new InvalidDataException("Не удалось открыть изображение. Поддерживаются PNG, JPEG и WebP.");
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0 || info.Width > 16000 || info.Height > 16000 || (long)info.Width * info.Height > 32_000_000)
            throw new InvalidDataException("Изображение слишком большое. Максимум — 32 мегапикселя.");
        using var decoded = SKBitmap.Decode(codec);
        if (decoded == null) throw new InvalidDataException("Файл изображения повреждён.");
        // Apply the camera's EXIF orientation before re-encoding and removing metadata.
        var swap = codec.EncodedOrigin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        int width = swap ? info.Height : info.Width, height = swap ? info.Width : info.Height;
        var ratio = Math.Min(1d, 2048d / Math.Max(width, height));
        using var output = new SKBitmap(Math.Max(1, (int)(width * ratio)), Math.Max(1, (int)(height * ratio)), SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(output))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.Scale((float)output.Width / width, (float)output.Height / height);
            switch (codec.EncodedOrigin)
            {
                case SKEncodedOrigin.TopRight: canvas.Translate(width, 0); canvas.Scale(-1, 1); break;
                case SKEncodedOrigin.BottomRight: canvas.Translate(width, height); canvas.RotateDegrees(180); break;
                case SKEncodedOrigin.BottomLeft: canvas.Translate(0, height); canvas.Scale(1, -1); break;
                case SKEncodedOrigin.LeftTop: canvas.RotateDegrees(90); canvas.Scale(1, -1); break;
                case SKEncodedOrigin.RightTop: canvas.Translate(width, 0); canvas.RotateDegrees(90); break;
                case SKEncodedOrigin.RightBottom: canvas.Translate(width, height); canvas.RotateDegrees(90); canvas.Scale(-1, 1); break;
                case SKEncodedOrigin.LeftBottom: canvas.Translate(0, height); canvas.RotateDegrees(-90); break;
            }
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
            canvas.DrawBitmap(decoded, 0, 0, paint);
        }
        using var encoded = output.Encode(SKEncodedImageFormat.Png, 100);
        var normalized = encoded.ToArray();
        var id = Convert.ToHexString(SHA256.HashData(normalized)).ToLowerInvariant();
        var path = Path.Combine(DirectoryPath, id + ".png");
        try { Database.Write((path, normalized)); }
        finally { CryptographicOperations.ZeroMemory(normalized); }
        return new("custom", id);
    }

    internal static void Prune()
    {
        // Only files produced by this importer, never original user files or arbitrary paths.
        try
        {
            using var gate = LocalEncryptedFile.Lock(Database.DatabasePath);
            var saved = ReadSaved().ImageId;
            Database.PruneWallpapers(DirectoryPath, Current.ImageId, saved);
            if (!Directory.Exists(DirectoryPath)) return;
            foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*.png"))
            {
                var id = Path.GetFileNameWithoutExtension(path);
                if (ValidId(id) && id != Current.ImageId && id != saved) File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        { /* Retry on the next apply. */ }
    }
}

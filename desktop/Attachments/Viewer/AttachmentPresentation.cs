namespace MessengerDesktop.Attachments.Viewer;

public enum AttachmentKind { File, Audio, Video }

public static class AttachmentPresentation
{
    public static AttachmentKind Kind(AttachmentDto file)
    {
        var mime = file.FileType?.Split(';')[0].Trim().ToLowerInvariant();
        if (mime?.StartsWith("video/") == true) return AttachmentKind.Video;
        if (mime?.StartsWith("audio/") == true) return AttachmentKind.Audio;
        return Path.GetExtension(file.FileName ?? "").ToLowerInvariant() switch
        {
            ".mp4" or ".webm" or ".mov" or ".mkv" or ".avi" => AttachmentKind.Video,
            ".mp3" or ".wav" or ".ogg" or ".opus" or ".m4a" or ".flac" or ".aac" => AttachmentKind.Audio,
            _ => AttachmentKind.File
        };
    }

    public static string Name(AttachmentDto file) => SafeName(file.FileName);
    public static string SafeName(string? name)
    {
        name = (name ?? "").Replace('\\', '/').Split('/').Last();
        var invalid = Path.GetInvalidFileNameChars();
        name = new string(name.Where(c => !char.IsControl(c) && !invalid.Contains(c)).ToArray()).Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(name) ? "Вложение" : name;
    }

    public static string Size(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / (1024d * 1024):0.#} МБ" : bytes >= 1024 ? $"{bytes / 1024d:0.#} КБ" : $"{Math.Max(0, bytes)} Б";

    public static string Details(AttachmentDto file)
    {
        var type = Kind(file) switch
        {
            AttachmentKind.Video => "Видео",
            AttachmentKind.Audio => "Аудио",
            _ => Path.GetExtension(Name(file)).TrimStart('.').ToUpperInvariant() is { Length: > 0 } ext ? ext : "Файл"
        };
        return $"{type} · {Size(file.FileSizeBytes)}";
    }
}

public sealed record MediaViewerRequest(AttachmentDto Attachment, Func<CancellationToken, Task<byte[]>> LoadBytes);

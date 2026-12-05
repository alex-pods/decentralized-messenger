using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("AttachmentComposerChecks")]

namespace MessengerDesktop.Attachments.Composer;

internal sealed record SelectedFile(string Name, string Mime, byte[] Bytes)
{
    public string Details
    {
        get
        {
            var extension = Path.GetExtension(Name).TrimStart('.').ToUpperInvariant();
            return $"{(extension.Length == 0 ? "Без расширения" : extension)} · {Bytes.Length:N0} Б";
        }
    }

    internal static string ContentType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".gif" => "image/gif", ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".webp" => "image/webp",
        ".mp4" or ".m4v" => "video/mp4", ".mov" => "video/quicktime", ".webm" => "video/webm",
        ".mkv" => "video/x-matroska", ".avi" => "video/x-msvideo",
        ".wav" => "audio/wav", ".mp3" => "audio/mpeg", ".ogg" or ".opus" => "audio/ogg",
        ".m4a" => "audio/mp4", ".flac" => "audio/flac", ".aac" => "audio/aac",
        ".pdf" => "application/pdf", ".txt" => "text/plain", ".zip" => "application/zip",
        _ => "application/octet-stream"
    };
}

public sealed class AttachmentDraft
{
    internal const int MaxFiles = 10, MaxBytes = 10 * 1024 * 1024, MaxCaption = 4096;
    private readonly ObservableCollection<SelectedFile> _files = [];
    private readonly MessengerClient _client;
    private readonly string _chatId;
    private readonly string? _replyToId;
    internal ReadOnlyObservableCollection<SelectedFile> Files { get; }
    internal AttachmentDraft(MessengerClient client, string chatId, string originalText, string? replyToId)
    {
        _client = client;
        _chatId = chatId;
        _replyToId = replyToId;
        Caption = originalText;
        OriginalText = originalText;
        Files = new(_files);
    }

    private string? _clientRef;
    private string? _messageId;
    internal bool Locked => _clientRef != null;
    internal bool Sending { get; private set; }
    internal event Action? SendingChanged;
    internal string ChatId => _chatId;
    internal string? ReplyToId => _replyToId;
    internal string OriginalText { get; }
    internal long AfterSequence { get; set; }
    internal bool Voice { get; private set; }
    internal string Caption { get; private set; }
    internal bool CanSend => !Sending && !_client.AntispamBlocked && Files.Count > 0 && Caption.Length <= MaxCaption;

    internal void SetCaption(string text)
    {
        if (!Locked) Caption = text;
    }

    internal static async Task<SelectedFile> ReadFile(string name, Stream input, CancellationToken ct)
    {
        if (input.CanSeek && input.Length > MaxBytes) throw TooLarge();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxBytes) throw TooLarge();
            buffer.Write(chunk, 0, read);
        }
        return new(name, SelectedFile.ContentType(name), buffer.ToArray());
    }

    private static InvalidDataException TooLarge() => new("Каждый файл должен быть не больше 10 МБ.");

    internal void Add(IReadOnlyList<SelectedFile> batch, bool voice = false)
    {
        if (Locked || Voice || voice && (Files.Count != 0 || batch.Count != 1))
            throw new InvalidOperationException("Состав вложений нельзя изменить.");
        if (Files.Count + batch.Count > MaxFiles) throw new InvalidDataException("Можно выбрать до 10 файлов.");
        if (batch.Any(f => f.Bytes.Length > MaxBytes)) throw TooLarge();
        Voice = voice;
        foreach (var item in batch) _files.Add(item);
    }

    internal void Remove(SelectedFile file)
    {
        if (!Locked && _files.Remove(file)) Voice = false;
    }

    private string Fallback => Voice ? "Голосовое сообщение" : Files.Count > 1 ? "Вложения" :
        Files[0].Mime.Split('/')[0] switch
        {
            "video" => "Видео", "audio" => "Аудио", "image" => Files[0].Mime == "image/gif" ? "GIF" : "Изображение",
            _ => "Файл"
        };

    internal async Task<string?> Send(CancellationToken ct)
    {
        if (!CanSend) return null;
        Sending = true;
        var firstAttempt = !Locked;
        _clientRef ??= Guid.NewGuid().ToString("N");
        try
        {
            _messageId ??= await _client.SendMessage(_chatId, string.IsNullOrWhiteSpace(Caption) ? Fallback : Caption,
                _replyToId, _clientRef, ct);
            ct.ThrowIfCancellationRequested();
            var batch = Files.Select(f => (f.Name, f.Mime, f.Bytes)).ToArray();
            var received = await _client.UploadImages(_messageId, batch, ct);
            if (received.Count != batch.Length || !received.Zip(batch).All(p =>
                p.First.MessageId == _messageId && p.First.FileName == p.Second.Name &&
                p.First.FileType == p.Second.Mime && p.First.FileSizeBytes == p.Second.Bytes.Length))
                throw new InvalidDataException("Сервер подтвердил другой набор вложений.");
            return _messageId;
        }
        catch (ApiException ex) when (firstAttempt && _messageId == null && ex.Status is >= 400 and < 500 and not 408)
        {
            _clientRef = null;
            throw;
        }
        finally { Sending = false; SendingChanged?.Invoke(); }
    }

    internal void Clear() => _files.Clear();
}

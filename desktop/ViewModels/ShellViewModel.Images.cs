using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SkiaSharp;

namespace MessengerDesktop;

public partial class ShellViewModel
{
    public ObservableCollection<ImagePreviewItem> ImagePreviews { get; } = new();
    CancellationTokenSource? _imageLoad;
    string? _imageMessageId;

    [RelayCommand]
    void ShowImages(MessageItem? message)
    {
        if (message?.HasImages != true || !Messages.Contains(message)) return;
        ClearImagePreviews();
        Error = null;
        Overlay = "images";
        _imageMessageId = message.Id;
        _imageLoad = new CancellationTokenSource();
        var items = message.Images.Select(a => new ImagePreviewItem(a)).ToArray();
        foreach (var item in items) ImagePreviews.Add(item);
        _ = LoadImagePreviews(items, _imageLoad.Token);
    }

    async Task LoadImagePreviews(IEnumerable<ImagePreviewItem> items, CancellationToken ct)
    {
        // Decode one at a time; do not retain the full-size files after rendering.
        foreach (var item in items)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                var bytes = await GetImageBytes(item.Attachment, ct);
                var bitmap = await Task.Run(() => ImagePreviewItem.Decode(bytes), ct);
                if (ct.IsCancellationRequested) { bitmap.Dispose(); return; }
                item.Bitmap = bitmap;
                item.AnimationBytes = bytes.Length >= 3 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' ? bytes : null;
                item.Status = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                item.CanRetry = CanUseLocalHistory(ex);
                item.Status = ex is ApiException { Status: 401 or 403 or 404 }
                    ? "Не удалось открыть: изображение недоступно."
                    : item.CanRetry ? "Не удалось загрузить изображение." : "Не удалось открыть файл.";
            }
        }
    }

    [RelayCommand]
    async Task RetryImagePreview(ImagePreviewItem item)
    {
        if (!item.CanRetry || _imageLoad is not { IsCancellationRequested: false } load || !ImagePreviews.Contains(item)) return;
        item.CanRetry = false;
        item.Status = "Загрузка картинки…";
        await LoadImagePreviews([item], load.Token);
    }

    internal async Task<byte[]> GetAttachmentBytes(AttachmentDto attachment, CancellationToken ct)
    {
        var chatId = SelectedChat?.Id ?? throw new InvalidOperationException("Чат закрыт.");
        void CheckVisible()
        {
            ct.ThrowIfCancellationRequested();
            if (_closed || SelectedChat?.Id != chatId || !Messages.Any(message => message.Id == attachment.MessageId &&
                    !message.IsDeleted && !message.IsNotStored &&
                    message.Attachments.Concat(message.Images).Any(file => file.Id == attachment.Id)))
                throw new InvalidOperationException("Вложение больше недоступно.");
        }

        CheckVisible();
        var cached = await ReadLocalHistory(store => store.Attachments.Read(chatId, attachment.MessageId, attachment.Id));
        CheckVisible();
        try
        {
            var result = await _api.ReadAttachment(attachment.Id, cached?.ETag, ct);
            CheckVisible();
            if (result.Bytes is not { } bytes)
                return cached?.Bytes ?? throw new InvalidDataException("Вложение отсутствует в кэше.");
            CacheHistory(store => store.Attachments.Write(chatId, attachment.MessageId, attachment.Id,
                new CachedAttachment(result.ETag, bytes)));
            return bytes;
        }
        catch (ApiException ex) when (ex.Status is 401 or 403 or 404)
        {
            CacheHistory(store => store.Attachments.Remove(chatId, attachment.MessageId, attachment.Id));
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && CanUseLocalHistory(ex) && cached != null)
        {
            CheckVisible();
            // Re-read after queued invalidations from other concurrent requests.
            var fallback = await ReadLocalHistory(store => store.Attachments.Read(chatId, attachment.MessageId, attachment.Id));
            CheckVisible();
            if (fallback == null) throw;
            return fallback.Bytes;
        }
    }

    void ClearImagePreviews()
    {
        _imageLoad?.Cancel();
        _imageLoad?.Dispose();
        _imageLoad = null;
        _imageMessageId = null;
        DisposeItems(ImagePreviews);
    }

    void AttachmentAdded(WsEventDto e)
    {
        if (e.ChatId != SelectedChat?.Id || e.Attachment is not { } attachment ||
            e.MessageId != attachment.MessageId) return;
        var message = Messages.FirstOrDefault(m => m.Id == attachment.MessageId);
        if (message == null || message.IsDeleted || message.IsNotStored || message.Attachments.Any(a => a.Id == attachment.Id)) return;
        message.Attachments = [.. message.Attachments, attachment];
        if (!attachment.IsImage) return;
        message.Images = [.. message.Images, attachment];
        if (_imageMessageId == message.Id && _imageLoad != null)
        {
            var item = new ImagePreviewItem(attachment);
            ImagePreviews.Add(item);
            _ = LoadImagePreviews([item], _imageLoad.Token);
        }
    }
}

public partial class ImagePreviewItem(AttachmentDto attachment) : ObservableObject, IDisposable
{
    public AttachmentDto Attachment { get; } = attachment;
    public string Name => "Изображение";
    [ObservableProperty] private Bitmap? _bitmap;
    [ObservableProperty] private byte[]? _animationBytes;
    [ObservableProperty] private string? _status = "Загрузка картинки…";
    [ObservableProperty] private bool _canRetry;

    internal static Bitmap Decode(byte[] bytes, int maxDimension = 1200) =>
        Decode(bytes, maxDimension, out _);

    internal static Bitmap Decode(byte[] bytes, int maxDimension, out SKEncodedImageFormat format)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0 ||
            (long)codec.Info.Width * codec.Info.Height > 32_000_000)
            throw new InvalidDataException("Изображение повреждено или превышает 32 мегапикселя");
        format = codec.EncodedFormat;
        using var stream = new MemoryStream(bytes);
        return codec.Info.Width >= codec.Info.Height
            ? Bitmap.DecodeToWidth(stream, Math.Min(codec.Info.Width, maxDimension))
            : Bitmap.DecodeToHeight(stream, Math.Min(codec.Info.Height, maxDimension));
    }

    public void Dispose()
    {
        var old = Bitmap;
        Bitmap = null;
        AnimationBytes = null;
        old?.Dispose();
    }
}

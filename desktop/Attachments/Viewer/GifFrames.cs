using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace MessengerDesktop.Attachments.Viewer;

/// <summary>Decodes one composited GIF frame at a time instead of caching every frame.</summary>
public sealed class GifFrames : IDisposable
{
    readonly object _gate = new();
    readonly SKData _data;
    readonly SKCodec _codec;
    readonly SKBitmap _pixels;
    readonly SKCodecFrameInfo[] _info;
    readonly int _maxDimension;
    bool _disposed;
    int _previous = -1;
    public int Count => _info.Length;

    public GifFrames(byte[] bytes, int maxDimension = 480)
    {
        _data = SKData.CreateCopy(bytes);
        try
        {
            _codec = SKCodec.Create(_data) ?? throw new InvalidDataException("Повреждённый GIF.");
            if (_codec.EncodedFormat != SKEncodedImageFormat.Gif || _codec.FrameCount < 2 ||
                _codec.FrameCount > 1000 || (long)_codec.Info.Width * _codec.Info.Height > 8_000_000)
                throw new InvalidDataException("Анимация слишком большая или не содержит нескольких кадров.");
            _pixels = new SKBitmap(_codec.Info.Width, _codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            _info = _codec.FrameInfo;
            _maxDimension = maxDimension;
        }
        catch { _codec?.Dispose(); _data.Dispose(); throw; }
    }

    public (Bitmap Bitmap, TimeSpan Delay) Read(int frame)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Reuse the composited previous canvas when valid. RestorePrevious needs reconstruction.
            var reusable = _info[frame].RequiredFrame >= 0 && _previous >= _info[frame].RequiredFrame && _previous < frame &&
                _info[_previous].DisposalMethod != SKCodecAnimationDisposalMethod.RestorePrevious;
            var result = _codec.GetPixels(_pixels.Info, _pixels.GetPixels(),
                new SKCodecOptions(frame) { PriorFrame = reusable ? _previous : -1 });
            if (result != SKCodecResult.Success && reusable)
                result = _codec.GetPixels(_pixels.Info, _pixels.GetPixels(), new SKCodecOptions(frame));
            if (result != SKCodecResult.Success) throw new InvalidDataException("Не удалось прочитать кадр GIF.");
            _previous = frame;
            var ratio = Math.Min(1d, (double)_maxDimension / Math.Max(_pixels.Width, _pixels.Height));
            using var scaled = _pixels.Resize(new SKImageInfo(Math.Max(1, (int)(_pixels.Width * ratio)),
                Math.Max(1, (int)(_pixels.Height * ratio)), SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.Medium)
                ?? throw new InvalidDataException("Не удалось уменьшить кадр GIF.");
            var bitmap = new WriteableBitmap(new PixelSize(scaled.Width, scaled.Height), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            using (var target = bitmap.Lock())
            {
                var row = new byte[scaled.Width * 4];
                for (var y = 0; y < scaled.Height; y++)
                {
                    Marshal.Copy(scaled.GetPixels() + y * scaled.RowBytes, row, 0, row.Length);
                    Marshal.Copy(row, 0, target.Address + y * target.RowBytes, row.Length);
                }
            }
            return (bitmap, TimeSpan.FromMilliseconds(Math.Clamp(_info[frame].Duration, 20, 10000)));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pixels.Dispose(); _codec.Dispose(); _data.Dispose();
        }
    }
}

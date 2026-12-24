using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LibVLCSharp.Shared;

namespace MessengerDesktop.Attachments.Viewer;

/// <summary>One local media file and its decoder. No native video window or external process.</summary>
public sealed class AttachmentPlayback : IDisposable
{
    static readonly object NativeInit = new();
    readonly object _frameGate = new();
    readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    LibVLC? _vlc;
    Media? _media;
    MediaPlayer? _player;
    IntPtr _pixels;
    int _version, _shownVersion;
    bool _disposed;
    volatile bool _failed, _ended;
    public string TemporaryFile { get; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool Failed => _failed;
    public bool Ended => _ended;
    public bool IsPlaying => !_disposed && _player?.IsPlaying == true;
    public long Duration => _disposed ? 0 : Math.Max(_player?.Length ?? 0, _media?.Duration ?? 0);
    public long Position => _disposed ? 0 : Math.Max(0, _player?.Time ?? 0);
    public bool CanSeek => !_disposed && _player?.IsSeekable == true;

    AttachmentPlayback(string temporaryFile) => TemporaryFile = temporaryFile;

    public static async Task<AttachmentPlayback> Open(byte[] bytes, bool video, CancellationToken ct)
    {
        if (bytes.Length is 0 or > 10 * 1024 * 1024) throw new InvalidDataException("Некорректный размер вложения.");
        var directory = Path.Combine(Path.GetTempPath(), "messenger-media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var result = new AttachmentPlayback(Path.Combine(directory, "media.bin"));
        try
        {
            await File.WriteAllBytesAsync(result.TemporaryFile, bytes, ct).ConfigureAwait(false);
            await Task.Run(() => result.Initialize(video), ct).ConfigureAwait(false);
            await result._media!.Parse(MediaParseOptions.ParseLocal, 5000, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            result.ConfigureVideo(video);
            // Start muted to obtain a poster/duration, then pause before exposing controls.
            result._player!.Mute = true;
            if (!result._player.Play()) throw new InvalidDataException("Не удалось открыть медиафайл.");
            await result._ready.Task.WaitAsync(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
            result._player.SetPause(true);
            await result._paused.Task.WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            if (result.CanSeek) result._player.Time = 0;
            return result;
        }
        catch
        {
            await Task.Run(result.Dispose).ConfigureAwait(false);
            throw;
        }
    }

    void Initialize(bool video)
    {
        lock (NativeInit) Core.Initialize();
        _vlc = new LibVLC("--no-video-title-show", "--no-osd", "--no-sub-autodetect-file", "--avcodec-hw=none");
        _media = new Media(_vlc, new Uri(TemporaryFile));
        if (!video) _media.AddOption(":no-video");
        _media.AddOption(":no-input-repeat");
        _player = new MediaPlayer(_vlc) { Media = _media };
        _player.Paused += (_, _) => _paused.TrySetResult();
        _player.EncounteredError += (_, _) =>
        {
            _failed = true;
            _ready.TrySetException(new InvalidDataException("Формат не поддерживается или файл повреждён."));
        };
        _player.EndReached += (_, _) => { _ended = true; };
        if (!video) _player.Playing += (_, _) => _ready.TrySetResult();
    }

    void ConfigureVideo(bool video)
    {
        if (!video) return;
        var track = _media!.Tracks.FirstOrDefault(t => t.TrackType == TrackType.Video);
        var sourceWidth = track.Data.Video.Width;
        var sourceHeight = track.Data.Video.Height;
        if (sourceWidth == 0 || sourceHeight == 0 || (long)sourceWidth * sourceHeight > 100_000_000)
            throw new InvalidDataException("Видео не содержит доступного изображения.");
        var ratio = Math.Min(1, 960d / Math.Max(sourceWidth, sourceHeight));
        Width = Math.Max(1, (int)(sourceWidth * ratio));
        Height = Math.Max(1, (int)(sourceHeight * ratio));
        _pixels = Marshal.AllocHGlobal(Width * Height * 4);
        _player!.SetVideoFormat("RV32", (uint)Width, (uint)Height, (uint)Width * 4);
        _player.SetVideoCallbacks(LockFrame, UnlockFrame, DisplayFrame);
    }

    IntPtr LockFrame(IntPtr opaque, IntPtr planes)
    {
        Monitor.Enter(_frameGate);
        Marshal.WriteIntPtr(planes, _pixels);
        return IntPtr.Zero;
    }
    void UnlockFrame(IntPtr opaque, IntPtr picture, IntPtr planes) => Monitor.Exit(_frameGate);
    void DisplayFrame(IntPtr opaque, IntPtr picture)
    {
        Interlocked.Increment(ref _version);
        _ready.TrySetResult();
    }

    public WriteableBitmap CreateFrame() => new(new PixelSize(Width, Height), new Vector(96, 96),
        PixelFormat.Bgra8888, AlphaFormat.Opaque);

    public unsafe bool CopyFrame(WriteableBitmap target)
    {
        lock (_frameGate)
        {
            var version = Volatile.Read(ref _version);
            if (_disposed || _pixels == IntPtr.Zero || version == 0 || version == _shownVersion) return false;
            using var framebuffer = target.Lock();
            for (var row = 0; row < Height; row++)
                Buffer.MemoryCopy((void*)(_pixels + row * Width * 4), (void*)(framebuffer.Address + row * framebuffer.RowBytes),
                    framebuffer.RowBytes, Width * 4);
            _shownVersion = version;
            return true;
        }
    }

    public void Toggle()
    {
        if (_disposed) return;
        if (IsPlaying) { _player!.SetPause(true); return; }
        _player!.Mute = false;
        if (_ended)
        {
            _player.Stop();
            _ended = false;
            if (!_player.Play()) throw new IOException("Не удалось повторить воспроизведение.");
        }
        else _player.SetPause(false);
    }

    public void Seek(long milliseconds)
    {
        if (CanSeek) _player!.Time = Math.Clamp(milliseconds, 0, Math.Max(0, Duration - 100));
    }

    public void Pause() { if (!_disposed) _player?.SetPause(true); }

    public void Dispose()
    {
        if (_disposed) return;
        _player?.Stop();
        _player?.Dispose();
        _media?.Dispose();
        _vlc?.Dispose();
        lock (_frameGate)
        {
            _disposed = true;
            if (_pixels != IntPtr.Zero) Marshal.FreeHGlobal(_pixels);
            _pixels = IntPtr.Zero;
        }
        try { File.Delete(TemporaryFile); Directory.Delete(Path.GetDirectoryName(TemporaryFile)!); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

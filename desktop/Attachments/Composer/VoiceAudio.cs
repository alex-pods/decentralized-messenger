using Avalonia.Threading;
using NAudio.Wave;

namespace MessengerDesktop.Attachments.Composer;

// WAV stays in memory. Reserve the actual header and write only complete PCM frames.
internal sealed class VoiceBuffer : IDisposable
{
    internal static readonly WaveFormat Format = new(16000, 16, 1);
    private readonly MemoryStream _stream = new();
    private readonly WaveFileWriter _writer;
    private readonly int _capacity;
    private int _written;
    internal VoiceBuffer()
    {
        _writer = new WaveFileWriter(_stream, Format);
        var available = (int)(AttachmentDraft.MaxBytes - _stream.Length);
        _capacity = available - available % Format.BlockAlign;
    }
    internal TimeSpan Duration => TimeSpan.FromSeconds((double)Volatile.Read(ref _written) / Format.AverageBytesPerSecond);
    internal bool Append(byte[] buffer, int count)
    {
        int length = Math.Min(count - count % Format.BlockAlign, _capacity - _written);
        _writer.Write(buffer, 0, length);
        Interlocked.Add(ref _written, length);
        return _written == _capacity;
    }
    internal byte[] Finish()
    {
        _writer.Dispose();
        return _written == 0 ? [] : _stream.ToArray();
    }
    public void Dispose() => _writer.Dispose();
}

internal interface IVoiceAudio : IDisposable
{
    TimeSpan Duration { get; }
    event Action<byte[]?, Exception?>? Recorded;
    event Action<Exception?>? PreviewEnded;
    void Record();
    void StopRecording();
    void Play(byte[] wav);
    void StopPreview();
}

internal sealed class WindowsVoiceAudio : IVoiceAudio
{
    private readonly object _gate = new();
    private WaveInEvent? _input;
    private VoiceBuffer? _buffer;
    private WaveOutEvent? _output;
    private WaveFileReader? _reader;
    public TimeSpan Duration => _buffer?.Duration ?? TimeSpan.Zero;
    public event Action<byte[]?, Exception?>? Recorded;
    public event Action<Exception?>? PreviewEnded;

    public void Record()
    {
        if (!OperatingSystem.IsWindows() || WaveInEvent.DeviceCount == 0)
            throw new InvalidOperationException("Микрофон недоступен.");
        try
        {
            _buffer = new VoiceBuffer();
            _input = new WaveInEvent { WaveFormat = VoiceBuffer.Format, BufferMilliseconds = 100 };
            _input.DataAvailable += OnData;
            _input.RecordingStopped += OnStopped;
            _input.StartRecording();
        }
        catch { ReleaseInput(); throw; }
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        lock (_gate)
        {
            if (_input != null && ReferenceEquals(sender, _input) && _buffer!.Append(e.Buffer, e.BytesRecorded))
                _input.StopRecording();
        }
    }

    private void OnStopped(object? sender, StoppedEventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (sender != _input || _input == null) return;
        byte[]? bytes = null;
        Exception? error = e.Exception;
        try { lock (_gate) if (error == null) bytes = _buffer!.Finish(); }
        catch (Exception ex) { error = ex; }
        finally { ReleaseInput(); }
        Recorded?.Invoke(bytes, error);
    });

    public void StopRecording() => _input?.StopRecording();

    private void ReleaseInput()
    {
        WaveInEvent? input;
        lock (_gate)
        {
            input = _input;
            _input = null;
            _buffer?.Dispose();
            _buffer = null;
        }
        if (input == null) return;
        input.DataAvailable -= OnData;
        input.RecordingStopped -= OnStopped;
        input.Dispose();
    }

    public void Play(byte[] wav)
    {
        StopPreview();
        try
        {
            _reader = new WaveFileReader(new MemoryStream(wav, writable: false));
            _output = new WaveOutEvent();
            _output.PlaybackStopped += OnPreviewEnded;
            _output.Init(_reader);
            _output.Play();
        }
        catch { StopPreview(); throw; }
    }

    private void OnPreviewEnded(object? sender, StoppedEventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_output == null || sender != _output) return;
        StopPreview();
        PreviewEnded?.Invoke(e.Exception);
    });

    public void StopPreview()
    {
        if (_output != null)
        {
            _output.PlaybackStopped -= OnPreviewEnded;
            _output.Dispose();
            _output = null;
        }
        _reader?.Dispose();
        _reader = null;
    }

    public void Dispose()
    {
        try { ReleaseInput(); }
        finally { StopPreview(); }
    }
}

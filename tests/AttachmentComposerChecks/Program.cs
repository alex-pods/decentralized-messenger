using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MessengerDesktop;
using MessengerDesktop.Attachments.Composer;
using NAudio.Wave;

var folder = Directory.CreateTempSubdirectory("attachment-check-");
try
{
    ServerTrustStore.TestFilePath = Path.Combine(folder.FullName, "trust.json");
    var http = new RequestFixture();
    using var client = new MessengerClient("http://localhost", "test-token", http);
    NetworkChecks(client, http).GetAwaiter().GetResult();
    WaveChecks();
    if (args is [var backendDll]) BackendRoundTrip.Run(backendDll, folder.FullName).GetAwaiter().GetResult();
    ViewChecks(client, http, folder.FullName);
}
finally
{
    ServerTrustStore.TestFilePath = null;
    folder.Delete(recursive: true);
}

static void Check(bool result, string label)
{
    if (!result) throw new Exception(label);
    Console.WriteLine("OK " + label);
}
static async Task Expect<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}

static async Task NetworkChecks(MessengerClient client, RequestFixture http)
{
    var draft = new AttachmentDraft(client, RequestFixture.Chat, "Черновик", "reply-id");
    var original = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
    var file = await AttachmentDraft.ReadFile("Лекция.bin", new MemoryStream(original), default);
    draft.Add([file]);
    await Expect<InvalidDataException>(() => AttachmentDraft.ReadFile("large", new MemoryStream(new byte[AttachmentDraft.MaxBytes + 1]), default));
    var limitFile = await AttachmentDraft.ReadFile("exact", new MemoryStream(new byte[AttachmentDraft.MaxBytes]), default);
    Check(limitFile.Bytes.Length == AttachmentDraft.MaxBytes, "exact size accepted");
    await Expect<InvalidOperationException>(() => { draft.Add([file], voice: true); return Task.CompletedTask; });
    draft.Add(Enumerable.Repeat(file, 9).ToList());
    await Expect<InvalidDataException>(() => { draft.Add([file]); return Task.CompletedTask; });
    draft.SetCaption(new string('x', 4097));
    Check(await draft.Send(default) == null && http.Creates.Count == 0, "oversize caption and count rejected before POST");
    string caption = new('я', 4096);
    draft.SetCaption(caption);
    http.Blocked = true;
    await client.RefreshAntispam();
    Check(await draft.Send(default) == null && http.Creates.Count == 0, "antispam blocks both requests");
    http.Blocked = false;
    await client.RefreshAntispam();
    http.LoseCreate = true;
    await Expect<HttpRequestException>(() => draft.Send(default));
    draft.SetCaption("changed");
    draft.Remove(file);
    Check(draft.Locked && draft.Caption == caption && draft.Files.Count == 10, "ambiguous create freezes draft");
    http.LoseUpload = true;
    await Expect<HttpRequestException>(() => draft.Send(default));
    Check(http.Creates.Count == 2 && http.Uploads.Count == 1 &&
        http.Creates.Select(x => x.GetProperty("client_ref").GetString()).Distinct().Count() == 1 &&
        http.Creates.All(x => x.GetProperty("reply_to_id").GetString() == "reply-id" && x.GetProperty("text").GetString() == caption),
        "retry create uses original client_ref, reply and caption");
    http.WrongBatch = true;
    await Expect<InvalidDataException>(() => draft.Send(default));
    http.WrongBatch = false;
    http.HoldUpload = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var retry = draft.Send(default);
    Check(draft.Sending && await draft.Send(default) == null, "double send suppressed");
    http.HoldUpload.SetResult();
    Check(await retry == RequestFixture.Message && http.Creates.Count == 2 && http.Uploads.Count == 3,
        "retry targets existing message after lost upload or mismatched response");
    Check(http.Uploads.All(u => u.Parts.Count == 10 && u.Parts.All(p =>
        p.Name == file.Name && p.Mime == file.Mime && original.SequenceEqual(p.Bytes))), "all ten multipart fields preserve name, MIME and bytes");
    http.HoldUpload = null;
    foreach (var (name, fallback) in new[] { ("x.gif","GIF"), ("x.mp4","Видео"), ("x.mp3","Аудио"), ("x.dat","Файл") })
    {
        var single = new AttachmentDraft(client, RequestFixture.Chat, "", null);
        single.Add([new(name, SelectedFile.ContentType(name), [])]);
        await single.Send(default);
        Check(http.Creates.Last().GetProperty("text").GetString() == fallback &&
            http.Uploads.Last().Parts.Single().Name == name, "single upload " + fallback);
    }
}

static void WaveChecks()
{
    using var wave = new VoiceBuffer();
    byte[] block = new byte[3200];
    int iterations = 0;
    while (!wave.Append(block, block.Length) && ++iterations < 4000) { }
    var bytes = wave.Finish();
    using var reader = new WaveFileReader(new MemoryStream(bytes));
    Check(iterations < 4000 && bytes.Length <= AttachmentDraft.MaxBytes && bytes.Length > AttachmentDraft.MaxBytes - 2 &&
        reader.Length % reader.BlockAlign == 0 && reader.TotalTime == wave.Duration, "automatic limit produces valid, sample-aligned WAV");
}

static void ViewChecks(MessengerClient client, RequestFixture http, string folder)
{
    AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .WithInterFont().SetupWithoutStarting();
    var audio = new TestAudio();
    var view = new AttachmentComposerView(client, RequestFixture.Chat, "draft", null, audio);
    var window = new Window { Width = 360, Height = 490, Content = view };
    window.Show();
    Button Button(string name) => view.FindControl<Button>(name)!;
    void Pump() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
    void Click(Button b)
    {
        if (!b.IsEffectivelyEnabled || !b.IsEffectivelyVisible) throw new Exception("Cannot click " + b.Content);
        b.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Pump();
    }
    void Wait(Func<bool> done)
    {
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (!done() && timeout.ElapsedMilliseconds < 5000) { Pump(); Thread.Sleep(2); }
        Check(done(), "UI action completed");
    }
    Pump();
    Check(view.FindControl<TextBox>("CaptionBox")!.Text == "draft" && !Button("SendButton").IsEnabled, "initial caption and empty send state");
    var path = Path.Combine(folder, new string('a', 100) + ".gif");
    File.WriteAllBytes(path, [0, 255, 0]);
    async Task<IReadOnlyList<IStorageFile>> Pick() => [await window.StorageProvider.TryGetFileFromPathAsync(path) ?? throw new Exception("Cannot open fixture")];
    var selection = view.ChooseFiles(Pick);
    Wait(() => selection.IsCompleted);
    selection.GetAwaiter().GetResult();
    var second = view.ChooseFiles(Pick);
    Wait(() => second.IsCompleted);
    second.GetAwaiter().GetResult();
    Button[] RemoveButtons() => view.GetVisualDescendants().OfType<Button>().Where(b => Equals(b.Content, "Убрать")).ToArray();
    Check(RemoveButtons().Length == 2, "append selection preserves previous file");
    Click(RemoveButtons()[0]);
    var item = RemoveButtons().Single();
    foreach (var b in view.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible))
    {
        var pos = b.TranslatePoint(default, window)!.Value;
        Check(pos.X >= 0 && pos.X + b.Bounds.Width <= 361, $"360px layout: {b.Content}");
    }
    Check(!Button("Record").IsEnabled && Button("SendButton").IsEnabled, "selected file prevents recording");
    Click(item);
    audio.Deny = true;
    Click(Button("Record"));
    Check(view.FindControl<TextBlock>("ErrorLabel")!.IsVisible && Button("Record").IsEnabled, "microphone failure is recoverable");
    audio.Deny = false;
    Click(Button("Record"));
    Check(!Button("Choose").IsEnabled && !Button("SendButton").IsEnabled, "recording locks file picker and send");
    Click(Button("Discard"));
    Click(Button("Record"));
    Click(Button("Stop"));
    Check(Button("Preview").IsVisible && !Button("Choose").IsEnabled && Button("SendButton").IsEnabled, "discard, rerecord and stop");
    Click(Button("Preview"));
    Check(audio.Playing, "preview started");
    Click(Button("Preview"));
    Check(!audio.Playing, "preview stopped");
    Click(Button("Preview"));
    audio.FinishPreview();
    Check(Equals(Button("Preview").Content,"Прослушать"), "natural end resets preview");
    view.FindControl<TextBox>("CaptionBox")!.Text = "";
    Pump();
    string? sent = null;
    view.Sent += id => sent = id;
    Click(Button("SendButton"));
    Wait(() => sent != null);
    Check(sent == RequestFixture.Message && audio.Disposed && http.Creates.Last().GetProperty("text").GetString() == "Голосовое сообщение"
        && http.Uploads.Last().Parts.Single().Mime == "audio/wav", "voice send returns message ID and releases audio");
    audio = new();
    view = new(client, RequestFixture.Chat, "", null, audio);
    window.Content = view;
    Pump();
    bool cancelled = false;
    view.Cancelled += () => cancelled = true;
    Click(Button("Record"));
    Click(Button("Cancel"));
    Check(cancelled && audio.Disposed, "cancel during recording releases audio");
    audio = new();
    view = new(client, RequestFixture.Chat, "", null, audio);
    window.Content = view;
    Pump();
    Click(Button("Record"));
    var pending = new TaskCompletionSource<IReadOnlyList<IStorageFile>>();
    window.Content = null;
    Pump();
    Check(audio.Disposed, "removing the component releases microphone");
    audio = new();
    view = new(client, RequestFixture.Chat, "", null, audio);
    window.Content = view;
    Pump();
    var pendingRead = view.ChooseFiles(() => pending.Task);
    window.Close();
    Pump();
    pending.SetResult([]);
    Wait(() => pendingRead.IsCompleted);
    Check(audio.Disposed && pendingRead.IsCompletedSuccessfully, "close while picker is open releases resources and ignores its result");
}

internal sealed class TestAudio : IVoiceAudio
{
    public TimeSpan Duration => TimeSpan.FromSeconds(1);
    public bool Deny, Disposed, Playing;
    public event Action<byte[]?, Exception?>? Recorded;
    public event Action<Exception?>? PreviewEnded;
    public void Record() { if (Deny) throw new UnauthorizedAccessException(); }
    public void StopRecording()
    {
        using var buffer = new VoiceBuffer();
        buffer.Append(new byte[32000], 32000);
        Recorded?.Invoke(buffer.Finish(), null);
    }
    public void Play(byte[] wav) { Playing = true; }
    public void StopPreview() { Playing = false; }
    public void FinishPreview() { Playing = false; PreviewEnded?.Invoke(null); }
    public void Dispose() { Disposed = true; Playing = false; }
}

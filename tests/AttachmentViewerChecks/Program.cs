using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LibVLCSharp.Shared;
using MessengerDesktop;
using MessengerDesktop.Attachments.Viewer;
using MessengerDesktop.Attachments.Composer;
using MessengerDesktop.Views;

internal static class Program
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    [STAThread]
    static int Main(string[] args)
    {
        try { Run(args); return 0; }
        catch (Exception ex) { Console.WriteLine("FAIL " + ex.ToString().Replace(Environment.NewLine, " | ")); return 1; }
    }

    static void Run(string[] args)
    {
        using var fixture = JsonDocument.Parse(System.IO.File.ReadAllText(args[0]));
        var input = fixture.RootElement;
        var output = Path.GetFullPath(args[1]);
        var state = Path.Combine(Path.GetDirectoryName(args[0])!, "desktop-state");
        Directory.CreateDirectory(state);
        SetPath("ServerTrustStore", "TestFilePath", Path.Combine(state, "trust.json"));
        SetPath("AccountStore", "FilePath", Path.Combine(state, "accounts.json"));
        SetPath("LocalHistoryStore", "DirectoryPath", Path.Combine(state, "history"));
        SetPath("LocalPinStore", "DirectoryPath", Path.Combine(state, "pins"));
        SetPath("Appearance.ThemeSettings", "FilePath", Path.Combine(state, "theme.json"));
        SetPath("Settings.AppPreferences", "FilePath", Path.Combine(state, "preferences.json"));
        SetPath("Appearance.WallpaperSettings", "DirectoryPath", Path.Combine(state, "wallpapers"));
        Preview.Server = input.GetProperty("server").GetString();
        Preview.OutDir = state;
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .WithInterFont().SetupWithoutStarting();
        using var transport = new SwitchableTransport();
        using var api = new MessengerClient(Preview.Server!, input.GetProperty("token").GetString(), transport);
        var me = Wait(api.GetMe());
        var files = input.GetProperty("files").EnumerateArray().ToArray();
        AttachmentDto File(string name) => JsonSerializer.Deserialize<AttachmentDto>(files.Single(f => f.GetProperty("file_name").GetString() == name), MessengerClient.Json)!;
        byte[] Bytes(string name) => System.IO.File.ReadAllBytes(files.Single(f => f.GetProperty("file_name").GetString() == name).GetProperty("path").GetString()!);
        var window = new Window { Width = 1180, Height = 780 };
        var vm = new ShellViewModel(new Navigator(window), api, me);
        var view = new ShellView { DataContext = vm };
        window.Content = view;
        window.Show();
        _window = window;
        try
        {
            Until(() => vm.Chats.Count == 2, "chat list");
            var chatId = input.GetProperty("chat").GetString();
            vm.SelectedChat = vm.Chats.Single(c => c.Id == chatId);
            Until(() => vm.Messages.Count == files.Length, "message history");
            Until(() => view.GetVisualDescendants().OfType<AttachmentCard>().Count() == 5, "all non-image cards");
            Check(vm.Messages.Sum(m => m.FileAttachments.Count) == 5 && vm.Messages.Sum(m => m.Images.Count) == 1,
                "mixed attachments separated without losing metadata");
            AttachmentCard Card(string name) => view.GetVisualDescendants().OfType<AttachmentCard>()
                .Single(c => c.DataContext is AttachmentDto f && f.FileName == name);
            var videoCard = Card("movie.avi");
            Until(() => videoCard.GetVisualDescendants().OfType<Image>().Any(i => i.Source != null), "video poster", 25);
            Check(!view.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
                files.Any(f => t.Text?.Contains(f.GetProperty("file_name").GetString()!, StringComparison.Ordinal) == true)),
                "technical file names are hidden from messages, cards and chat previews");
            var caption = new MessageItem { Text = "Подпись пользователя", Attachments = [File("movie.avi")] };
            Check(caption.DisplayText == "Подпись пользователя", "user captions remain visible");
            Check(!view.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Сохранить как…") && b.IsEffectivelyVisible),
                "save actions are hidden in overflow menus");
            Check(!view.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "⋮")), "attachment cards have no separate overflow button");
            var documentMessage = vm.Messages.Single(m => m.Id == File("report.txt").MessageId);
            view.OpenMessageMenu(Card("report.txt"), documentMessage);
            var messageMenu = (ContextMenu)typeof(ShellView).GetProperty("ActiveMessageMenu", Private)!.GetValue(view)!;
            Check(messageMenu.Items.OfType<MenuItem>().Any(m => Equals(m.Header, "Сохранить вложение…")), "message actions offer save");
            messageMenu.Close();
            foreach (var dark in new[] { false, true })
            {
                MessengerDesktop.Appearance.ThemeSettings.Apply(MessengerDesktop.Appearance.ThemeSettings.Presets.First(p => p.Dark == dark));
                foreach (var width in new[] { 1180, 360 })
                {
                    window.Width = width;
                    Settle();
                    foreach (var card in view.GetVisualDescendants().OfType<AttachmentCard>())
                        Check(card.Bounds.Width <= 320 && card.Bounds.Width < width, "file card fits " + width);
                    view.FindControl<ListBox>("Log")!.ScrollIntoView(vm.Messages.Single(m => m.Id == File("movie.avi").MessageId));
                    Settle();
                    Shot(window, Path.Combine(output, $"attachments-{width}-{dark}.png"));
                }
            }
            MessengerDesktop.Appearance.ThemeSettings.Apply(MessengerDesktop.Appearance.ThemeSettings.Current with { Accent = "#5587DC" });
            Settle();
            var accentButton = videoCard.GetVisualDescendants().OfType<MediaPlayButton>().Single(b => b.IsEffectivelyVisible);
            Check(accentButton.GetVisualDescendants().OfType<Border>().Any(b => b.Background is SolidColorBrush brush && brush.Color == Color.Parse("#5587DC")),
                "existing media buttons update when the theme accent changes");
            Shot(window, Path.Combine(output, "attachments-accent-blue.png"));
            var destination = Path.Combine(output, "saved-report.txt");
            var bclFile = typeof(IStorageFile).Assembly.GetTypes().Single(t => t.Name == "BclStorageFile");
            using var destinationFile = (IStorageFile)Activator.CreateInstance(bclFile,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [new FileInfo(destination)], null)!;
            Wait(Card("report.txt").SaveTo(destinationFile));
            Check(System.IO.File.ReadAllBytes(destination).SequenceEqual(Bytes("report.txt")), "download/save writes the original file");
            var readMethod = typeof(ShellViewModel).GetMethod("GetAttachmentBytes", Private)!;
            Task<byte[]> Read(AttachmentDto attachment, CancellationToken ct = default) =>
                (Task<byte[]>)readMethod.Invoke(vm, [attachment, ct])!;
            var document = File("report.txt");
            Wait(Read(document));
            transport.Offline = true;
            Check(Wait(Read(document)).SequenceEqual(Bytes("report.txt")), "encrypted cache supports offline files");
            transport.Offline = false;
            transport.Missing = document.Id;
            ExpectFailure(() => Wait(Read(document)), "HTTP 404 invalidates file access");
            transport.Missing = null;
            transport.Offline = true;
            ExpectFailure(() => Wait(Read(document)), "revoked file does not return from stale cache");
            transport.Offline = false;
            transport.Block = document.Id;
            using (var cancellation = new CancellationTokenSource())
            {
                var pending = Read(document, cancellation.Token);
                cancellation.Cancel();
                ExpectFailure(() => Wait(pending), "in-flight file download can be cancelled");
            }
            transport.Block = null;
            Console.WriteLine("PASS files: cards, save, offline cache, revoked access and cancellation");

            // The same playback component is used for music and recorded voice messages.
            Click(Card("voice.wav"), "Воспроизвести");
            var audioView = Card("voice.wav").GetVisualDescendants().OfType<AttachmentPlayerView>().Single(v => v.IsEffectivelyVisible);
            Until(() => Player(audioView) != null, "inline audio prepared", 25);
            var audio = Player(audioView)!;
            ((MediaPlayer)typeof(AttachmentPlayback).GetField("_player", Private)!.GetValue(audio)!).Volume = 0;
            Until(() => audio.IsPlaying && audio.Position > 100, "audio playing");
            view.FindControl<ListBox>("Log")!.ScrollIntoView(vm.Messages.Single(m => m.Id == File("voice.wav").MessageId));
            Settle();
            Shot(window, Path.Combine(output, "audio-pause-icon.png"));
            Click(audioView, "Ⅱ Пауза");
            Until(() => !audio.IsPlaying, "audio paused");
            Check(audio.Duration >= 3500 && audio.CanSeek, "audio duration and seek support");
            var audioSeek = audioView.GetVisualDescendants().OfType<MediaSeekSlider>().Single();
            Check(audioSeek.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Any(p => p.Width == 6 && p.Height == 6),
                "audio thumb is a six-pixel triangle");
            audioSeek.Value = 1800;
            Settle();
            var seekPoint = audioSeek.TranslatePoint(new Point(audioSeek.Bounds.Width * .75, audioSeek.Bounds.Height / 2), window)!.Value;
            window.MouseDown(seekPoint, Avalonia.Input.MouseButton.Left);
            window.MouseUp(seekPoint, Avalonia.Input.MouseButton.Left);
            Until(() => audio.Position > 2200, $"audio seek responds to pointer input (value={audioSeek.Value}, enabled={audioSeek.IsEnabled}, bounds={audioSeek.Bounds}, point={seekPoint})");
            var thumb = audioSeek.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Thumb>().Single();
            var thumbPoint = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
            window.MouseDown(thumbPoint, Avalonia.Input.MouseButton.Left);
            window.MouseMove(thumbPoint - new Vector(audioSeek.Bounds.Width * .4, 0));
            window.MouseUp(thumbPoint - new Vector(audioSeek.Bounds.Width * .4, 0), Avalonia.Input.MouseButton.Left);
            Until(() => audio.Position < 2000, "audio seek responds to thumb dragging");

            Click(videoCard, "Воспроизвести");
            Check(vm.Overlay == "", "video does not open an overlay");
            var videoView = view.GetVisualDescendants().OfType<AttachmentPlayerView>()
                .Single(v => v.IsEffectivelyVisible && v.Request?.Attachment.Id == File("movie.avi").Id);
            Until(() => Player(videoView) != null, "video decoder ready", 25);
            var video = Player(videoView)!;
            var videoTemp = video.TemporaryFile;
            var image = videoView.GetVisualDescendants().OfType<Image>().Single();
            Check(image.Source != null && video.Width == 160 && video.Height == 120, "video renders actual frames with original aspect ratio");
            Until(() => video.IsPlaying && video.Position > 200, "video playback");
            Check(!audio.IsPlaying, "only one audible player at a time");
            videoView.GetVisualDescendants().OfType<MediaSeekSlider>().Single().Value = 2500;
            Until(() => video.Position > 2000, "video seek");
            Settle();
            Shot(window, Path.Combine(output, "video-player-360.png"));
            video.Seek(video.Duration - 300);
            Until(() => video.Ended, "end of video");
            Click(videoView, "↻ Повторить");
            Until(() => video.IsPlaying && video.Position < 2000, "replay from beginning");
            Console.WriteLine("PASS media: audio/voice inline, pause, video frames, seek, single playback and cleanup");

            var animated = view.GetVisualDescendants().OfType<AnimatedAttachmentImage>().Single(i => i.HasAnimation);
            Check(animated.FindAncestorOfType<MessageImagePreview>()?.Content is Border { ClipToBounds: true, CornerRadius.TopLeft: 8 },
                "GIF uses the same rounded clip as video");
            Wait(animated.Toggle());
            var first = animated.Source;
            Until(() => animated.Source != first, "GIF frame advances");
            Wait(animated.Toggle());
            Settle();
            var stopped = animated.Source;
            Settle();
            Check(!animated.IsPlaying && ReferenceEquals(stopped, animated.Source), "GIF pauses without accumulating frames");
            using (var decoder = new GifFrames(Bytes("animation.gif")))
            {
                var frame0 = decoder.Read(0);
                var frame1 = decoder.Read(1);
                using (frame0.Bitmap)
                using (frame1.Bitmap)
                    Check(Hash(frame0.Bitmap) != Hash(frame1.Bitmap), "GIF decoder composites distinct frames");
            }
            var gifBytes = Bytes("animation.gif");
            byte[] marker = [0x21, 0xf9];
            var firstControl = gifBytes.AsSpan().IndexOf(marker);
            var secondControl = firstControl + 2 + gifBytes.AsSpan(firstControl + 2).IndexOf(marker);
            var stillBytes = gifBytes[..secondControl].Concat(new byte[] { 0x3b }).ToArray();
            var still = new AnimatedAttachmentImage { AnimationBytes = stillBytes };
            Check(!still.HasAnimation, "single-frame GIF remains an ordinary image");
            Console.WriteLine("PASS GIF: real frame decoding, start/pause and bounded decoder resources");

            Click(Card("broken.mp3"), "Воспроизвести");
            var broken = Card("broken.mp3").GetVisualDescendants().OfType<AttachmentPlayerView>().Single(v => v.IsEffectivelyVisible);
            Until(() => broken.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Повторить") && b.IsVisible),
                "corrupt media error", 30);
            Check(broken.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Повторить") && b.IsVisible), "corrupt media can be retried");
            Check(AttachmentPresentation.Kind(new AttachmentDto { FileName = "a.MP3", FileType = "application/octet-stream" }) == AttachmentKind.Audio,
                "extension fallback handles generic MIME");
            Check(AttachmentPresentation.SafeName("../../bad.txt") == "bad.txt", "download suggestion strips directories");

            var liveMessage = Wait(api.SendMessage(chatId!, "Live file"));
            Wait(api.UploadImages(liveMessage, [("live.txt", "text/plain", new byte[] { 1, 2, 3 })]));
            Until(() => vm.Messages.Any(m => m.Id == liveMessage && m.FileAttachments.Count == 1), "live non-image attachment event");

            // Deletion must stop an active viewer and remove cached access immediately.
            if (!video.IsPlaying) video.Toggle();
            Until(() => video.IsPlaying, "video active before deletion");
            Wait(api.DeleteMessage(File("movie.avi").MessageId, true));
            Until(() => !System.IO.File.Exists(videoTemp), "deletion releases the inline decoder and temporary file");
            vm.SelectedChat = vm.Chats.Single(c => c.Id == input.GetProperty("other").GetString());
            Until(() => vm.Overlay == "" && !animated.IsPlaying, "chat change stops media and GIF");
            var audioTemp = audio.TemporaryFile;
            Until(() => !System.IO.File.Exists(audioTemp), "chat change releases inline audio");
            Console.WriteLine("PASS lifecycle: corrupt media, retry, live attachment, deletion, safe names and chat change cleanup");

            vm.SelectedChat = vm.Chats.Single(c => c.Id == chatId);
            Until(() => !vm.IsOpeningChat && vm.Messages.Any(m => m.Id == document.MessageId), "return to attachment chat");
            vm.Draft = "Объединённый пакет";
            vm.ReplyTo = vm.Messages.Single(m => m.Id == document.MessageId);
            var attach = view.FindControl<Button>("AttachImagesButton")!;
            attach.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var attachMenu = attach.ContextMenu!;
            Check(attachMenu.Items.OfType<MenuItem>().Any(m => Equals(m.Header, "Фото")), "photo composer remains available");
            attachMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Файлы, видео и аудио")).Command!.Execute(null);
            attachMenu.Close();
            Until(() => view.GetVisualDescendants().OfType<AttachmentComposerView>().Any(c => c.IsEffectivelyVisible), "attachment composer in shell");
            var compose = view.GetVisualDescendants().OfType<AttachmentComposerView>().Single();
            var draft = vm.AttachmentComposer!;
            IStorageFile StorageFile(string name) => (IStorageFile)Activator.CreateInstance(bclFile,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                [new FileInfo(files.Single(f => f.GetProperty("file_name").GetString() == name).GetProperty("path").GetString()!)], null)!;
            Wait(compose.ChooseFiles(() => Task.FromResult<IReadOnlyList<IStorageFile>>(
                [StorageFile("movie.avi"), StorageFile("voice.wav"), StorageFile("animation.gif"), StorageFile("report.txt")])));
            Shot(window, Path.Combine(output, "merged-composer-360.png"));
            transport.DropUploadReply = true;
            Click(compose, "Отправить");
            Until(() => !draft.Sending && compose.FindControl<TextBlock>("ErrorLabel")!.IsVisible,
                "lost upload response offers retry", 35);
            var committed = Wait(api.GetMessages(chatId!)).Single(m => m.Text == "Объединённый пакет");
            Check(committed.Attachments?.Count == 4 && committed.ReplyToId == document.MessageId, "mixed batch and reply reached server");
            vm.SelectedChat = vm.Chats.Single(c => c.Id == input.GetProperty("other").GetString());
            Check(vm.AttachmentComposer == null && vm.Overlay == "", "chat change closes attachment composer");
            vm.SelectedChat = vm.Chats.Single(c => c.Id == chatId);
            Until(() => !vm.IsOpeningChat, "return for attachment retry");
            vm.OpenAttachmentComposerCommand.Execute(null);
            Check(ReferenceEquals(draft, vm.AttachmentComposer) && draft.Files.Count == 4, "pending batch survives chat change");
            compose = view.GetVisualDescendants().OfType<AttachmentComposerView>().Single();
            Click(compose, "Повторить");
            Until(() => vm.Overlay == "" && vm.Messages.Any(m => m.Id == committed.Id && m.Attachments.Count == 4),
                "send refreshes the message viewer", 35);
            Check(Wait(api.GetMessages(chatId!)).Count(m => m.Text == "Объединённый пакет") == 1, "retry after reopening creates no duplicate");
            Check(vm.Draft == "" && vm.ReplyTo == null, "successful attachment send clears original draft and reply");
            var mixed = vm.Messages.Single(m => m.Id == committed.Id);
            Check(mixed.FileAttachments.Count == 3 && mixed.Images.Count == 1, "composer and viewer agree on mixed attachments");
            Settle();
            view.FindControl<ListBox>("Log")!.ScrollIntoView(mixed);
            Settle();
            var mixedCard = view.GetVisualDescendants().OfType<AttachmentCard>().First(c => c.DataContext is AttachmentDto f && f.MessageId == mixed.Id);
            view.OpenMessageMenu(mixedCard, mixed);
            messageMenu = (ContextMenu)typeof(ShellView).GetProperty("ActiveMessageMenu", Private)!.GetValue(view)!;
            Check(messageMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Сохранить вложение")).Items.Count == 4,
                "message menu can save every file from the mixed batch");
            messageMenu.Close();
            Shot(window, Path.Combine(output, "merged-message-360.png"));
            Console.WriteLine("PASS merged composer: paperclip, mixed files, reply, lost response, chat change, retry without duplicates, viewer and save menu");
        }
        finally
        {
            typeof(ShellViewModel).GetMethod("ReleaseResources", Private)!.Invoke(vm, null);
            window.Close();
            Settle();
        }
    }

    static Window? _window;
    static void Pump()
    {
        using var pulse = new CancellationTokenSource(10);
        Dispatcher.UIThread.MainLoop(pulse.Token);
        _window?.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }
    static void Until(Func<bool> condition, string label, int seconds = 12)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition() && elapsed.Elapsed.TotalSeconds < seconds) { Pump(); Thread.Sleep(5); }
        Pump();
        if (!condition()) throw new Exception("Timeout: " + label);
    }
    static T Wait<T>(Task<T> task) { Until(() => task.IsCompleted, "async operation", 35); return task.GetAwaiter().GetResult(); }
    static void Wait(Task task) { Until(() => task.IsCompleted, "async operation", 35); task.GetAwaiter().GetResult(); }
    static void Settle() { for (var i = 0; i < 40; i++) { Pump(); Thread.Sleep(5); } }
    static void Check(bool condition, string label) { if (!condition) throw new Exception(label); }
    static void ExpectFailure(Action action, string label)
    {
        try { action(); } catch (Exception) { return; }
        throw new Exception("Expected failure: " + label);
    }
    static void SetPath(string type, string property, string value) => typeof(App).Assembly.GetType("MessengerDesktop." + type)!
        .GetProperty(property, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(null, value);
    static AttachmentPlayback? Player(AttachmentPlayerView view) => (AttachmentPlayback?)typeof(AttachmentPlayerView).GetField("_player", Private)!.GetValue(view);
    static void Click(Control root, string content)
    {
        var action = content.Replace("▶ ", "").Replace("Ⅱ ", "").Replace("↻ ", "");
        bool Matches(Button button) => button.IsEffectivelyVisible &&
            (Equals(button.Content, content) || Avalonia.Automation.AutomationProperties.GetName(button) == action);
        Until(() => root.GetVisualDescendants().OfType<Button>().Any(Matches),
            "button " + content + "; available: " + string.Join(",", root.GetVisualDescendants().OfType<Button>().Select(b => b.Content)));
        root.GetVisualDescendants().OfType<Button>().First(Matches)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    static void Shot(Window window, string path)
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height), new Vector(96, 96));
        bitmap.Render(window); bitmap.Save(path);
    }
    static string Hash(Bitmap bitmap)
    {
        using var data = new MemoryStream(); bitmap.Save(data);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data.ToArray()));
    }
}

sealed class SwitchableTransport : HttpMessageHandler
{
    readonly HttpMessageInvoker _http = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
    public bool Offline;
    public bool DropUploadReply;
    public long? Missing, Block;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.Contains("/attachments/"))
        {
            var id = long.Parse(path.Split('/').Last());
            if (id == Block) await Task.Delay(Timeout.Infinite, ct);
            if (Offline) throw new HttpRequestException("offline fixture");
            if (id == Missing) return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        }
        var response = await _http.SendAsync(request, ct);
        if (DropUploadReply && request.Method == HttpMethod.Post && path.EndsWith("/attachments") && response.IsSuccessStatusCode)
        {
            DropUploadReply = false;
            response.Dispose();
            throw new HttpRequestException("Lost upload response fixture");
        }
        return response;
    }
    protected override void Dispose(bool disposing) { if (disposing) _http.Dispose(); base.Dispose(disposing); }
}

using System.Diagnostics;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dapper;
using Messenger.Api.Infrastructure;
using Messenger.Api.Search;
using MessengerDesktop;
using MessengerDesktop.Views;
using Microsoft.Data.Sqlite;

internal static class Program
{
    static Window? _window;
    static bool _avaloniaReady;
    [STAThread]
    static int Main(string[] args)
    {
        try { Run(args); return 0; }
        catch (Exception ex) { Console.WriteLine("FAIL " + ex.ToString().Replace(Environment.NewLine, " | ")); return 1; }
    }
    static void Run(string[] args)
    {
        var output = Path.GetFullPath(args[1]); Directory.CreateDirectory(output);
        var folder = Directory.CreateTempSubdirectory("messenger-search-check-").FullName;
        try
        {
            Isolate(folder);
            if (args.Length > 2) { Real(args[0], folder, args[2]); return; }
            using var fixture = new EmbeddingsFixture();
            using var host = new BackendHost(args[0], folder, fixture.Url);
            Wait(host.Start(false));
            using var owner = User(host.Base, "owner");
            using var peer = User(host.Base, "peer");
            using var outsider = User(host.Base, "outsider");
            var peerId = Wait(peer.GetMe()).Id;
            var chat = Wait(owner.CreateGroup("Поиск по смыслу", [peerId]));
            var other = Wait(owner.CreateGroup("Другой чат", [peerId]));
            var target = Wait(owner.SendMessage(chat, "Дедлайн курсовой — пятница, 18:00."));
            var exact = Wait(owner.SendMessage(chat, "Номер заявки AB-123, документ готов."));
            Wait(owner.SendMessage(other, "Дедлайн курсовой в другом чате."));
            Error(() => Wait(peer.SearchMessages(chat, "когда сдать")), 503, "disabled search is explicit");
            host.Stop(); Wait(host.Start());
            Indexed(host, target, exact);
            var found = Wait(peer.SearchMessages(chat, "Когда сдать курсовую?"));
            Check(found.Items.Count == 1 && found.Items[0].MessageId == target && !found.Indexing, "semantic search is scoped to one chat and backfills old messages");
            var historyTarget = Wait(peer.GetMessages(chat)).Single(m => m.Id == target);
            Check(DateTimeOffset.Parse(found.Items[0].SentAt) == DateTimeOffset.Parse(historyTarget.SentAt!),
                "search timestamps use the same UTC offset as message history");
            Check(Wait(peer.SearchMessages(chat, "AB-123")).Items[0].MessageId == exact, "exact identifiers receive a ranking boost");
            Error(() => Wait(outsider.SearchMessages(chat, "курсовая")), 404, "nonmember gets not found");
            Error(() => Wait(outsider.SearchMessages(new string('a', 48), "курсовая")), 404, "missing chat gets the same response");
            Error(() => Wait(peer.SearchMessages(chat, "x")), 400, "query limits enforced");
            Error(() => Wait(peer.GetMessageContext(other, target)), 404, "context cannot cross chat boundaries");
            Wait(owner.DeleteMessage(target, false));
            Check(Wait(owner.SearchMessages(chat, "сдать курсовую")).Items.Count == 0 &&
                Wait(peer.SearchMessages(chat, "сдать курсовую")).Items.Any(h => h.MessageId == target), "hide is personal and cannot leak through search");
            Error(() => Wait(owner.GetMessageContext(chat, target)), 404, "hidden target cannot be opened through context");

            fixture.PassageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.PassageEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var racing = Wait(owner.SendMessage(chat, "Встреча в понедельник."));
            Wait(fixture.PassageEntered.Task);
            Wait(owner.EditMessage(racing, "Новый дедлайн курсовой — среда."));
            fixture.PassageGate.SetResult(); fixture.PassageGate = null;
            Indexed(host, racing);
            Check(Wait(peer.SearchMessages(chat, "Когда сдать курсовую?")).Items.Any(h => h.MessageId == racing), "late inference cannot overwrite a newer edit");
            Check(!Wait(peer.SearchMessages(chat, "Встреча в понедельник")).Items.Any(h => h.MessageId == racing), "old text disappears after edit");
            Wait(owner.DeleteMessage(racing, true));
            Check(!Wait(peer.SearchMessages(chat, "Когда сдать курсовую?")).Items.Any(h => h.MessageId == racing), "delete for everyone invalidates the index immediately");

            fixture.PassageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.PassageEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var deletedInFlight = Wait(owner.SendMessage(chat, "Дедлайн удалён во время вычисления."));
            Wait(fixture.PassageEntered.Task);
            Wait(owner.DeleteMessage(deletedInFlight, true));
            fixture.PassageGate.SetResult(); fixture.PassageGate = null;
            Check(Scalar(host, "SELECT COUNT(*) FROM message_search_jobs WHERE message_id=$id", deletedInFlight) == 0,
                "deleting a message cancels its durable job");
            Check(!Wait(peer.SearchMessages(chat, "Когда сдать курсовую?")).Items.Any(h => h.MessageId == deletedInFlight),
                "in-flight inference cannot resurrect deleted content");

            fixture.QueryDelay = 800;
            var revokedSearch = peer.SearchMessages(chat, "курсовая");
            Wait(owner.RemoveMember(chat, peerId));
            Error(() => Wait(revokedSearch), 404, "membership is checked again after inference");
            fixture.QueryDelay = 0;
            Wait(owner.AddMember(chat, peerId));

            fixture.Fail = true;
            var pending = Wait(owner.SendMessage(chat, "Встреча для проверки перезапуска."));
            Check(Scalar(host, "SELECT COUNT(*) FROM message_search_jobs WHERE message_id=$id", pending) == 1, "message send commits a durable job even when inference fails");
            Error(() => Wait(peer.SearchMessages(chat, "встреча")), 503, "model outage is not reported as no results");
            host.Stop(); fixture.Fail = false; Wait(host.Start()); Indexed(host, pending);
            fixture.BadVector = true;
            Error(() => Wait(peer.SearchMessages(chat, "курсовая")), 503, "malformed vectors are rejected");
            fixture.BadVector = false;
            host.Stop(); fixture.Model = host.Model = "test-model-revision-2"; Wait(host.Start()); Indexed(host, target, exact, pending);
            Check(Scalar(host, "SELECT COUNT(*) FROM message_search_vectors WHERE model <> 'test-model-revision-2'") == 0,
                "changing model rebuilds vectors instead of mixing embedding spaces");
            Console.WriteLine("PASS backend search: backfill, isolation, exact matching, hidden/deleted messages, edit race, durable restart, outage and model version");

            for (var i = 0; i < 125; i++) Wait(owner.SendMessage(chat, "Сообщение для истории " + i));
            Indexed(host, pending);
            Ui(owner, peer, fixture, host, chat, other, target, folder, output);
            Bench(owner, host, peerId, 1000);
            Bench(owner, host, peerId, 10000);
            using (var db = Open(host))
            {
                var vectors = db.Query<string>("SELECT vector FROM message_search_vectors LIMIT 10");
                foreach (var vector in vectors) Check(!vector.Contains("1.0") && !vector.Contains("курсов"), "vector is encrypted");
            }
            host.Stop();
            SqliteConnection.ClearAllPools();
            Check(!Encoding.UTF8.GetString(File.ReadAllBytes(host.Database)).Contains("Дедлайн курсовой"), "search does not persist plaintext messages");
            Console.WriteLine("PASS search storage: encrypted derived vectors, no plaintext message index");
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(folder, true); }
    }

    static void Real(string dll, string folder, string url)
    {
        using var host = new BackendHost(dll, folder, url);
        Wait(host.Start());
        using var client = User(host.Base, "realmodel");
        var chat = Wait(client.CreateGroup("Настоящая модель", []));
        var target = Wait(client.SendMessage(chat, "Дедлайн курсового проекта — в пятницу до 18:00."));
        Wait(client.SendMessage(chat, "В настройках вывода звука выбери наушники вместо монитора."));
        Wait(client.SendMessage(chat, "Едешь на автобусе 37 до остановки Студенческая, затем пешком."));
        Wait(client.SendMessage(chat, "Возьми в магазине картошку, курицу и помидоры."));
        Indexed(host, target);
        var elapsed = Stopwatch.StartNew();
        var result = Wait(client.SearchMessages(chat, "Когда нужно сдать курсовую работу?"));
        Check(result.Items.Take(5).Any(h => h.MessageId == target), "real Russian semantic search");
        var context = Wait(client.GetMessageContext(chat, target));
        Check(context.Messages.Any(m => m.Id == target), "real model result opens the real API context");
        Console.WriteLine($"PASS real ONNX model: Russian query → indexed message → context, {elapsed.ElapsedMilliseconds} ms");
    }

    static void Ui(MessengerClient owner, MessengerClient peer, EmbeddingsFixture fixture, BackendHost host,
        string chat, string other, string target, string folder, string output)
    {
        Preview.Server = host.Base; Preview.OutDir = folder;
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .WithInterFont().SetupWithoutStarting();
        _avaloniaReady = true;
        _window = new Window { Width = 1180, Height = 780 };
        // The VM owns its API; keep the original peer client for API checks.
        var contextTransport = new DelayedContextTransport();
        var api = new MessengerClient(host.Base, handler: contextTransport);
        Wait(api.Login("peer", "temporary-password"));
        var vm = new ShellViewModel(new Navigator(_window), api, Wait(api.GetMe()));
        var view = new ShellView { DataContext = vm }; _window.Content = view; _window.Show();
        try
        {
            Until(() => vm.Chats.Count == 2, "UI chats");
            vm.SelectedChat = vm.Chats.Single(c => c.Id == chat);
            Until(() => !vm.IsOpeningChat && vm.Messages.Count >= 50 && vm.Status == "онлайн", "UI history and connection");
            Check(vm.Messages.All(m => m.Id != target), "search target is outside loaded history");
            vm.OpenMessageSearchCommand.Execute(null);
            vm.MessageSearchQuery = "Когда сдать курсовую?";
            Until(() => !vm.MessageSearchBusy && vm.MessageSearchResults.Any(h => h.MessageId == target), "semantic UI results");
            foreach (var dark in new[] { false, true })
            {
                MessengerDesktop.Appearance.ThemeSettings.Apply(MessengerDesktop.Appearance.ThemeSettings.Presets.First(p => p.Dark == dark));
                foreach (var width in new[] { 1180, 360 })
                {
                    _window.Width = width; Settle();
                    using var image = new RenderTargetBitmap(new PixelSize(width, 780), new Vector(96, 96));
                    image.Render(_window); image.Save(Path.Combine(output, $"search-{width}-{dark}.png"));
                }
            }
            contextTransport.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            contextTransport.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelledNavigation = vm.OpenMessageSearchResultCommand.ExecuteAsync(vm.MessageSearchResults.Single(h => h.MessageId == target));
            Wait(contextTransport.Entered.Task);
            vm.MessageSearchQuery = "AB-123";
            Wait(cancelledNavigation);
            contextTransport.Gate.SetResult(); contextTransport.Gate = null;
            Check(!vm.IsViewingSearchContext && vm.Overlay == ShellViewModel.MessageSearchOverlay,
                "new query cancels navigation to a stale result");
            Until(() => !vm.MessageSearchBusy, "replacement query");
            vm.MessageSearchQuery = "Когда сдать курсовую?";
            Until(() => !vm.MessageSearchBusy && vm.MessageSearchResults.Any(h => h.MessageId == target), "query after cancelled navigation");
            Wait(vm.OpenMessageSearchResultCommand.ExecuteAsync(vm.MessageSearchResults.Single(h => h.MessageId == target)));
            Until(() => vm.IsViewingSearchContext && vm.SelectedMessage?.Id == target, "bounded context and highlight");
            Check(vm.Messages.Count <= 50 && vm.Overlay == "", "opening search result does not crawl the entire chat");
            var latest = Wait(owner.SendMessage(chat, "Новое сообщение во время просмотра фрагмента."));
            Until(() => vm.Chats.Single(c => c.Id == chat).LastMessageId == latest, "live message while in context");
            Check(vm.Messages.All(m => m.Id != latest), "context does not mix disjoint history ranges");
            Wait(vm.ReturnToLatestMessagesCommand.ExecuteAsync(null));
            Check(!vm.IsViewingSearchContext && vm.Messages.Any(m => m.Id == latest), "return to latest restores the live timeline");
            vm.OpenMessageSearchCommand.Execute(null);
            fixture.PassageGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.PassageEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Wait(owner.SendMessage(chat, "Курсовая ещё индексируется."));
            Wait(fixture.PassageEntered.Task);
            vm.RetryMessageSearchCommand.Execute(null);
            Until(() => !vm.MessageSearchBusy && vm.MessageSearchStatus.Contains("индексируется"), "partial index is explicit in UI");
            fixture.PassageGate.SetResult(); fixture.PassageGate = null;
            Indexed(host, target);
            fixture.Fail = true; vm.MessageSearchQuery = "проверка ошибки";
            Until(() => !vm.MessageSearchBusy, "UI model error");
            Check(vm.MessageSearchStatus.Contains("недоступен"), "UI distinguishes model failure from empty results");
            fixture.Fail = false;
            fixture.QueryDelay = 1200;
            vm.MessageSearchQuery = "встреча";
            Settle(); vm.SelectedChat = vm.Chats.Single(c => c.Id == other);
            Settle(); Settle();
            Check(vm.Overlay == "" && vm.MessageSearchResults.Count == 0, "chat change cancels stale search results");
            fixture.QueryDelay = 0;
            Console.WriteLine("PASS desktop search: Russian results, 360/1180 light/dark, context jump, live messages, return to latest, failures and cancellation");
        }
        finally { vm.ReleaseResources(); _window.Close(); Settle(); _window = null; }
    }

    static void Bench(MessengerClient owner, BackendHost host, string peerId, int count)
    {
        var chat = Wait(owner.CreateGroup("Bench " + count, [peerId]));
        Environment.SetEnvironmentVariable("MESSENGER_KEY", host.Key);
        var cipher = new SecretCipher();
        var vector = cipher.Seal(Convert.ToBase64String(System.Runtime.InteropServices.MemoryMarshal.AsBytes(EmbeddingsFixture.Vector("курсовая").AsSpan())));
        var me = Wait(owner.GetMe()).Id;
        using (var db = Open(host))
        using (var tx = db.BeginTransaction())
        {
            for (var i = 1; i <= count; i++)
            {
                var id = chat + "." + Guid.NewGuid().ToString("N");
                var text = cipher.Seal("Дедлайн курсовой " + i);
                db.Execute("INSERT INTO messages(id,chat_id,sender_id,text,sequence) VALUES(@id,@chat,@me,@text,@i)", new { id, chat, me, text, i }, tx);
                db.Execute("INSERT INTO message_search_vectors(message_id,part,model,source_hash,vector) VALUES(@id,0,@model,@hash,@vector)",
                    new { id, model = host.Model, hash = SearchRepository.Hash(text), vector }, tx);
                db.Execute("DELETE FROM message_search_jobs WHERE message_id=@id", new { id }, tx);
            }
            tx.Commit();
        }
        var elapsed = Stopwatch.StartNew();
        var result = Wait(owner.SearchMessages(chat, "Когда сдать курсовую?"));
        Check(result.Items.Count == 20 && !result.Indexing, "benchmark results " + count);
        Console.WriteLine($"PASS search performance: {count} encrypted messages, {elapsed.ElapsedMilliseconds} ms");
    }

    static MessengerClient User(string url, string name)
    {
        var client = new MessengerClient(url);
        Wait(client.Register(name, "temporary-password")); Wait(client.Login(name, "temporary-password")); return client;
    }
    static SqliteConnection Open(BackendHost host)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = host.Database, Pooling = false, DefaultTimeout = 20 }.ToString());
        db.Open(); return db;
    }
    static long Scalar(BackendHost host, string sql, string? id = null)
    {
        using var db = Open(host); return db.ExecuteScalar<long>(sql, new { id });
    }
    static void Indexed(BackendHost host, params string[] ids)
    {
        try { Until(() => ids.All(id => Scalar(host, "SELECT COUNT(*) FROM message_search_vectors WHERE message_id=$id", id) > 0) &&
            Scalar(host, "SELECT COUNT(*) FROM message_search_jobs") == 0, "background index", 45); }
        catch (Exception ex) { throw new Exception(ex.Message + "; " + host.Diagnostics); }
    }
    static void Check(bool value, string label) { if (!value) throw new Exception(label); }
    static void Error(Action action, int status, string label)
    {
        try { action(); } catch (ApiException ex) when (ex.Status == status) { return; }
        throw new Exception(label);
    }
    static void Pump()
    {
        if (!_avaloniaReady) return;
        using var pulse = new CancellationTokenSource(10); Dispatcher.UIThread.MainLoop(pulse.Token);
        _window?.UpdateLayout(); Dispatcher.UIThread.RunJobs();
    }
    static void Until(Func<bool> done, string label, int seconds = 20)
    {
        var elapsed = Stopwatch.StartNew();
        while (!done() && elapsed.Elapsed.TotalSeconds < seconds) { Pump(); Thread.Sleep(10); }
        if (!done()) throw new Exception("Timeout: " + label);
    }
    static void Wait(Task task) { Until(() => task.IsCompleted, "async operation", 45); task.GetAwaiter().GetResult(); }
    static T Wait<T>(Task<T> task) { Until(() => task.IsCompleted, "async operation", 45); return task.GetAwaiter().GetResult(); }
    static void Settle() { for (var i = 0; i < 35; i++) { Pump(); Thread.Sleep(10); } }
    static void Isolate(string folder)
    {
        void Set(string type, string property, string value) => typeof(App).Assembly.GetType("MessengerDesktop." + type)!
            .GetProperty(property, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(null, value);
        Set("ServerTrustStore", "TestFilePath", Path.Combine(folder, "trust.json"));
        Set("AccountStore", "FilePath", Path.Combine(folder, "accounts.json"));
        Set("LocalHistoryStore", "DirectoryPath", Path.Combine(folder, "history"));
        Set("LocalPinStore", "DirectoryPath", Path.Combine(folder, "pins"));
        Set("Appearance.ThemeSettings", "FilePath", Path.Combine(folder, "theme.json"));
        Set("Settings.AppPreferences", "FilePath", Path.Combine(folder, "preferences.json"));
        Set("Appearance.WallpaperSettings", "DirectoryPath", Path.Combine(folder, "wallpapers"));
    }
}

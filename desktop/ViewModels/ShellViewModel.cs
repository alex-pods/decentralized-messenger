using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Net.Http;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MessengerDesktop;

/// <summary>
/// Оболочка чата. Логика разнесена по partial-файлам:
/// Chats / Messages / Members / Profile — чтобы можно было править домены параллельно.
/// </summary>
public partial class ShellViewModel : ObservableObject
{
    private readonly Navigator _nav;
    private readonly MessengerClient _api;
    private readonly LiveConnection _live;
    private readonly Local.LocalStore _localStore;
    private readonly Local.AttachmentCache _attachmentCache;
    private readonly Dictionary<string, string> _names = new();
    private readonly object _avatarLoadsGate = new();
    private readonly Dictionary<string, Task<byte[]?>> _avatarLoads = new();
    private readonly ConcurrentDictionary<string, int> _avatarVersions = new();
    private ProfileDto _me;
    private string _myRole = "";
    private readonly List<PinItem> _pins = new();
    private int _pinIndex;
    private int _pinJump;
    private long _pinSyncQuietUntil;
    private int _historyFetch;
    private int _openGen;
    private bool _suppress;
    private bool _closed;

    public event Action? ScrollToEnd;

    public ObservableCollection<ChatItem> Chats { get; } = new();
    public ObservableCollection<MessageItem> Messages { get; } = new();
    public ObservableCollection<UserCardDto> SearchResults { get; } = new();
    public ObservableCollection<UserCardDto> GroupDraft { get; } = new();
    public ObservableCollection<MemberRow> Members { get; } = new();

    [ObservableProperty] private string _header;
    [ObservableProperty] private string _status = "подключение…";
    [ObservableProperty] private string? _error;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendDraft))]
    private bool _busy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendDraft))]
    [NotifyPropertyChangedFor(nameof(DraftLengthHint))]
    [NotifyPropertyChangedFor(nameof(HasDraftLengthHint))]
    private string _draft = "";
    [ObservableProperty] private bool _searching;
    [ObservableProperty] private string _searchHint = "";
    private int _searchGeneration;
    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateGroupCommand))]
    private string _groupTitle = "";
    [ObservableProperty] private string _displayName = "";
    [ObservableProperty] private string _bio = "";
    [ObservableProperty] private bool _allowTagSearch = true;
    private Bitmap? _avatar;
    public Bitmap? Avatar
    {
        get => _avatar;
        set
        {
            var previous = _avatar;
            if (!SetProperty(ref _avatar, value)) return;
            previous?.Dispose();
            OnPropertyChanged(nameof(HasAvatar));
        }
    }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOlderTimeline))] private bool _hasMore;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGroup))]
    [NotifyPropertyChangedFor(nameof(HasChat))]
    [NotifyPropertyChangedFor(nameof(CanSendDraft))]
    [NotifyPropertyChangedFor(nameof(ChatTitle))]
    [NotifyPropertyChangedFor(nameof(WorkspaceTitle))]
    [NotifyPropertyChangedFor(nameof(CanManagePins))]
    [NotifyPropertyChangedFor(nameof(CanPin))]
    private ChatItem? _selectedChat;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    [NotifyPropertyChangedFor(nameof(CanForward))]
    [NotifyPropertyChangedFor(nameof(CanDeleteEveryone))]
    [NotifyPropertyChangedFor(nameof(CanPin))]
    [NotifyPropertyChangedFor(nameof(SelectedIsPinned))]
    [NotifyPropertyChangedFor(nameof(PinActionLabel))]
    [NotifyPropertyChangedFor(nameof(HasMessageActions))]
    [NotifyPropertyChangedFor(nameof(SelectionHint))]
    private MessageItem? _selectedMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ComposeHint))]
    [NotifyPropertyChangedFor(nameof(ComposeDetail))]
    [NotifyPropertyChangedFor(nameof(HasComposeHint))]
    private MessageItem? _replyTo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ComposeHint))]
    [NotifyPropertyChangedFor(nameof(ComposeDetail))]
    [NotifyPropertyChangedFor(nameof(HasComposeHint))]
    private MessageItem? _editing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayTitle))]
    [NotifyPropertyChangedFor(nameof(OverlayOpen))]
    [NotifyPropertyChangedFor(nameof(IsOpeningDirectChat))]
    [NotifyPropertyChangedFor(nameof(HasDedicatedOverlayLayout))]
    private string _overlay = "";

    [ObservableProperty] private MessageItem? _forwardSource;

    partial void OnOverlayChanged(string value)
    {
        if (value != "images") ClearImagePreviews();
        ForwardSource = value == "forward" && CanForward ? SelectedMessage : null;
    }

    [ObservableProperty] private bool _showMoreReactions;
    public IReadOnlyList<string> QuickReactions => ReactionCatalog.Main;
    public IReadOnlyList<string> MoreReactions => ReactionCatalog.More;

    public bool IsGroup => SelectedChat?.Type == "group";
    public bool HasChat => SelectedChat != null;
    public string DraftLengthHint => HasDraftLengthHint ? $"{Draft.Trim().Length} / 4096 символов" : "";
    public bool HasDraftLengthHint => Draft.Trim().Length > 3800;
    public bool CanSendDraft => HasChat && !Busy && !AntispamRequired && !string.IsNullOrWhiteSpace(Draft) && Draft.Trim().Length <= 4096;
    public bool HasAvatar => Avatar is not null;
    public string CurrentUserId => _me.Id;
    internal MessengerClient ThemeApi => _api;
    public string ChatTitle => SelectedChat?.Title ?? "";
    public bool OverlayOpen => Overlay.Length > 0;
    public bool IsOpeningDirectChat => Overlay == "direct";
    public bool HasDedicatedOverlayLayout => Overlay == "forward";
    public string OverlayTitle => Overlay switch
    {
        "direct" => "Новый личный чат",
        "group" => "Новая группа",
        "forward" => "Переслать сообщение",
        "images" => "Картинки в сообщении",
        _ => ""
    };
    public bool HasMessageActions => SelectedMessage != null;
    public bool CanEdit => SelectedMessage is { Mine: true, IsDeleted: false, IsForwarded: false };
    public bool CanForward => SelectedMessage is { IsDeleted: false };
    public bool CanDeleteEveryone =>
        SelectedMessage is { IsDeleted: false } && (SelectedMessage.Mine || _myRole is "owner" or "admin");
    public bool CanManagePins => HasChat && (!IsGroup || _myRole is "owner" or "admin");
    public bool CanPin => CanManagePins && SelectedMessage is { IsDeleted: false };
    public bool SelectedIsPinned => SelectedMessage != null && _pins.Any(p => p.MessageId == SelectedMessage.Id);
    public string PinActionLabel => SelectedIsPinned ? "Открепить у всех" : "Закрепить для всех";
    public string UserTag => "@" + _me.Tag;
    public string ServerLabel => _api.ServerBase;
    PinListItem? ShownPin => _stripPins.Count == 0 ? null : _stripPins[Math.Clamp(_pinIndex, 0, _stripPins.Count - 1)];
    public bool HasPins => ShownPin != null;
    public string PinText => ShownPin is { } pin ? MessageMapper.Trim(pin.Text, 120) : "";
    public string PinScope => "Закреплено для всех";
    public string SelectionHint => SelectedMessage is null ? "" : "Выбрано сообщение";

    public event Action<MessageItem>? ScrollToMessage;
    public bool HasComposeHint => ComposeHint != null;
    public string? ComposeHint => Editing != null
        ? "Редактирование сообщения"
        : ReplyTo?.SenderName;
    public string? ComposeDetail => ReplyTo is { } original && Editing == null ? MessageMapper.Trim(original.Text, 100) : null;

    public ShellViewModel(Navigator nav, MessengerClient api, ProfileDto me, string? legacyServerAddress = null)
    {
        Messages.CollectionChanged += (_, _) => ScheduleTimelineUpdate();
        _nav = nav;
        _api = api;
        _localStore = CreateLocalStore(api, me);
        _attachmentCache = new Local.AttachmentCache(new Local.LocalStoreKey(_api.ServerFingerprint ?? throw new InvalidOperationException("Missing fingerprint."), me.Id));
        _api.AntispamChanged += OnAntispamChanged;
        AntispamRequired = _api.AntispamBlocked;
        _ = _api.DiscoverAntispam();
        _me = me;
        _names[me.Id] = me.DisplayName;
        Header = $"{me.DisplayName}  @{me.Tag}";
        DisplayName = me.DisplayName;
        Bio = me.Bio ?? "";
        AllowTagSearch = me.AllowTagSearch;
        _ = LoadAvatar(me.Id, bytes => Avatar = CreateAvatar(bytes));
        _live = new LiveConnection(api);
        _live.Event += e => Dispatcher.UIThread.Post(() => Apply(e));
        _live.State += s => Dispatcher.UIThread.Post(() => Status = s);
        _live.IdentityRejected += warning => Dispatcher.UIThread.Post(() => Error = warning);
        _live.SessionRevoked += () => Dispatcher.UIThread.Post(() => ForceLogout("Сессия завершена. Войдите снова."));
        _live.Reconnected += () => Dispatcher.UIThread.Post(() =>
        {
            _ = CatchUpAfterReconnect();
            _ = ReloadChats();
            _ = LoadGroupActivity(SelectedChat);
        });
        _ = _live.RunAsync();
        _ = ReloadChats();
    }

    static Local.LocalStore CreateLocalStore(MessengerClient api, ProfileDto me)
    {
        var fingerprint = api.ServerFingerprint ?? throw new InvalidOperationException("Server fingerprint is required before creating local store.");
        return new Local.LocalStore(new Local.LocalStoreKey(fingerprint, me.Id));
    }

    [RelayCommand] void CloseOverlay()
    {
        ++_searchGeneration;
        Searching = false;
        Overlay = "";
        Error = null;
    }
    [RelayCommand] void DismissError() => Error = null;

    [RelayCommand]
    async Task Logout()
    {
        try { await _api.Logout(); } catch { /* локальную сессию забываем в любом случае */ }
        ClearLocalStore();
        ForceLogout(null);
    }

    void ForceLogout(string? error)
    {
        if (_closed) return;
        _closed = true;
        ClearImagePreviews();
        _live.Dispose();
        _localStore.Dispose();
        _attachmentCache.Dispose();
        _api.AntispamChanged -= OnAntispamChanged;
        _api.Dispose();
        DisposeItems(Chats);
        DisposeItems(SearchResults, GroupDraft);
        DisposeItems(GroupDraft, SearchResults);
        DisposeItems(Members);
        Avatar = null;
        SetDraftAvatar(null);
        SessionStore.Clear();
        _nav.Go(new LoginViewModel(_nav, _api.ServerBase, error));
    }

    void ClearLocalStore()
    {
        try
        {
            var key = new Local.LocalStoreKey(_api.ServerFingerprint ?? "", _me.Id);
            var dbPath = Local.LocalStore.DbPath(key);
            if (File.Exists(dbPath)) File.Delete(dbPath);
            _attachmentCache.Clear();
        }
        catch { /* явный logout не должен падеть из-за очистки кэша */ }
    }

    void ResetSearch()
    {
        ++_searchGeneration;
        Searching = false;
        SearchHint = "";
        Error = null;
        SearchQuery = "";
        DisposeItems(SearchResults, GroupDraft);
    }

    string NameOf(string id) => id == _me.Id ? "Вы" : _names.TryGetValue(id, out var n) ? n : "#" + id;

    void RequestScroll() => Dispatcher.UIThread.Post(() => ScrollToEnd?.Invoke());

    static Task Ui(Action action) => Dispatcher.UIThread.InvokeAsync(action).GetTask();

    async Task LoadAvatar(string userId, Action<byte[]?> apply)
    {
        var version = _avatarVersions.GetOrAdd(userId, 0);
        try
        {
            var bytes = await GetAvatarBytes(userId);
            await Ui(() =>
            {
                if (!_closed && _avatarVersions.GetOrAdd(userId, 0) == version)
                    apply(bytes);
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or ApiException or TaskCanceledException
                                   or IOException or ArgumentException or InvalidOperationException)
        {
            // Avatar reads are optional; keep the initials visible when a background request fails.
        }
    }

    Task<byte[]?> GetAvatarBytes(string userId)
    {
        lock (_avatarLoadsGate)
        {
            if (_avatarLoads.TryGetValue(userId, out var existing)) return existing;
            var load = _api.GetAvatar(userId);
            _avatarLoads[userId] = load;
            _ = load.ContinueWith(completed =>
            {
                lock (_avatarLoadsGate)
                {
                    if (_avatarLoads.TryGetValue(userId, out var current) && ReferenceEquals(current, load))
                        _avatarLoads.Remove(userId);
                }
                _ = completed.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return load;
        }
    }

    void RefreshAvatar(string userId, byte[]? bytes)
    {
        foreach (var chat in Chats.Where(c => c.AvatarUserId == userId)) chat.Avatar = CreateAvatar(bytes);
        foreach (var user in SearchResults.Concat(GroupDraft).Where(u => u.Id == userId)) user.Avatar = CreateAvatar(bytes);
        foreach (var member in Members.Where(m => m.Id == userId)) member.Avatar = CreateAvatar(bytes);
        if (userId == _me.Id) Avatar = CreateAvatar(bytes);
    }

    void InvalidateAvatar(string userId)
    {
        _avatarVersions.AddOrUpdate(userId, 1, (_, version) => version + 1);
        lock (_avatarLoadsGate) _avatarLoads.Remove(userId);
    }

    static Bitmap? CreateAvatar(byte[]? bytes)
    {
        if (bytes is null) return null;
        using var stream = new MemoryStream(bytes);
        return Bitmap.DecodeToWidth(stream, 160);
    }

    static void DisposeItems<T>(ObservableCollection<T> items, params IEnumerable<T>[] survivors)
    {
        var oldItems = items.ToArray();
        items.Clear();
        foreach (var item in oldItems)
            if (!survivors.Any(collection => collection.Contains(item)) && item is IDisposable disposable)
                disposable.Dispose();
    }

    static void DisposeRemoved<T>(ObservableCollection<T> items, T item, params IEnumerable<T>[] survivors)
    {
        items.Remove(item);
        if (!survivors.Any(collection => collection.Contains(item)) && item is IDisposable disposable)
            disposable.Dispose();
    }

    string Friendly(Exception ex) => LoginViewModel.Friendly(ex);
}

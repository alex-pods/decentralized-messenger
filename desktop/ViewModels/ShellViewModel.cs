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
    private readonly AccountManager _accounts;
    private readonly MessengerClient _api;
    private readonly LiveConnection _live;
    private readonly Action _sessionRevokedHandler;
    private readonly Dictionary<string, string> _names = new();
    private readonly object _avatarLoadsGate = new();
    private readonly Dictionary<string, Task<byte[]?>> _avatarLoads = new();
    private readonly ConcurrentDictionary<string, int> _avatarVersions = new();
    private readonly Dictionary<string, Bitmap?> _senderAvatars = new();
    private readonly HashSet<string> _senderAvatarPending = new();
    private ProfileDto _me;
    private string _myRole = "";
    private readonly List<PinItem> _pins = new();
    private int _pinIndex;
    private int _pinJump;
    private long _pinSyncQuietUntil;
    private int _historyFetch;
    private CancellationTokenSource? _historyCancellation;
    private int _openGen;
    private bool _suppress;
    private bool _closed;
    private bool _endingAccount;

    public event Action<bool>? ScrollToEnd;
    public event Action? ConversationOpened;
    public event Action? HistoryPrepending;
    public event Action? HistoryPrepended;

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
    [NotifyPropertyChangedFor(nameof(CanToggleRelay))]
    [NotifyPropertyChangedFor(nameof(CanOpenImageComposer))]
    private bool _busy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendDraft))]
    [NotifyPropertyChangedFor(nameof(DraftLengthHint))]
    [NotifyPropertyChangedFor(nameof(HasDraftLengthHint))]
    private string _draft = "";
    [ObservableProperty] private bool _searching;
    [ObservableProperty] private string _searchHint = "";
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
    [ObservableProperty] private bool _isLoadingHistory;
    [ObservableProperty] private bool _isOpeningChat;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGroup))]
    [NotifyPropertyChangedFor(nameof(HasChat))]
    [NotifyPropertyChangedFor(nameof(CanSendDraft))]
    [NotifyPropertyChangedFor(nameof(CanOpenImageComposer))]
    [NotifyPropertyChangedFor(nameof(ChatTitle))]
    [NotifyPropertyChangedFor(nameof(WorkspaceTitle))]
    [NotifyPropertyChangedFor(nameof(CanManagePins))]
    [NotifyPropertyChangedFor(nameof(CanPin))]
    [NotifyPropertyChangedFor(nameof(RelayArmed))]
    [NotifyPropertyChangedFor(nameof(CanToggleRelay))]
    [NotifyPropertyChangedFor(nameof(ComposerWatermark))]
    private ChatItem? _selectedChat;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    [NotifyPropertyChangedFor(nameof(CanForward))]
    [NotifyPropertyChangedFor(nameof(CanDeleteEveryone))]
    [NotifyPropertyChangedFor(nameof(CanPin))]
    [NotifyPropertyChangedFor(nameof(CanPinLocally))]
    [NotifyPropertyChangedFor(nameof(LocalPinActionLabel))]
    [NotifyPropertyChangedFor(nameof(SelectedIsPinned))]
    [NotifyPropertyChangedFor(nameof(PinActionLabel))]
    [NotifyPropertyChangedFor(nameof(HasMessageActions))]
    [NotifyPropertyChangedFor(nameof(SelectionHint))]
    private MessageItem? _selectedMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ComposeHint))]
    [NotifyPropertyChangedFor(nameof(ComposeDetail))]
    [NotifyPropertyChangedFor(nameof(HasComposeHint))]
    [NotifyPropertyChangedFor(nameof(CanToggleRelay))]
    private MessageItem? _replyTo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ComposeHint))]
    [NotifyPropertyChangedFor(nameof(ComposeDetail))]
    [NotifyPropertyChangedFor(nameof(HasComposeHint))]
    [NotifyPropertyChangedFor(nameof(CanToggleRelay))]
    [NotifyPropertyChangedFor(nameof(CanOpenImageComposer))]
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
        if (value is not ("direct" or "group")) CancelPeopleSearch();
        if (value != "images") ClearImagePreviews();
        if (value != "media") MediaViewer = null;
        if (value != ImageComposerOverlay) CloseImageComposer();
        if (value != AttachmentComposerOverlay) CloseAttachmentComposer();
        if (value != MessageSearchOverlay) CancelMessageSearch();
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
    [ObservableProperty] private bool _accountOperationBusy;
    public bool IsClosed => _closed;
    internal bool IsEndingAccount => _endingAccount;
    public string CurrentUserId => _me.Id;
    internal AccountIdentity CurrentIdentity => AccountIdentity.Create(_api.ServerBase, _me.Id, _api.ServerFingerprint);
    internal MessengerClient ThemeApi => _api;
    public string ChatTitle => SelectedChat?.Title ?? "";
    public bool OverlayOpen => Overlay.Length > 0;
    public bool IsOpeningDirectChat => Overlay == "direct";
    public bool HasDedicatedOverlayLayout => Overlay is "forward" or "media" or ImageComposerOverlay or AttachmentComposerOverlay or MessageSearchOverlay;
    public string OverlayTitle => Overlay switch
    {
        "direct" => "Новый личный чат",
        "group" => "Новая группа",
        "forward" => "Переслать сообщение",
        "images" => "Картинки в сообщении",
        "media" => MediaViewer != null && Attachments.Viewer.AttachmentPresentation.Kind(MediaViewer.Attachment) == Attachments.Viewer.AttachmentKind.Video ? "Видео" : "Аудио",
        ImageComposerOverlay => "Прикрепить фото",
        AttachmentComposerOverlay => "Прикрепить вложения",
        MessageSearchOverlay => "Поиск в чате",
        _ => ""
    };
    public bool HasMessageActions => SelectedMessage != null;
    public bool CanEdit => SelectedMessage is { Mine: true, IsDeleted: false, IsNotStored: false, IsForwarded: false };
    public bool CanForward => SelectedMessage is { IsDeleted: false, IsNotStored: false };
    public bool CanDeleteEveryone =>
        SelectedMessage is { IsDeleted: false, IsRelayed: false } && (SelectedMessage.Mine || _myRole is "owner" or "admin");
    public bool CanManagePins => HasChat && (!IsGroup || _myRole is "owner" or "admin");
    public bool CanPin => CanManagePins && SelectedMessage is { IsDeleted: false, IsNotStored: false };
    public bool SelectedIsPinned => SelectedMessage != null && _pins.Any(p => p.MessageId == SelectedMessage.Id);
    public string PinActionLabel => SelectedIsPinned ? "Открепить у всех" : "Закрепить для всех";
    public string UserTag => "@" + _me.Tag;
    PinListItem? ShownPin => _stripPins.Count == 0 ? null : _stripPins[Math.Clamp(_pinIndex, 0, _stripPins.Count - 1)];
    public bool HasPins => ShownPin != null;
    public string PinText => ShownPin is { } pin ? MessageMapper.Trim(pin.Text, 120) : "";
    public string PinScope => ShownPin?.Local == true ? "Закреплено для себя" : "Закреплено для всех";
    public string SelectionHint => SelectedMessage is null ? "" : "Выбрано сообщение";

    public event Action<MessageItem>? ScrollToMessage;
    public bool HasComposeHint => ComposeHint != null;
    public string? ComposeHint => Editing != null
        ? "Редактирование сообщения"
        : ReplyTo?.SenderName;
    public string? ComposeDetail => ReplyTo is { } original && Editing == null ? MessageMapper.Trim(original.Text, 100) : null;

    public ShellViewModel(Navigator nav, MessengerClient api, ProfileDto me, AccountManager? accounts = null,
        string? legacyServerAddress = null)
    {
        Messages.CollectionChanged += (_, _) => ScheduleTimelineUpdate();
        _nav = nav;
        _accounts = accounts ?? (nav.Accounts ??= new AccountManager(nav));
        nav.Accounts ??= _accounts;
        _accounts.Attach(this);
        _api = api;
        _api.AntispamChanged += OnAntispamChanged;
        _api.RelayCapabilityChanged += OnRelayCapabilityChanged;
        AntispamRequired = _api.AntispamBlocked;
        _ = _api.DiscoverAntispam();
        _me = me;
        _history = OpenLocalHistory(legacyServerAddress);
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
        _sessionRevokedHandler = () => _accounts.SessionRevoked(this);
        _live.SessionRevoked += _sessionRevokedHandler;
        _live.Reconnected += () => Dispatcher.UIThread.Post(() =>
        {
            _ = CatchUpAfterReconnect();
            _ = ReloadChats();
            _ = LoadGroupActivity(SelectedChat);
        });
        _ = _live.RunAsync();
        _ = ReloadChats();
        StartSecretChats();
    }

    [RelayCommand] void CloseOverlay()
    {
        CancelPeopleSearch();
        Overlay = "";
        Error = null;
    }
    [RelayCommand] void DismissError() => Error = null;

    [RelayCommand]
    async Task Logout()
    {
        await _accounts.LogoutAsync(this);
    }

    internal async Task LogoutFromServerAsync()
    {
        _endingAccount = true;
        await _api.Logout();
    }

    internal void ReleaseResources()
    {
        if (_closed) return;
        _closed = true;
        CancelMessageSearch();
        _secretUpdates?.Cancel();
        CancelPeopleSearch();
        ClearImagePreviews();
        MediaViewer = null;
        CancelHistoryLoad();
        _live.SessionRevoked -= _sessionRevokedHandler;
        CloseImageComposer();
        CloseAttachmentComposer();
        foreach (var composer in _pendingAttachmentSends.Values) composer.Clear();
        _pendingAttachmentSends.Clear();
        foreach (var composer in _pendingImageSends.Values) composer.Dispose();
        _pendingImageSends.Clear();
        _live.Dispose();
        _api.AntispamChanged -= OnAntispamChanged;
        _api.RelayCapabilityChanged -= OnRelayCapabilityChanged;
        _liveMessages.Clear();
        _relayDrafts.Clear();
        _relayAttempts.Clear();
        _api.Dispose();
        DisposeItems(Chats);
        DisposeItems(SearchResults, GroupDraft);
        DisposeItems(GroupDraft, SearchResults);
        DisposeItems(Members);
        Timeline.Clear();
        _activity.Clear();
        DisposeItems(Messages);
        foreach (var bitmap in _senderAvatars.Values) bitmap?.Dispose();
        _senderAvatars.Clear();
        _senderAvatarPending.Clear();
        PinList.Clear();
        Avatar = null;
        SetDraftAvatar(null);
    }

    void ResetSearch()
    {
        CancelPeopleSearch();
        SearchHint = "";
        Error = null;
        SearchQuery = "";
        DisposeItems(SearchResults, GroupDraft);
    }

    string NameOf(string id) => id == _me.Id ? "Вы" : _names.TryGetValue(id, out var n) ? n : "#" + id;

    void RequestScroll(bool force = true)
    {
        var gen = _openGen;
        var chatId = SelectedChat?.Id;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closed && gen == _openGen && chatId == SelectedChat?.Id)
                ScrollToEnd?.Invoke(force);
        });
    }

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

    void EnsureMessageAvatars()
    {
        if (!IsGroup) return;
        foreach (var message in Messages)
        {
            if (message.Mine || string.IsNullOrEmpty(message.SenderId)) continue;
            if (_senderAvatars.TryGetValue(message.SenderId, out var cached))
            {
                if (!ReferenceEquals(message.Avatar, cached)) message.Avatar = cached;
                continue;
            }
            if (_senderAvatarPending.Add(message.SenderId))
                _ = LoadSenderAvatar(message.SenderId);
        }
    }

    async Task LoadSenderAvatar(string userId)
    {
        try { await LoadAvatar(userId, bytes => SetSenderAvatar(userId, bytes)); }
        finally { await Ui(() => _senderAvatarPending.Remove(userId)); }
    }

    void SetSenderAvatar(string userId, byte[]? bytes)
    {
        _senderAvatars.TryGetValue(userId, out var previous);
        var next = CreateAvatar(bytes);
        _senderAvatars[userId] = next;
        foreach (var message in Messages.Where(m => !m.Mine && m.SenderId == userId))
            message.Avatar = next;
        previous?.Dispose();
    }

    void RefreshAvatar(string userId, byte[]? bytes)
    {
        foreach (var chat in Chats.Where(c => c.AvatarUserId == userId)) chat.Avatar = CreateAvatar(bytes);
        foreach (var user in SearchResults.Concat(GroupDraft).Where(u => u.Id == userId)) user.Avatar = CreateAvatar(bytes);
        foreach (var member in Members.Where(m => m.Id == userId)) member.Avatar = CreateAvatar(bytes);
        SetSenderAvatar(userId, bytes);
        if (userId == _me.Id) Avatar = CreateAvatar(bytes);
    }

    void InvalidateAvatar(string userId)
    {
        _avatarVersions.AddOrUpdate(userId, 1, (_, version) => version + 1);
        lock (_avatarLoadsGate) _avatarLoads.Remove(userId);
        _senderAvatarPending.Remove(userId);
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

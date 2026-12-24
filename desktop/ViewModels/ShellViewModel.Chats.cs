using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MessengerDesktop;

public partial class ShellViewModel
{
    int _chatListLoads;
    [ObservableProperty] bool _chatListLoading = true;
    [ObservableProperty] string? _chatListError;

    partial void OnSelectedChatChanged(ChatItem? oldValue, ChatItem? newValue)
    {
        if (oldValue?.Id == newValue?.Id) return;
        CancelMessageSearch();
        MessageSearchQuery = "";
        MessageSearchResults.Clear();
        IsViewingSearchContext = false;
        _searchContextMessageId = null;
        ++_openGen;
        CancelHistoryLoad();
        IsOpeningChat = false;
        ConversationLoadError = null;
        ClearMembersPanel();
        if (Overlay is "images" or "media" or ImageComposerOverlay or AttachmentComposerOverlay or MessageSearchOverlay) CloseOverlay();
        HasMore = false;
        ClearGroupActivity();
        if (HasWorkspacePage(WorkspacePage.Members) || HasWorkspacePage(WorkspacePage.Pins)) ResetWorkspace();
        if (_suppress) return;
        Messages.Clear();
        SelectedMessage = null;
        ReplyTo = null;
        Editing = null;
        RestoreDraft(newValue);
        ClearPins();
        if (newValue == null)
            return;
        newValue.Unread = false;
        _ = OpenChat(newValue);
        _ = LoadGroupActivity(newValue);
    }

    [RelayCommand]
    async Task ReloadChats()
    {
        // A chat-created or access-change event can arrive while a snapshot is in flight.
        // The callers awaiting this refresh need the new list before they select a chat.
        _chatListLoads++;
        ChatListLoading = true;
        ChatListError = null;
        try
        {
            for (var attempt = 0; attempt < 3 && !_closed; attempt++)
                if (await TryReloadChatList()) return;
        }
        finally
        {
            if (--_chatListLoads == 0) ChatListLoading = false;
        }
    }

    async Task<bool> TryReloadChatList()
    {
        List<ChatDto> list;
        var listVersion = _chatListVersion;
        var offline = false;
        try
        {
            list = await LoadChatList();
        }
        catch (Exception ex) when (CanUseLocalHistory(ex))
        {
            var cached = await ReadLocalHistory(store => store.ReadChats());
            if (cached == null || Chats.Count != 0)
            {
                ReportChatListFailure(ex);
                return true;
            }
            list = cached;
            offline = true;
        }
        catch (Exception ex)
        {
            ReportChatListFailure(ex);
            return true;
        }

        var superseded = false;
        try
        {
            await Ui(() =>
            {
                if (_closed) return;
                if (listVersion != _chatListVersion)
                {
                    superseded = true;
                    return;
                }
                if (!offline)
                {
                    var visible = list.Select(chat => chat.Id).ToHashSet();
                    foreach (var lost in Chats.Where(chat => !visible.Contains(chat.Id)))
                    {
                        InvalidateHistoryPage(lost.Id);
                        ClearRelays(lost.Id);
                    }
                    CacheHistory(store => store.SaveChats(list));
                }
                var selected = SelectedChat?.Id;
                var unread = Chats.Where(c => c.Unread).Select(c => c.Id).ToHashSet();
                _suppress = true;
                DisposeItems(Chats);
                foreach (var c in list)
                {
                    if (c.OtherUser != null) _names[c.OtherUser.Id] = c.OtherUser.DisplayName;
                    var item = MessageMapper.MapChat(c, _me.Id, NameOf);
                    item.Unread = unread.Contains(item.Id) && item.Id != selected;
                    Chats.Add(item);
                    if (!offline && item.AvatarUserId is { } avatarUserId)
                        _ = LoadAvatar(avatarUserId, image =>
                        {
                            if (Chats.Contains(item)) item.Avatar = CreateAvatar(image);
                        });
                    _live.Follow(item.Id); // member_added/left приходят только по follow
                }
                _suppress = false;
                SelectedChat = selected is { } sid ? Chats.FirstOrDefault(c => c.Id == sid) : null;
                ChatListError = offline && Chats.Count == 0 ? "Не удалось подключиться к серверу." : null;
                if (offline && Chats.Count > 0) Error = "Нет соединения. Показаны чаты с устройства.";
                else if (Error == "Нет соединения. Показаны чаты с устройства.") Error = null;
            });
        }
        catch (Exception ex) { ReportChatListFailure(ex); }
        return !superseded;
    }

    void ReportChatListFailure(Exception ex)
    {
        if (_closed) return;
        if (Chats.Count > 0) Error = Friendly(ex);
        else ChatListError = ex is HttpRequestException or TaskCanceledException
            ? "Не удалось подключиться к серверу." : "Не удалось загрузить список чатов.";
    }

    async Task<List<ChatDto>> LoadChatList()
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { return await _api.GetChats(); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                last = ex;
                await Task.Delay(400 * (attempt + 1));
            }
        }
        throw last!;
    }

    [RelayCommand] void ShowDirect() { ResetSearch(); Overlay = "direct"; }
    [RelayCommand]
    void ShowGroup()
    {
        ResetSearch();
        DisposeItems(GroupDraft, SearchResults);
        GroupTitle = "";
        Overlay = "group";
    }

    internal async Task<ChatItem> FindOrCreateDirect(string userId)
    {
        if (Chats.FirstOrDefault(chat => chat.AvatarUserId == userId) is { } existing) return existing;
        var id = await _api.CreateDirect(userId);
        await ReloadChats();
        return Chats.FirstOrDefault(chat => chat.Id == id)
            ?? throw new InvalidOperationException("Чат создан, но не удалось загрузить список чатов");
    }

    [RelayCommand]
    void RemoveDraft(UserCardDto user) => DisposeRemoved(GroupDraft, user, SearchResults);

    bool CanCreateGroup() => !string.IsNullOrWhiteSpace(GroupTitle);

    [RelayCommand(CanExecute = nameof(CanCreateGroup))]
    async Task CreateGroup()
    {
        var title = GroupTitle.Trim();
        if (title.Length is < 1 or > 64) { Error = "Название группы: 1–64 символа"; return; }
        try
        {
            Error = null;
            var id = await _api.CreateGroup(title, GroupDraft.Select(u => u.Id));
            Overlay = "";
            await ReloadChats();
            await Ui(() => SelectedChat = Chats.FirstOrDefault(c => c.Id == id));
        }
        catch (Exception ex) { Error = Friendly(ex); }
    }

    [RelayCommand]
    async Task LeaveChat()
    {
        var chat = SelectedChat;
        if (chat == null) return;
        try
        {
            await _api.Leave(chat.Id);
            Overlay = "";
            await Ui(() =>
            {
                _suppress = true;
                DisposeRemoved(Chats, chat);
                SelectedChat = null;
                _suppress = false;
                Messages.Clear();
            });
        }
        catch (Exception ex) { Error = Friendly(ex); }
    }

    [RelayCommand]
    async Task HideChat()
    {
        var chat = SelectedChat;
        if (chat == null) return;
        try
        {
            await _api.HideChat(chat.Id);
            Overlay = "";
            await Ui(() =>
            {
                DropChat(chat.Id);
            });
        }
        catch (Exception ex) { Error = Friendly(ex); }
    }

    void DropChat(string id, bool purgePins = false)
    {
        RemoveCachedChat(id, purgePins);
        ClearRelays(id);
        var chat = Chats.FirstOrDefault(c => c.Id == id);
        if (chat == null) return;
        _suppress = true;
        DisposeRemoved(Chats, chat);
        if (SelectedChat?.Id == id)
        {
            SelectedChat = null;
            Messages.Clear();
            ClearPins();
            Overlay = "";
        }
        _suppress = false;
    }
}

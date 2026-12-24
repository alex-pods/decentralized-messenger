using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace MessengerDesktop.Views;

public partial class ShellView
{
    string _sidebarQuery = "";
    int _sidebarGeneration;
    CancellationTokenSource? _sidebarSearchCancellation;
    IReadOnlyList<UserCardDto> _directoryMatches = [];
    bool _searchingDirectory;
    bool _openingDirectoryChat;
    string? _directoryError;
    bool _directoryLookupFailed;
    WorkspaceRoute? _sidebarSearchWorkspace;
    Control? _sidebarSearchOrigin;

    void CancelSidebarSearch()
    {
        ++_sidebarGeneration;
        _sidebarSearchCancellation?.Cancel();
        _sidebarSearchCancellation = null;
        _sidebarQuery = "";
        _directoryMatches = [];
        _searchingDirectory = false;
        _directoryError = null;
        _directoryLookupFailed = false;
    }

    void DismissSidebarQuery()
    {
        ChatSearch.Clear();
        if (_sidebarSearchWorkspace != null)
        {
            var origin = _sidebarSearchOrigin;
            _sidebarSearchWorkspace = null;
            _sidebarSearchOrigin = null;
            UpdateNavigation();
            if (origin?.IsEffectivelyVisible != true || !origin.Focus()) WorkspaceBack.Focus();
        }
        else ChatSearch.Focus();
    }

    void UpdateSidebarSearch()
    {
        if (_vm is not { } vm) return;
        var query = ChatSearch.Text?.Trim() ?? "";
        if (query != _sidebarQuery)
        {
            CancelSidebarSearch();
            _sidebarQuery = query;
            if (ChatSearchFilter.DirectoryTag(query) is { } tag)
            {
                StartDirectoryLookup(vm, tag);
            }
        }
        UpdateSidebarResults();
    }

    void StartDirectoryLookup(ShellViewModel vm, string tag)
    {
        _directoryError = null;
        _directoryLookupFailed = false;
        _searchingDirectory = true;
        var request = new CancellationTokenSource();
        _sidebarSearchCancellation = request;
        _ = SearchDirectory(vm, tag, request);
    }

    void SubmitSidebarSearch()
    {
        if (ChatSearchFilter.ExactTag(_sidebarQuery) is { } exactTag)
        {
            var chat = ChatMatches.Items.OfType<ChatItem>()
                .FirstOrDefault(item => ChatSearchFilter.IsTagMatch(item.Tag, exactTag));
            if (chat != null)
            {
                _ = OpenSidebarResult(chat);
                return;
            }
            if (!_searchingDirectory && PeopleMatches.Items.OfType<UserCardDto>()
                .FirstOrDefault(person => ChatSearchFilter.IsTagMatch(person.Tag, exactTag)) is { } exactPerson)
            {
                _ = OpenSidebarResult(exactPerson);
                return;
            }
        }
        RetryDirectoryLookup();
    }

    void OnRetryDirectoryLookup(object? sender, RoutedEventArgs e)
    {
        RetryDirectoryLookup();
        ChatSearch.Focus();
    }

    void RetryDirectoryLookup()
    {
        if (!_searchingDirectory && _directoryLookupFailed && _vm is { } vm &&
            ChatSearchFilter.DirectoryTag(_sidebarQuery) is { } tag)
        {
            StartDirectoryLookup(vm, tag);
            UpdateSidebarResults();
        }
    }

    async Task SearchDirectory(ShellViewModel vm, string tag, CancellationTokenSource request)
    {
        try
        {
            await Task.Delay(250, request.Token);
            var matches = await vm.FindPeopleByTag(tag, request.Token);
            if (_sidebarSearchCancellation == request) _directoryMatches = matches;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (_sidebarSearchCancellation == request)
            {
                _directoryLookupFailed = true;
                _directoryError = "Не удалось найти пользователей.";
            }
        }
        finally
        {
            if (_sidebarSearchCancellation == request)
            {
                _sidebarSearchCancellation = null;
                _searchingDirectory = false;
                UpdateSidebarResults();
            }
            request.Dispose();
        }
    }

    void UpdateSidebarResults()
    {
        var showResults = _vm != null && _sidebarQuery.Length > 0;
        SidebarResults.IsVisible = showResults;
        ChatList.IsVisible = !showResults;
        ChatListNotice.IsVisible = !showResults && _vm?.Chats.Count == 0;
        ChatEmpty.Text = _vm?.ChatListLoading == true ? "Загрузка чатов…"
            : _vm?.ChatListError ?? "Чатов пока нет";
        RetryChatList.IsVisible = _vm is { ChatListError: not null, ChatListLoading: false };
        EmptyConversation.IsVisible = _vm is { HasChat: false, Chats.Count: > 0 };
        ClearChatSearch.IsVisible = !string.IsNullOrEmpty(ChatSearch.Text);
        var chats = showResults ? ChatSearchFilter.Match(_vm!.Chats, _sidebarQuery) : [];
        var existingPeople = showResults && _directoryMatches.Count > 0
            ? _vm!.Chats.Select(chat => chat.AvatarUserId).ToHashSet() : [];
        var people = showResults
            ? _directoryMatches.Where(user => !existingPeople.Contains(user.Id)).ToArray()
            : [];
        if (!ChatMatches.Items.SequenceEqual(chats)) ChatMatches.ItemsSource = chats;
        if (!PeopleMatches.Items.SequenceEqual(people)) PeopleMatches.ItemsSource = people;
        ChatMatchesHeading.IsVisible = chats.Length > 0;
        PeopleMatchesHeading.IsVisible = people.Length > 0;
        SearchStatus.Text = _directoryError ?? (_searchingDirectory ? "Поиск пользователей…" : null);
        if (SearchStatus.Text == null && chats.Length == 0 && people.Length == 0)
            SearchStatus.Text = _vm?.ChatListError is not null ? "Список чатов недоступен."
                : ChatSearchFilter.DirectoryTag(_sidebarQuery) == null
                    ? "Чаты не найдены. Для поиска человека введите @тег."
                    : "Ничего не найдено";
        SearchStatus.IsVisible = showResults && SearchStatus.Text != null;
        RetrySearch.IsVisible = showResults && _directoryLookupFailed;
    }

    IEnumerable<Button> SearchResultButtons() => SidebarResults.GetVisualDescendants().OfType<Button>()
        .Where(button => button.Classes.Contains("sidebarResult") && button.IsEffectivelyVisible && button.IsEffectivelyEnabled);

    void OnSearchResultKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DismissSidebarQuery();
            e.Handled = true;
        }
        else if (e.KeyModifiers == KeyModifiers.None)
            e.Handled = SearchResultKeys.Navigate(e.Key, ChatSearch, SearchResultButtons(),
                button => _ = OpenSidebarResult(button.DataContext));
    }

    async void OnSearchResultClick(object? sender, RoutedEventArgs e) =>
        await OpenSidebarResult((sender as Button)?.DataContext);

    async Task OpenSidebarResult(object? result)
    {
        if (result is ChatItem chat)
        {
            if (_vm?.Chats.FirstOrDefault(current => current.Id == chat.Id) is not { } currentChat) return;
            ChatSearch.Clear();
            OpenFromSearch(currentChat);
            ComposerInput.Focus();
            return;
        }
        if (result is not UserCardDto user || _vm is not { } vm || _openingDirectoryChat ||
            !PeopleMatches.Items.Contains(user)) return;
        _openingDirectoryChat = true;
        var generation = _sidebarGeneration;
        var workspace = vm.Workspace;
        var selectedId = vm.SelectedChat?.Id;
        try
        {
            var direct = await vm.FindOrCreateDirect(user.Id);
            if (_vm == vm && generation == _sidebarGeneration && vm.SelectedChat?.Id == selectedId &&
                ReferenceEquals(vm.Workspace, workspace) && !vm.OverlayOpen)
                await OpenSidebarResult(direct);
        }
        catch (Exception)
        {
            if (_vm == vm && generation == _sidebarGeneration)
            {
                _directoryError = "Не удалось открыть чат. Попробуйте ещё раз.";
                UpdateSidebarResults();
            }
        }
        finally { _openingDirectoryChat = false; }
    }
}

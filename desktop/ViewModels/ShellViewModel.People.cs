using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MessengerDesktop;

public partial class ShellViewModel
{
    CancellationTokenSource? _peopleSearch;
    int _searchGeneration;
    [ObservableProperty] bool _peopleSearchFailed;

    bool CanSearchPeople => !_closed && (Overlay is "direct" or "group" || Workspace?.Page == WorkspacePage.Invite);

    partial void OnSearchQueryChanged(string value)
    {
        if (CanSearchPeople && !string.IsNullOrWhiteSpace(value)) _ = SearchPeople(debounce: true);
        else
        {
            CancelPeopleSearch();
            SearchHint = "";
            DisposeItems(SearchResults, GroupDraft);
        }
    }

    void CancelPeopleSearch()
    {
        ++_searchGeneration;
        _peopleSearch?.Cancel();
        _peopleSearch = null;
        Searching = false;
        PeopleSearchFailed = false;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    Task Search() => SearchPeople(debounce: false);

    async Task SearchPeople(bool debounce)
    {
        CancelPeopleSearch();
        DisposeItems(SearchResults, GroupDraft);
        SearchHint = "";
        var query = SearchQuery.Trim();
        if (!CanSearchPeople || query.Length == 0) return;

        var fromInvite = Workspace?.Page == WorkspacePage.Invite;
        foreach (var chat in ChatSearchFilter.Match(Chats.Where(item => item.AvatarUserId != null), query))
            AddSearchResult(new UserCardDto { Id = chat.AvatarUserId!, Tag = chat.Tag ?? "", DisplayName = chat.Title }, fromInvite);

        if (ChatSearchFilter.DirectoryTag(query) is not { } tag)
        {
            if (SearchResults.Count == 0) SearchHint = "Для нового контакта введите @тег от 3 символов.";
            return;
        }

        using var search = new CancellationTokenSource();
        _peopleSearch = search;
        Searching = true;
        SearchHint = "Поиск по тегу…";
        try
        {
            if (debounce) await Task.Delay(280, search.Token);
            var users = await FindPeopleByTag(tag, search.Token);
            if (!ReferenceEquals(search, _peopleSearch) || !CanSearchPeople) return;
            foreach (var user in users) AddSearchResult(user, fromInvite);
            SearchHint = SearchResults.Count == 0 ? "Пользователи не найдены" : "";
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(search, _peopleSearch))
            {
                SearchHint = Friendly(ex);
                PeopleSearchFailed = true;
            }
        }
        finally
        {
            if (ReferenceEquals(search, _peopleSearch))
            {
                _peopleSearch = null;
                Searching = false;
            }
        }
    }

    void AddSearchResult(UserCardDto user, bool fromInvite)
    {
        if (user.Id == _me.Id || SearchResults.Any(item => item.Id == user.Id) ||
            GroupDraft.Any(item => item.Id == user.Id) || fromInvite && Members.Any(member => member.Id == user.Id)) return;
        SearchResults.Add(user);
        _ = LoadAvatar(user.Id, image =>
        {
            if (SearchResults.Contains(user) || GroupDraft.Contains(user)) user.Avatar = CreateAvatar(image);
        });
    }

    [RelayCommand]
    async Task PickUser(UserCardDto user)
    {
        if (!CanSearchPeople || !SearchResults.Contains(user) || user.Id == _me.Id) return;
        var generation = _searchGeneration;
        var workspace = Workspace;
        var sourceChatId = SelectedChat?.Id;
        var overlay = Overlay;
        Error = null;
        try
        {
            if (overlay == "direct")
            {
                var chat = await FindOrCreateDirect(user.Id);
                if (!_closed && generation == _searchGeneration && Overlay == overlay &&
                    ReferenceEquals(Workspace, workspace) && SelectedChat?.Id == sourceChatId)
                    OpenConversation(chat);
            }
            else if (overlay == "group")
            {
                if (GroupDraft.All(item => item.Id != user.Id)) GroupDraft.Add(user);
                ResetSearch();
            }
            else if (workspace?.Page == WorkspacePage.Invite && CanInviteMembers)
                InviteCandidate = user;
        }
        catch (Exception ex)
        {
            if (!_closed && generation == _searchGeneration && Overlay == overlay &&
                ReferenceEquals(Workspace, workspace) && SelectedChat?.Id == sourceChatId)
                Error = Friendly(ex);
        }
    }

    internal async Task<List<UserCardDto>> FindPeopleByTag(string tag, CancellationToken cancellation)
    {
        var users = await _api.Search(tag, cancellation, prefix: true);
        return users.Where(user => user.Id != _me.Id).ToList();
    }
}

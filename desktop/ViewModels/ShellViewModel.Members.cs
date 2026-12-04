using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MessengerDesktop;

public partial class ShellViewModel
{
    int _membersRequest;
    [ObservableProperty] bool _membersLoading;
    [ObservableProperty] string? _membersLoadError;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(InviteMemberCommand))]
    UserCardDto? _inviteCandidate;

    public bool CanInviteMembers => IsGroup && _myRole is "owner" or "admin";
    public bool HasLoadedMembers => Members.Count > 0;

    internal void ShowInvite()
    {
        if (!CanInviteMembers) return;
        ResetSearch();
        NavigateWorkspace(WorkspacePage.Invite);
    }

    bool CanConfirmInvite() => InviteCandidate != null && CanInviteMembers;

    [RelayCommand]
    void ClearInviteCandidate()
    {
        if (!InviteMemberCommand.IsRunning) InviteCandidate = null;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmInvite))]
    async Task InviteMember()
    {
        if (Workspace is not { Page: WorkspacePage.Invite } route ||
            SelectedChat is not { } chat || InviteCandidate is not { } candidate || !CanInviteMembers) return;
        Error = null;
        try
        {
            await _api.AddMember(chat.Id, candidate.Id);
            if (ReferenceEquals(Workspace, route) && SelectedChat?.Id == chat.Id) BackWorkspace();
            if (SelectedChat?.Id == chat.Id && HasWorkspacePage(WorkspacePage.Members))
                await LoadMembersPanel();
        }
        catch (Exception ex) { if (ReferenceEquals(Workspace, route)) Error = Friendly(ex); }
    }

    [RelayCommand]
    async Task ShowMembers()
    {
        if (SelectedChat == null) return;
        ResetSearch();
        NavigateWorkspace(WorkspacePage.Members);
        await LoadMembersPanel();
    }

    [RelayCommand]
    Task RetryMembers() => Workspace?.Page == WorkspacePage.Members && !MembersLoading
        ? LoadMembersPanel() : Task.CompletedTask;

    void ClearMembersPanel()
    {
        ++_membersRequest;
        MembersLoading = false;
        MembersLoadError = null;
        DisposeItems(Members);
        OnPropertyChanged(nameof(HasLoadedMembers));
        SetChatRole("");
    }

    void SetChatRole(string role)
    {
        _myRole = role;
        OnPropertyChanged(nameof(CanDeleteEveryone));
        OnPropertyChanged(nameof(CanInviteMembers));
        InviteMemberCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanManagePins));
        OnPropertyChanged(nameof(CanPin));
    }

    async Task LoadMembersPanel()
    {
        var chat = SelectedChat;
        if (chat == null) return;
        var request = ++_membersRequest;
        MembersLoading = true;
        MembersLoadError = null;
        List<MemberDto> members;
        try { members = await _api.GetMembers(chat.Id); }
        catch (Exception)
        {
            if (request == _membersRequest && SelectedChat?.Id == chat.Id)
                MembersLoadError = "Не удалось загрузить участников.";
            return;
        }
        finally
        {
            if (request == _membersRequest) MembersLoading = false;
        }
        if (request != _membersRequest || SelectedChat?.Id != chat.Id) return;
        var myRole = members.FirstOrDefault(m => m.Id == _me.Id)?.Role ?? "";
        var owner = myRole == "owner";
        var staff = myRole is "owner" or "admin";
        await Ui(() =>
        {
            if (request != _membersRequest || SelectedChat?.Id != chat.Id) return;
            SetChatRole(myRole);
            DisposeItems(Members);
            foreach (var m in members)
            {
                _names[m.Id] = m.DisplayName;
                Members.Add(new MemberRow
                {
                    Id = m.Id,
                    Title = string.IsNullOrWhiteSpace(m.DisplayName) ? "@" + m.Tag : m.DisplayName,
                    TagLabel = "@" + m.Tag,
                    Role = m.Role,
                    RoleLabel = (m.Id == _me.Id, m.Role) switch
                    {
                        (true, "owner") => "вы, владелец",
                        (true, "admin") => "вы, администратор",
                        (true, _) => "вы",
                        (_, "owner") => "владелец",
                        (_, "admin") => "администратор",
                        _ => ""
                    },
                    PromoteLabel = m.Role == "admin" ? "Снять права администратора" : "Назначить администратором",
                    CanKick = chat.IsGroup && staff && m.Id != _me.Id && m.Role != "owner" && (m.Role != "admin" || owner),
                    CanPromote = chat.IsGroup && owner && m.Id != _me.Id && m.Role != "owner",
                    CanTransfer = chat.IsGroup && owner && m.Id != _me.Id
                });
                _ = LoadAvatar(m.Id, image =>
                {
                    var row = Members.FirstOrDefault(x => x.Id == m.Id);
                    if (row != null) row.Avatar = CreateAvatar(image);
                });
            }
            OnPropertyChanged(nameof(HasLoadedMembers));
            RefreshPinList();
        });
    }

    [RelayCommand]
    async Task Kick(MemberRow row)
    {
        if (SelectedChat == null) return;
        try { await _api.RemoveMember(SelectedChat.Id, row.Id); await LoadMembersPanel(); }
        catch (Exception ex) { Error = Friendly(ex); }
    }

    [RelayCommand]
    async Task ToggleAdmin(MemberRow row)
    {
        if (SelectedChat == null) return;
        try
        {
            await _api.SetRole(SelectedChat.Id, row.Id, row.Role == "admin" ? "member" : "admin");
            await LoadMembersPanel();
        }
        catch (Exception ex) { Error = Friendly(ex); }
    }

    [RelayCommand]
    async Task Transfer(MemberRow row)
    {
        if (SelectedChat == null) return;
        try { await _api.TransferOwner(SelectedChat.Id, row.Id); await LoadMembersPanel(); }
        catch (Exception ex) { Error = Friendly(ex); }
    }
}

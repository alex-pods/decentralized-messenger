using CommunityToolkit.Mvvm.ComponentModel;

namespace MessengerDesktop;

public enum WorkspacePage { Account, Accounts, Members, Invite, Contact, Settings, Appearance, Pins, SecretChats, SecretInvite, SecretRoom }

public sealed class WorkspaceRoute(WorkspacePage page, string? userId = null, string? section = null)
{
    public WorkspacePage Page { get; } = page;
    public string? UserId { get; } = userId;
    public string? Section { get; } = section;
}

public partial class ShellViewModel
{
    readonly Stack<WorkspaceRoute> _workspaceHistory = new();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(WorkspaceTitle), nameof(ShowingPinnedMessages))]
    WorkspaceRoute? _workspace;

    public string WorkspaceTitle => Workspace?.Page switch
    {
        WorkspacePage.Account => ProfileEditing ? "Редактирование профиля" : "Мой аккаунт",
        WorkspacePage.Accounts => "Аккаунты",
        WorkspacePage.Members => IsGroup ? "Группа" : "Сведения о чате",
        WorkspacePage.Invite => "Добавить участника",
        WorkspacePage.Contact => "Профиль",
        WorkspacePage.Pins => "Закреплённые сообщения",
        WorkspacePage.Settings => "Настройки",
        WorkspacePage.Appearance => "Оформление",
        WorkspacePage.SecretChats => "Секретные чаты",
        WorkspacePage.SecretInvite => "Новый секретный чат",
        WorkspacePage.SecretRoom => "Секретный чат",
        _ => ""
    };

    internal string? KnownContactName(string userId) => _names.GetValueOrDefault(userId);

    internal bool ContainsWorkspace(WorkspaceRoute route) => Workspace == route || _workspaceHistory.Contains(route);
    internal bool HasWorkspacePage(WorkspacePage page) =>
        Workspace?.Page == page || _workspaceHistory.Any(route => route.Page == page);

    internal void NavigateWorkspace(WorkspacePage page, string? userId = null, string? section = null)
    {
        if (Workspace is { } current)
        {
            if (current.Page == page && current.UserId == userId && current.Section == section) return;
            _workspaceHistory.Push(current);
        }
        Workspace = new(page, userId, section);
    }

    internal void BackWorkspace()
    {
        if (Workspace?.Page == WorkspacePage.Account && ProfileEditing)
        {
            if (!SaveProfileCommand.IsRunning) ResetProfileDraft();
            return;
        }
        Error = null;
        Workspace = _workspaceHistory.TryPop(out var previous) ? previous : null;
    }

    internal void ResetWorkspace()
    {
        if (HasWorkspacePage(WorkspacePage.Account) && ProfileEditing) ResetProfileDraft();
        _workspaceHistory.Clear();
        Workspace = null;
    }

    partial void OnWorkspaceChanged(WorkspaceRoute? oldValue, WorkspaceRoute? newValue)
    {
        if (oldValue?.Page == WorkspacePage.Invite && newValue?.Page != WorkspacePage.Invite)
        {
            InviteCandidate = null;
            ResetSearch();
        }
    }
}

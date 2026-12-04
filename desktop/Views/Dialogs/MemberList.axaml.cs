using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia;
using Avalonia.Media;
using Avalonia.VisualTree;
using System.Collections.Specialized;
using System.Collections.ObjectModel;
namespace MessengerDesktop.Views.Dialogs;
public partial class MemberList : UserControl
{
    ObservableCollection<MemberRow>? _members;
    string[] _terms = [];

    public MemberList()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => ObserveMembers();
        AttachedToVisualTree += (_, _) => ObserveMembers();
        DetachedFromVisualTree += (_, _) =>
        {
            if (_members != null) _members.CollectionChanged -= OnMembersChanged;
            _members = null;
        };
    }

    void ObserveMembers()
    {
        var source = (DataContext as ShellViewModel)?.Members;
        if (ReferenceEquals(_members, source)) return;
        if (_members != null) _members.CollectionChanged -= OnMembersChanged;
        _members = source;
        if (_members != null) _members.CollectionChanged += OnMembersChanged;
        ApplyFilter();
    }

    internal void Filter(string? query)
    {
        _terms = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        ApplyFilter();
        Viewport?.ScrollToHome();
    }

    void OnMembersChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_terms.Length > 0) ApplyFilter();
    }

    void ApplyFilter()
    {
        if (_terms.Length == 0)
        {
            GroupMembers.ItemsSource = _members;
            NoMembersFound.IsVisible = false;
            return;
        }
        var matches = _members?.Where(member => _terms.All(term =>
            member.Title.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
            member.TagLabel.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray() ?? [];
        GroupMembers.ItemsSource = matches;
        NoMembersFound.IsVisible = matches.Length == 0;
    }
    internal ScrollViewer? Viewport => GroupMembers.FindDescendantOfType<ScrollViewer>();
    internal ListBox List => GroupMembers;
    void OnOpenProfile(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MemberRow member } && DataContext is ShellViewModel vm)
            vm.NavigateWorkspace(WorkspacePage.Contact, member.Id);
    }
    void OnMemberMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: MemberRow member } anchor ||
            DataContext is not ShellViewModel { SelectedChat: { } chat } vm) return;
        var menu = ShellView.CreateMenu();
        if (member.CanPromote) menu.Items.Add(ShellView.ActionItem(member.PromoteLabel, "IcSettings", vm.ToggleAdminCommand, member));
        if (member.CanTransfer)
        {
            var transfer = new MenuItem { Header = "Передать владение", Icon = new Glyph { Data = (Geometry)Application.Current!.FindResource("IcShield")!, Width = 17, Height = 17 } };
            transfer.Click += async (_, _) =>
            {
                if (await ConfirmAction.Show(this, "Передать владение группой?", $"Новым владельцем станет {member.Title}. Ваши права изменятся.", "Передать")
                    && vm.SelectedChat?.Id == chat.Id)
                    vm.TransferCommand.Execute(member);
            };
            menu.Items.Add(transfer);
        }
        if (member.CanKick)
        {
            var kick = new MenuItem { Header = "Исключить из группы", Classes = { "danger" },
                Icon = new Glyph { Data = (Geometry)Application.Current!.FindResource("IcTrash")!, Width = 17, Height = 17 } };
            kick.Click += async (_, _) =>
            {
                if (await ConfirmAction.Show(this, "Исключить участника?", $"{member.Title} потеряет доступ к группе.", "Исключить")
                    && vm.SelectedChat?.Id == chat.Id)
                    vm.KickCommand.Execute(member);
            };
            menu.Items.Add(kick);
        }
        menu.Open(anchor);
    }
}

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace MessengerDesktop.Views.Dialogs;

public sealed class AccountsPage : ScrollViewer
{
    readonly ShellViewModel _vm;
    readonly StackPanel _rows = new() { Spacing = 3, Margin = new Thickness(0, 0, 5, 0) };
    readonly List<Bitmap> _avatars = [];
    CancellationTokenSource? _loads;

    public AccountsPage(ShellViewModel vm)
    {
        _vm = vm;
        Classes.Add("dialogScroll");
        AllowAutoHide = false;
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        Content = _rows;
        AttachedToVisualTree += (_, _) => LoadAccounts();
        DetachedFromVisualTree += (_, _) => ReleaseRows();
    }

    void LoadAccounts()
    {
        ReleaseRows();
        _loads = new CancellationTokenSource();
        IReadOnlyList<StoredAccount> accounts;
        try { accounts = _vm.SavedAccounts; }
        catch (Exception ex)
        {
            _vm.Error = "Не удалось прочитать список аккаунтов: " + ex.Message;
            accounts = [];
        }
        if (AccountStore.TakeLoadWarning() is { } warning)
            _vm.Error = AccountManager.JoinWarnings(_vm.Error, warning);

        var current = new StoredAccount(_vm.ThemeApi.ServerBase, _vm.CurrentUserId, _vm.UserTag.TrimStart('@'),
            _vm.AccountName, "", ServerFingerprint: _vm.ThemeApi.ServerFingerprint);
        var showServers = accounts.Any(account => AccountStore.NormalizeServer(account.Server) !=
            AccountStore.NormalizeServer(current.Server));
        AddAccountRow(current, active: true, showServers);
        foreach (var account in accounts.Where(account => account.Identity != current.Identity))
            AddAccountRow(account, active: false, showServers);

        _rows.Children.Add(new Border { Classes = { "workspaceDivider" }, Margin = new Thickness(0, 6, 0, 5) });
        var add = new Button
        {
            Classes = { "profileRow", "workspaceRow", "addAccount" },
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 10,
                Children = { AccountIcon("IcPlus", "AccentBrush"), new TextBlock { Text = "Добавить аккаунт", VerticalAlignment = VerticalAlignment.Center } }
            },
            Command = _vm.AddAccountCommand
        };
        AutomationProperties.SetName(add, "Добавить аккаунт");
        add.Bind(IsEnabledProperty, new Binding("!AccountOperationBusy") { Source = _vm });
        _rows.Children.Add(add);
        var deploy = new Button
        {
            Classes = { "profileRow", "workspaceRow" },
            Content = "Развернуть свой сервер"
        };
        deploy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window owner &&
                await new SelfHostingWindow().ShowDialog<string?>(owner) is { } address)
                _vm.RegisterOnDeployedServer(address);
        };
        deploy.Bind(IsEnabledProperty, new Binding("!AccountOperationBusy") { Source = _vm });
        _rows.Children.Add(deploy);
    }

    void AddAccountRow(StoredAccount account, bool active, bool showServers)
    {
        var (header, image, initials) = AccountHeader(account, active, showServers, _vm);
        if (active)
        {
            var selection = new Border { Child = header, Padding = new Thickness(8), CornerRadius = new CornerRadius(6) };
            selection.Bind(Border.BackgroundProperty, new DynamicResourceExtension("HoverFill"));
            _rows.Children.Add(selection);
        }
        else
        {
            var row = new Button
            {
                Classes = { "profileRow", "workspaceRow" },
                Command = _vm.SwitchAccountCommand,
                CommandParameter = account,
                Content = header
            };
            AutomationProperties.SetName(row, account.NeedsLogin ? $"Войти снова · @{account.Tag}" : $"Переключиться · @{account.Tag}");
            _rows.Children.Add(row);
        }
        if (ShouldLoadAccountAvatar(account, active) && _loads is { } loads)
            _ = LoadAccountAvatar(account, image, initials, _avatars, loads.Token);
    }

    void ReleaseRows()
    {
        _loads?.Cancel();
        _loads?.Dispose();
        _loads = null;
        _rows.Children.Clear();
        foreach (var avatar in _avatars) avatar.Dispose();
        _avatars.Clear();
    }

    internal static bool ShouldLoadAccountAvatar(StoredAccount account, bool active) =>
        !active && !account.NeedsLogin;

    static (Grid Header, Image Avatar, TextBlock Initials) AccountHeader(
        StoredAccount account, bool active, bool showServers, ShellViewModel vm)
    {
        var displayName = account.DisplayName ?? "";
        var tag = account.Tag ?? "";
        var avatarText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(displayName) ? new string(tag.Take(1).ToArray()).ToUpperInvariant() : new string(displayName.Trim().Take(1).ToArray()).ToUpperInvariant(),
            Classes = { "avatarText" },
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        avatarText.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("AccentBrush"));
        var avatar = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            ClipToBounds = true,
        };
        avatar.Bind(Border.BackgroundProperty, new DynamicResourceExtension("ChatSelectionBrush"));
        var image = new Image { Stretch = Avalonia.Media.Stretch.UniformToFill, IsVisible = active && vm.HasAvatar };
        if (active) image.Source = vm.Avatar;
        avatar.Child = new Panel { Children = { image, avatarText } };
        avatarText.IsVisible = !image.IsVisible;

        var lines = new StackPanel { Spacing = 2, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        lines.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(displayName) ? "@" + tag : displayName,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.IsNullOrWhiteSpace(displayName))
            lines.Children.Add(new TextBlock { Text = "@" + tag, Classes = { "caption" }, TextTrimming = TextTrimming.CharacterEllipsis });
        if (showServers)
        {
            var server = new TextBlock { Text = account.Server, Classes = { "caption" }, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(server, account.Server);
            lines.Children.Add(server);
        }
        if (active || account.NeedsLogin)
        {
            var status = new TextBlock { Text = active ? "Текущий аккаунт" : "Требуется вход", Classes = { "caption" } };
            status.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(active ? "AccentBrush" : "DangerBrush"));
            lines.Children.Add(status);
        }

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        header.Children.Add(avatar);
        var detail = new Border { Child = lines, Margin = new Thickness(10, 0), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        Grid.SetColumn(detail, 1);
        header.Children.Add(detail);
        var marker = AccountIcon(active ? "IcCheck" : "IcChevronRight", active ? "AccentBrush" : "LabelBrush");
        Grid.SetColumn(marker, 2);
        header.Children.Add(marker);
        return (header, image, avatarText);
    }

    static Glyph AccountIcon(string name, string color)
    {
        var icon = new Glyph
        {
            Data = (Geometry)Application.Current!.FindResource(name)!,
            Width = 17, Height = 17, VerticalAlignment = VerticalAlignment.Center
        };
        icon.Bind(Glyph.ForegroundProperty, new DynamicResourceExtension(color));
        return icon;
    }

    static async Task LoadAccountAvatar(
        StoredAccount account, Image image, TextBlock initials, List<Bitmap> owned, CancellationToken cancellationToken)
    {
        try
        {
            using var api = new MessengerClient(account.Server, account.Token, expectedFingerprint: account.ServerFingerprint);
            var bytes = await api.GetAvatar(account.UserId, cancellationToken);
            if (bytes is null) return;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested) return;
                if (!image.IsAttachedToVisualTree()) return;
                using var stream = new MemoryStream(bytes);
                var bitmap = Bitmap.DecodeToWidth(stream, 80);
                owned.Add(bitmap);
                image.Source = bitmap;
                image.IsVisible = true;
                initials.IsVisible = false;
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is HttpRequestException or ApiException or TaskCanceledException or IOException or ServerIdentityException)
        {
        }
    }
}

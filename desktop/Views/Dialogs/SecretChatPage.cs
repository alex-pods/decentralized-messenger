using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Messenger.SecretChats;
using MessengerDesktop.SecretChats;

namespace MessengerDesktop.Views.Dialogs;

internal sealed class SecretChatPage : UserControl
{
    readonly ShellViewModel _vm;
    readonly WorkspaceRoute _route;
    readonly StackPanel _body = new() { Spacing = 10, Margin = new Thickness(0, 0, 6, 8) };
    readonly TextBlock _error = new() { Name = "SecretChatError", Classes = { "authError" }, IsVisible = false };
    readonly TextBox _draft = new() { Name = "SecretComposer", Watermark = "Напишите сообщение…", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 100 };
    readonly Button _send = new() { Name = "SendSecretText", Classes = { "send" }, VerticalAlignment = VerticalAlignment.Bottom };
    readonly Grid _composer = new() { ColumnDefinitions = new("*,8,Auto"), IsVisible = false };
    readonly StackPanel _peer = new() { Spacing = 3, IsVisible = false, Margin = new Thickness(0, 0, 0, 10) };
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly ScrollViewer _scroll;
    readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    CancellationTokenSource? _lifetime;
    SecretLocalRoom? _renderedRoom;
    IReadOnlyList<SecretRoom>? _renderedList;
    SecretDevice[]? _devices;
    readonly SemaphoreSlim _work = new(1);
    bool _pendingAction;

    internal SecretChatPage(ShellViewModel vm, WorkspaceRoute route)
    {
        (_vm, _route) = (vm, route);
        _scroll = new ScrollViewer
        {
            Classes = { "dialogScroll" }, AllowAutoHide = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _body
        };
        var footer = new StackPanel { Spacing = 7, Children = { _error, _composer } };
        DockPanel.SetDock(footer, Dock.Bottom);
        DockPanel.SetDock(_peer, Dock.Top);
        Content = new DockPanel { Children = { _peer, footer, _scroll } };
        _composer.Children.Add(_draft);
        Grid.SetColumn(_send, 2);
        _composer.Children.Add(_send);
        _send.Content = new Glyph
        {
            Data = Application.Current!.FindResource("IcSend") as Geometry, Width = 18, Height = 18, StrokeWidth = 2.2
        };
        AutomationProperties.SetName(_send, "Отправить");
        ToolTip.SetTip(_send, "Отправить");
        AutomationProperties.SetName(_draft, "Сообщение в секретном чате");
        _draft.TextChanged += (_, _) => UpdateComposer();
        _draft.AddHandler(InputElement.KeyDownEvent, OnDraftKeyDown, RoutingStrategies.Tunnel);
        _send.Click += async (_, _) => await Send();
        _timer.Tick += async (_, _) => await Run(Refresh, interactive: false);
        AttachedToVisualTree += async (_, _) =>
        {
            _lifetime = new CancellationTokenSource();
            await Run(Refresh, interactive: false);
            if (_lifetime != null) _timer.Start();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _timer.Stop();
            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = null;
        };
    }

    SecretChatClient Client => _vm.Secrets ?? throw new InvalidOperationException("Секретные чаты недоступны на этом устройстве.");

    void OnDraftKeyDown(object? sender, KeyEventArgs key)
    {
        if (!ComposerKeys.IsSend(_draft, key)) return;
        key.Handled = true;
        if (CanSendDraft) _ = Send();
    }

    async Task Run(Func<CancellationToken, Task> action, bool interactive = true)
    {
        if (_lifetime == null || interactive && _pendingAction) return;
        var token = _lifetime.Token;
        var acquired = false;
        if (interactive) _pendingAction = true;
        try
        {
            if (interactive)
            {
                await _work.WaitAsync(token);
                acquired = true;
            }
            else if (!_work.Wait(0)) return;
            else acquired = true;
            await action(token);
            token.ThrowIfCancellationRequested();
            SetError(null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or ApiException or IOException or CryptographicException or
            ObjectDisposedException or InvalidOperationException or JsonException or OperationCanceledException or ServerIdentityException)
        {
            if (!token.IsCancellationRequested)
                SetError(ex is HttpRequestException or OperationCanceledException ? "Сервер недоступен. Повторим подключение." : ex.Message);
        }
        finally
        {
            if (acquired) _work.Release();
            if (interactive) _pendingAction = false;
            if (_lifetime != null) UpdateComposer();
        }
    }

    async Task Refresh(CancellationToken ct)
    {
        switch (_route.Page)
        {
            case WorkspacePage.SecretInvite:
                await BuildInvite(ct);
                break;
            case WorkspacePage.SecretChats:
                await BuildList(ct);
                break;
            case WorkspacePage.SecretRoom:
                var room = Client.Rooms.FirstOrDefault(item => item.Id == _route.UserId)
                    ?? throw new InvalidOperationException("Секретный чат недоступен.");
                await FetchName(room.Peer(Client.DeviceId).UserId, ct);
                if (Client.Cached(room.Id) is { } cached) BuildRoom(cached);
                if (room.Active)
                {
                    var fresh = await Client.Sync(room.Id, ct);
                    ct.ThrowIfCancellationRequested();
                    BuildRoom(fresh);
                }
                break;
        }
    }

    async Task BuildInvite(CancellationToken ct)
    {
        var peerId = _route.UserId!;
        await FetchName(peerId, ct);
        var devices = await Client.Devices(peerId, ct);
        ct.ThrowIfCancellationRequested();
        if (_devices is { } previous && previous.SequenceEqual(devices)) return;
        _devices = devices;
        _body.Children.Clear();
        _body.Children.Add(Heading(NameOf(peerId)));
        if (devices.Length == 0)
        {
            _body.Children.Add(Note("У собеседника пока нет установки Desktop с поддержкой секретных чатов."));
            return;
        }
        _body.Children.Add(Note(devices.Length == 1
            ? "Приглашение появится на этой установке."
            : "Выберите установку, на которой собеседник примет приглашение."));
        var options = new StackPanel { Spacing = 4 };
        SecretDevice? selected = devices.Length == 1 ? devices[0] : null;
        var send = Action("SendSecretInvite", "Отправить приглашение", primary: true);
        send.IsEnabled = selected != null;
        foreach (var device in devices)
        {
            var option = new RadioButton
            {
                Classes = { "workspaceChoice" }, Content = device.Label, GroupName = "SecretRecipientDevice",
                IsChecked = device == selected
            };
            option.IsCheckedChanged += (_, _) =>
            {
                if (option.IsChecked == true) { selected = device; send.IsEnabled = true; }
            };
            options.Children.Add(option);
        }
        send.Click += async (_, _) => await Run(async token =>
        {
            if (selected == null) return;
            var room = await Client.Invite(selected, token);
            token.ThrowIfCancellationRequested();
            _vm.OpenCreatedSecretChat(_route, room.Id);
        });
        _body.Children.Add(options);
        _body.Children.Add(send);
    }

    async Task BuildList(CancellationToken ct)
    {
        var list = Client.Rooms;
        if (_renderedList != null && _renderedList.SequenceEqual(list)) return;
        foreach (var room in list) await FetchName(room.Peer(Client.DeviceId).UserId, ct);
        ct.ThrowIfCancellationRequested();
        _renderedList = list;
        _body.Children.Clear();
        if (list.Count == 0) _body.Children.Add(Note("Секретных чатов пока нет."));
        foreach (var room in list)
        {
            var peer = room.Peer(Client.DeviceId);
            var status = room.Active ? peer.Label : !room.Accepted ? Client.IsOwner(room) ? "Приглашение отправлено" : "Новое приглашение" : "Сверка кода";
            var row = new Button
            {
                Name = "OpenSecretRoom", Classes = { "workspaceRow" },
                Content = new StackPanel { Spacing = 3, Children =
                    { new TextBlock { Text = NameOf(peer.UserId), FontWeight = FontWeight.Medium }, Note(status) } }
            };
            row.Click += (_, _) => _vm.NavigateWorkspace(WorkspacePage.SecretRoom, room.Id);
            _body.Children.Add(row);
        }
    }

    void BuildRoom(SecretLocalRoom local)
    {
        if (ReferenceEquals(_renderedRoom, local)) return;
        var previousMessages = _renderedRoom?.Messages;
        _renderedRoom = local;
        var room = local.Remote;
        var peer = room.Peer(Client.DeviceId);
        var active = room.Active && Client.HasVerified(room);
        _body.Children.Clear();
        _peer.Children.Clear();
        _peer.IsVisible = active;
        var identity = active ? _peer : _body;
        identity.Children.Add(Heading(NameOf(peer.UserId)));
        identity.Children.Add(Note(peer.Label));
        _body.VerticalAlignment = active ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        if (!room.Accepted)
        {
            _body.Children.Add(Note(Client.IsOwner(room)
                ? "Ожидаем, пока собеседник примет приглашение."
                : "Собеседник приглашает вас в секретный чат."));
            if (!Client.IsOwner(room))
            {
                var accept = Action("AcceptSecretChat", "Принять приглашение", true);
                accept.Click += async (_, _) => await Run(async ct =>
                {
                    await Client.Accept(room.Id, ct);
                    ct.ThrowIfCancellationRequested();
                    BuildRoom(Client.Cached(room.Id)!);
                });
                _body.Children.Add(accept);
            }
        }
        else if (!room.Active || !Client.HasVerified(room))
        {
            _body.Children.Add(Note("Сверьте этот код лично или через другой канал связи."));
            _body.Children.Add(new SelectableTextBlock
            {
                Name = "SecretVerificationCode", Text = Client.Code(room), TextWrapping = TextWrapping.Wrap,
                FontFamily = FontFamily.Parse("monospace"), FontSize = 17, Margin = new Thickness(0, 4)
            });
            var confirmed = Client.IsOwner(room) ? room.InitiatorConfirmed : room.RecipientConfirmed;
            if (confirmed && Client.HasVerified(room)) _body.Children.Add(Note("Ожидаем подтверждение собеседника."));
            else
            {
                var verify = Action("VerifySecretChat", "Код совпадает", true);
                verify.Click += async (_, _) => await Run(async ct =>
                {
                    await Client.Verify(room.Id, ct);
                    ct.ThrowIfCancellationRequested();
                    await Refresh(ct);
                });
                _body.Children.Add(verify);
            }
        }
        else
        {
            if (local.RejectedPacket) _body.Children.Add(Note("Одно из сообщений не прошло проверку подлинности."));
            if (local.Session == null) _body.Children.Add(Note("Устанавливаем шифрование…"));
            else if (local.Messages.Length == 0 && local.Pending == null) _body.Children.Add(Note("Сообщений пока нет."));
            foreach (var line in local.Messages.OrderBy(message => message.Sequence))
                _body.Children.Add(Bubble(line.Text, line.Mine, MessageMapper.FormatTime(line.SentAt)));
            if (local.Pending is { } pending) _body.Children.Add(Bubble(pending.Text, true, "В очереди"));
            if (!ReferenceEquals(previousMessages, local.Messages))
                Dispatcher.UIThread.Post(_scroll.ScrollToEnd, DispatcherPriority.Background);
        }
        UpdateComposer();
    }

    async Task Send() => await Run(async ct =>
    {
        var text = _draft.Text?.Trim() ?? "";
        var id = _route.UserId!;
        await Client.Queue(id, text, ct);
        _draft.Clear();
        BuildRoom(Client.Cached(id)!);
        await Refresh(ct);
    });

    void UpdateComposer()
    {
        _composer.IsVisible = _renderedRoom is { Remote.Active: true, Session: not null } &&
            _vm.Secrets?.HasVerified(_renderedRoom.Remote) == true;
        _send.IsEnabled = CanSendDraft;
    }

    bool CanSendDraft => _composer.IsVisible && _renderedRoom?.Pending == null &&
        !string.IsNullOrWhiteSpace(_draft.Text) && Encoding.UTF8.GetByteCount(_draft.Text) <= 2000;

    async Task FetchName(string id, CancellationToken ct)
    {
        if (_names.ContainsKey(id)) return;
        try
        {
            var profile = await _vm.ThemeApi.GetUser(id, ct);
            _names[id] = string.IsNullOrWhiteSpace(profile.DisplayName) ? "@" + profile.Tag : profile.DisplayName;
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            _names[id] = _vm.KnownContactName(id) ?? "Собеседник";
        }
    }

    string NameOf(string id) => _names.GetValueOrDefault(id) ?? "Собеседник";
    void SetError(string? error) { _error.Text = error; _error.IsVisible = error != null; }
    static TextBlock Heading(string text) => new() { Text = text, Classes = { "workspaceIdentity" }, TextWrapping = TextWrapping.Wrap };
    static TextBlock Note(string? text) => new() { Text = text, Classes = { "secondary" }, TextWrapping = TextWrapping.Wrap };
    static Button Action(string name, string title, bool primary) => new()
    {
        Name = name, Content = title, Classes = { primary ? "primary" : "secondaryAction" },
        HorizontalAlignment = HorizontalAlignment.Left
    };

    static Border Bubble(string text, bool mine, string? time)
    {
        var border = new Border
        {
            Classes = { "bubble" }, Padding = new Thickness(11, 6), Margin = new Thickness(mine ? 32 : 0, 0, mine ? 0 : 32, 0),
            MaxWidth = 620, HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Child = new StackPanel { Spacing = 4, Children =
                {
                    new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = time, Classes = { "caption" }, HorizontalAlignment = HorizontalAlignment.Right }
                } }
        };
        border.Classes.Set("mine", mine);
        border.Bind(Border.BorderBrushProperty, new DynamicResourceExtension(mine ? "BubbleMineEdge" : "BubbleTheirsEdge"));
        return border;
    }
}

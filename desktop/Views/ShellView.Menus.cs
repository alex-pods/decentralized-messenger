using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace MessengerDesktop.Views;

public partial class ShellView
{
    async void OnReplyQuoteClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not { } vm) return;
        var target = sender is Control { DataContext: MessageItem quote } ? quote.ReplyToId : vm.ReplyTo?.Id;
        if (target is { } id) await vm.JumpToReply(id);
        e.Handled = true;
    }

    async void OnChatInfoClick(object? sender, RoutedEventArgs e)
    {
        if (_vm?.SelectedChat is not { } chat) return;
        if (!chat.IsGroup && chat.AvatarUserId is { } userId)
            _vm.NavigateWorkspace(WorkspacePage.Contact, userId);
        else await _vm.ShowMembersCommand.ExecuteAsync(null);
    }

    void OnChatMenuClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button anchor || _vm is not { HasChat: true } vm) return;
        var menu = CreateMenu();
        menu.Items.Add(ActionItem(vm.IsGroup ? "Сведения о группе" : "Сведения о чате", "IcInfo", vm.ShowMembersCommand));
        if (vm.HasPins)
            menu.Items.Add(ActionItem("Закреплённые сообщения", "IcPinnedList", vm.ShowPinListCommand));
        if (vm.RelayAvailable)
        {
            var relay = ActionItem(vm.RelayArmed ? "Вернуться к обычной отправке" : "Отправлять без хранения",
                "IcZap", vm.ToggleRelayCommand);
            relay.IsEnabled = vm.CanToggleRelay;
            menu.Items.Add(relay);
        }
        anchor.ContextMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(anchor.ContextMenu, menu)) anchor.ContextMenu = null;
        };
        menu.Open(anchor);
    }

    void OnSenderProfileClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null && sender is Control { DataContext: MessageItem message })
            _vm.NavigateWorkspace(WorkspacePage.Contact, message.SenderId);
        e.Handled = true;
    }

    void OnActivityProfileClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: GroupActivityLine { Event.UserId: { } userId } })
            _vm?.NavigateWorkspace(WorkspacePage.Contact, userId);
        e.Handled = true;
    }

    static Glyph MenuIcon(string name) => new()
    {
        Data = (Geometry)Application.Current!.FindResource(name)!, Width = 17, Height = 17
    };

    internal static MenuItem ActionItem(string title, string icon, ICommand command, object? parameter = null) => new()
    {
        Header = title,
        Command = command,
        CommandParameter = parameter,
        Icon = MenuIcon(icon)
    };

    internal static ContextMenu CreateMenu()
    {
        var menu = new ContextMenu();
        menu.Bind(ContextMenu.BackgroundProperty, new DynamicResourceExtension("RaisedBrush"));
        menu.Bind(ContextMenu.ForegroundProperty, new DynamicResourceExtension("InkBrush"));
        return menu;
    }

    void OnNewConversation(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor || _vm == null) return;
        var menu = CreateMenu();
        menu.Items.Add(ActionItem("Новый личный чат", "IcCompose", _vm.ShowDirectCommand));
        menu.Items.Add(ActionItem("Новая группа", "IcGroup", _vm.ShowGroupCommand));
        menu.Open(anchor);
    }

    void OnMessageContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Control { DataContext: MessageItem message } anchor)
        {
            OpenMessageMenu(anchor, message);
            e.Handled = true;
        }
    }

    void OnMessageMenuClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MessageItem message } anchor)
            OpenMessageMenu(anchor, message);
        e.Handled = true;
    }

    internal ContextMenu? ActiveMessageMenu { get; private set; }

    public void OpenMessageMenu(Control anchor, MessageItem message)
    {
        if (_vm is not { } vm) return;
        ActiveMessageMenu?.Close();
        vm.SelectedMessage = message;
        var menu = CreateMenu();
        ActiveMessageMenu = menu;
        menu.Closed += (_, _) => { if (ActiveMessageMenu == menu) ActiveMessageMenu = null; };
        if (!message.IsDeleted && !message.IsRelayed)
        {
            var reactions = new ReactionPicker(compact: true) { Width = 176 };
            reactions.MarkSelected(message.MyReactions.Contains);
            reactions.Picked += emoji =>
            {
                if (_vm == vm && vm.SelectedMessage == message) vm.ToggleReactionCommand.Execute(emoji);
                menu.Close();
            };
            var reactionEntry = new MenuItem { Header = reactions };
            Avalonia.Automation.AutomationProperties.SetName(reactionEntry, "Реакции");
            reactionEntry.KeyDown += (_, e) =>
            {
                if (e.Source != reactionEntry || e.Key is not (Key.Right or Key.Enter or Key.Space)) return;
                reactions.Choices[0].Focus();
                e.Handled = true;
            };
            menu.Items.Add(reactionEntry);
            menu.Items.Add(new Separator());
            menu.Items.Add(ActionItem("Ответить", "IcReply", _vm.ReplyCommand));
        }
        if (!message.IsDeleted && (!message.IsNotStored || message.IsRelayed))
        {
            var copy = new MenuItem { Header = "Копировать текст", Icon = MenuIcon("IcCopy") };
            copy.Click += async (_, _) =>
            {
                try { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(message.Text); }
                catch { if (_vm != null) _vm.Error = "Не удалось скопировать текст"; }
            };
            menu.Items.Add(copy);
            if (!string.IsNullOrWhiteSpace(message.Text))
            {
                var translate = new MenuItem { Header = "Перевести", Icon = MenuIcon("IcLanguages") };
                translate.Click += async (_, _) =>
                {
                    if (_vm != vm || message.IsDeleted || (message.IsNotStored && !message.IsRelayed) ||
                        string.IsNullOrWhiteSpace(message.Text) ||
                        TopLevel.GetTopLevel(this) is not Window owner) return;
                    menu.Close();
                    await Dialogs.MessageTranslationWindow.ShowAsync(owner, message.Text);
                };
                menu.Items.Add(translate);
            }
        }
        AddAttachmentActions(menu, message);
        if (_vm.CanForward) menu.Items.Add(ActionItem("Переслать", "IcForward", _vm.ShowForwardCommand));
        if (_vm.CanEdit) menu.Items.Add(ActionItem("Редактировать", "IcEdit", _vm.BeginEditCommand));
        if (_vm.CanPinLocally) menu.Items.Add(ActionItem(_vm.LocalPinActionLabel, "IcDevice", _vm.ToggleLocalPinCommand));
        if (_vm.CanPin && !_vm.SelectedIsPinned) menu.Items.Add(ActionItem(_vm.PinActionLabel, "IcPin", _vm.TogglePinCommand));
        else if (_vm.CanPin)
        {
            var unpin = new MenuItem { Header = _vm.PinActionLabel, Icon = MenuIcon("IcPinOff") };
            unpin.Click += async (_, _) =>
            {
                var vm = _vm;
                var chatId = vm?.SelectedChat?.Id;
                if (vm != null && await PinnedMessagesView.ConfirmSharedUnpin(this) && vm.SelectedChat?.Id == chatId &&
                    vm.SelectedMessage == message && vm.SelectedIsPinned)
                    await vm.TogglePinCommand.ExecuteAsync(null);
            };
            menu.Items.Add(unpin);
        }
        if (menu.Items.Count != 0) menu.Items.Add(new Separator());
        menu.Items.Add(ActionItem(message.IsRelayed ? "Убрать из переписки" : "Удалить у меня", "IcTrash", _vm.DeleteForMeCommand));
        if (_vm.CanDeleteEveryone)
        {
            var delete = new MenuItem { Header = "Удалить у всех", Icon = MenuIcon("IcTrash"), Classes = { "danger" } };
            delete.Click += async (_, _) =>
            {
                if (await Dialogs.ConfirmAction.Show(this, "Удалить сообщение у всех?", "Сообщение исчезнет у всех участников. Отменить это действие нельзя.", "Удалить у всех") && _vm?.SelectedMessage == message)
                    _vm.DeleteForEveryoneCommand.Execute(null);
            };
            menu.Items.Add(delete);
        }
        menu.Open(anchor);
    }

}

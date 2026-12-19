using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;

using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using MessengerDesktop.Settings;

namespace MessengerDesktop.Views;

public partial class ShellView : UserControl
{
    ShellViewModel? _vm;
    ListBox? _log;
    ScrollViewer? _logScroll;
    bool _listHooked;

    public ShellView()
    {
        InitializeComponent();
        ChatSearch.AddHandler(InputElement.KeyDownEvent, OnChatSearchKeyDown, RoutingStrategies.Tunnel);
        SidebarResults.AddHandler(InputElement.KeyDownEvent, OnSearchResultKeyDown, RoutingStrategies.Tunnel);
        SizeChanged += (_, _) => UpdateNavigation();
        AttachedToVisualTree += (_, _) => UpdateNavigation();
        DataContextChanged += (_, _) => { CancelAttachmentSaves(); Hook(); };
        ChatList.SelectionChanged += (_, _) =>
        {
            if (_filtering || ChatList.SelectedItem is not ChatItem chat || chat.Id == _vm?.SelectedChat?.Id) return;
            OpenFromSearch(chat);
        };
        ChatList.AddHandler(InputElement.TappedEvent, OnChatTapped, RoutingStrategies.Bubble, handledEventsToo: true);
        AttachedToVisualTree += (_, _) => EnsureLogHooks();
        DetachedFromVisualTree += (_, _) => TeardownLogHooks();
        DetachedFromVisualTree += (_, _) => CancelSidebarSearch();
        DetachedFromVisualTree += (_, _) => CancelAttachmentSaves();
        AttachedToVisualTree += (_, _) => SyncAttachmentComposer();
        DetachedFromVisualTree += (_, _) => _attachmentComposeView?.Dispose();
        this.FindControl<ListBox>("Log")?.AddHandler(InputElement.PointerPressedEvent, OnLogPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, DismissEmojiOnOutsidePress, RoutingStrategies.Tunnel);
        ComposerInput.AddHandler(InputElement.KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        ComposerInput.AddHandler(InputElement.KeyDownEvent, OnComposerPaste, RoutingStrategies.Tunnel);
        AttachedToVisualTree += (_, _) => { AppPreferences.Changed += UpdateSendHint; UpdateSendHint(); };
        DetachedFromVisualTree += (_, _) => AppPreferences.Changed -= UpdateSendHint;
    }

    void UpdateSendHint() => ToolTip.SetTip(SendButton,
        AppPreferences.Current.SendMode == SendMode.Enter ? "Отправить · Enter" : "Отправить · Ctrl+Enter / ⌘Enter");

    void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm == null || !ComposerKeys.IsSend(ComposerInput, e)) return;
        e.Handled = true;
        if (_vm.CanSendDraft && _vm.SendCommand.CanExecute(null)) _vm.SendCommand.Execute(null);
    }

    void OnSettingsClick(object? sender, RoutedEventArgs e)
    {
        _vm?.NavigateWorkspace(WorkspacePage.Settings);
    }

    void OnOverlayPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm?.OverlayOpen != true || e.Source != sender ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _vm.CloseOverlayCommand.Execute(null);
        e.Handled = true;
    }

    void OnShellKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0 && _vm is { HasChat: true } searchVm)
        {
            searchVm.OpenMessageSearchCommand.Execute(null);
            if (searchVm.Overlay == ShellViewModel.MessageSearchOverlay) MessageSearchPanel.FocusQuery();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.K && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0 &&
            _vm is { OverlayOpen: false } vm)
        {
            if (vm.Workspace is { } workspace && !ReferenceEquals(_sidebarSearchWorkspace, workspace))
            {
                _sidebarSearchWorkspace = workspace;
                _sidebarSearchOrigin = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
            }
            if (vm.Workspace == null) _showChats = true;
            UpdateNavigation();
            ChatSearch.Focus();
            e.Handled = true;
        }
        if (e.Key == Key.Escape && _vm != null)
        {
            if (EmojiPanel.IsVisible) CloseEmojiPicker();
            else if (_vm.OverlayOpen) _vm.CloseOverlayCommand.Execute(null);
            else if (_vm.ShowingPinnedMessages) _vm.ClosePinListCommand.Execute(null);
            else if (_vm.Workspace != null) _vm.BackWorkspace();
            else if (_vm.HasComposeHint) _vm.CancelComposeCommand.Execute(null);
            else _vm.SelectedMessage = null;
            e.Handled = true;
        }
    }

    bool _showChats = true;
    string? _presentedChatId;
    const double ChatSidebarWidth = 300;

    void OnShowChats(object? sender, RoutedEventArgs e)
    {
        _showChats = true;
        UpdateNavigation();
    }

    void UpdateNavigation()
    {
        bool narrow = Bounds.Width < 780;
        ComposerInput.MaxHeight = Math.Clamp(Bounds.Height * .24, 112, 160);
        UpdateOverlayLayout();
        var sidebarWidth = narrow ? 0 : ChatSidebarWidth;
        UpdateWorkspaceFrame(narrow, sidebarWidth);
        ShellGrid.ColumnDefinitions = narrow
            ? new ColumnDefinitions("*")
            : new ColumnDefinitions { new(sidebarWidth, GridUnitType.Pixel), new(1, GridUnitType.Star) };
        Grid.SetColumn(ChatSidebar, 0);
        Grid.SetColumn(ScreenBay, narrow ? 0 : 1);
        var showList = _visiblePage == null ? _showChats : ReferenceEquals(_visiblePage, _sidebarSearchWorkspace);
        ChatSidebar.IsVisible = !narrow || showList;
        ScreenBay.IsVisible = !narrow || !showList;
        BackToChats.IsVisible = narrow;
    }

    void UpdateOverlayLayout()
    {
        var compactSheet = Bounds.Width < 480;
        var forwarding = _vm?.Overlay == "forward";
        var inset = compactSheet ? 12 : 20;
        var upperInset = forwarding && Bounds.Height >= 520 ? Math.Clamp(Bounds.Height * .16, 20, 144) : inset;
        OverlaySheet.Margin = new Thickness(inset, upperInset, inset, inset);
        OverlaySheet.Padding = new Thickness(compactSheet ? 16 : 20);
        OverlaySheet.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        OverlaySheet.VerticalAlignment = _vm?.Overlay is "images" or "media" or ShellViewModel.ImageComposerOverlay or ShellViewModel.AttachmentComposerOverlay ? Avalonia.Layout.VerticalAlignment.Bottom :
            forwarding ? Avalonia.Layout.VerticalAlignment.Top : Avalonia.Layout.VerticalAlignment.Center;
        OverlaySheet.MaxWidth = _vm?.Overlay switch
        {
            "direct" => 384,
            "group" => 428,
            "forward" => 442,
            "images" => 560,
            "media" => 640,
            ShellViewModel.ImageComposerOverlay => 560,
            ShellViewModel.AttachmentComposerOverlay => 560,
            _ => 420
        };
        OverlaySheet.MaxHeight = Math.Clamp(Bounds.Height - OverlaySheet.Margin.Top - OverlaySheet.Margin.Bottom, 100, 680);
    }

    bool _filtering;

    void OnChatFilterChanged(object? sender, TextChangedEventArgs e) => UpdateSidebarSearch();

    void OnClearChatSearch(object? sender, RoutedEventArgs e)
    {
        ChatSearch.Clear();
        ChatSearch.Focus();
    }

    void OnChatSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.Enter)
        {
            if (SearchResultKeys.IsComposing(ChatSearch) || e.KeyModifiers != KeyModifiers.None) return;
            UpdateSidebarSearch();
        }
        if (e.Key == Key.Escape && (_sidebarSearchWorkspace != null || !string.IsNullOrEmpty(ChatSearch.Text)))
            DismissSidebarQuery();
        else if (!string.IsNullOrEmpty(_sidebarQuery) && e.Key is Key.Down or Key.Enter)
        {
            if (e.Key == Key.Enter) SubmitSidebarSearch();
            else SearchResultKeys.Focus(SearchResultButtons().FirstOrDefault());
        }
        else if (e.Key == Key.Down && ChatList.Items.Count > 0)
        {
            ChatList.ScrollIntoView(0);
            if (ChatList.ContainerFromIndex(0) is not { } row) return;
            row.Focus();
        }
        else return;
        e.Handled = true;
    }

    void OpenFromSearch(ChatItem chat)
    {
        if (_vm is { } vm)
        {
            vm.ResetWorkspace();
            vm.ClosePinListCommand.Execute(null);
            vm.SelectedChat = chat;
        }
        _showChats = false;
        UpdateNavigation();
    }

    void OnChatTapped(object? sender, TappedEventArgs e)
    {
        if ((_visiblePage == null && (Bounds.Width >= 780 || !_showChats)) || e.Source is not Visual source) return;
        var row = source as ListBoxItem ?? source.FindAncestorOfType<ListBoxItem>();
        if (row?.DataContext is ChatItem chat && ReferenceEquals(chat, _vm?.SelectedChat))
            OpenFromSearch(chat);
    }

    void FilterChats()
    {
        if (_vm == null) return;
        _filtering = true;
        try
        {
            if (!ChatList.Items.SequenceEqual(_vm.Chats)) ChatList.ItemsSource = _vm.Chats.ToArray();
            ChatList.SelectedItem = _vm.Chats.Contains(_vm.SelectedChat!) ? _vm.SelectedChat : null;
            UpdateSidebarResults();
        }
        finally { _filtering = false; }
    }

    void OnChatsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => FilterChats();

    void OnShellPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.SelectedChat) or nameof(ShellViewModel.Workspace) or nameof(ShellViewModel.OverlayOpen))
            EmojiPanel.IsVisible = false;
        if (e.PropertyName == nameof(ShellViewModel.SelectedChat)) CancelAttachmentSaves();
        if (e.PropertyName == nameof(ShellViewModel.AttachmentComposer)) SyncAttachmentComposer();
        if (e.PropertyName == nameof(ShellViewModel.Overlay)) UpdateOverlayLayout();
        if (e.PropertyName == nameof(ShellViewModel.IsViewingSearchContext)) UpdateLatestMessages();
        if (e.PropertyName is nameof(ShellViewModel.ChatListLoading) or nameof(ShellViewModel.ChatListError))
            UpdateSidebarResults();
        if (e.PropertyName is nameof(ShellViewModel.ShowingPinnedMessages) or nameof(ShellViewModel.Workspace))
        {
            if (!ReferenceEquals(_sidebarSearchWorkspace, _vm?.Workspace))
            {
                _sidebarSearchWorkspace = null;
                _sidebarSearchOrigin = null;
            }
            PresentWorkspace();
        }
        if (e.PropertyName == nameof(ShellViewModel.OverlayOpen))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_vm?.OverlayOpen == true)
                {
                    if (_vm.Overlay == ShellViewModel.ImageComposerOverlay && PhotoComposerPanel.FocusFirstAction()) return;
                    if (_vm.Overlay == ShellViewModel.MessageSearchOverlay) { MessageSearchPanel.FocusQuery(); return; }
                    if (_vm.Overlay == ShellViewModel.AttachmentComposerOverlay && _attachmentComposeView?.FocusFirstAction() == true) return;
                    var target = _vm.Overlay is "direct" or "group" or "forward"
                        ? OverlaySheet.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(c => c.IsEffectivelyVisible && c.IsEffectivelyEnabled)
                        : null;
                    if (target != null) target.Focus();
                    else OverlaySheet.GetVisualDescendants().OfType<Button>().FirstOrDefault(c => c.IsEffectivelyVisible)?.Focus();
                    OverlayScroll.ScrollToHome();
                }
                else if (WorkspaceBack.IsEffectivelyVisible) WorkspaceBack.Focus();
                else ComposerInput.Focus();
            }, DispatcherPriority.Loaded);
        }
        if (e.PropertyName == nameof(ShellViewModel.SelectedChat))
        {
            FilterChats();
            var chatId = _vm?.SelectedChat?.Id;
            if (chatId != _presentedChatId) ResetHistoryViewport();
            if (chatId != _presentedChatId) _showChats = chatId == null;
            _presentedChatId = chatId;
            UpdateNavigation();
        }
        if ((e.PropertyName == nameof(ShellViewModel.IsOpeningChat) && _vm?.IsOpeningChat == false) ||
            e.PropertyName == nameof(ShellViewModel.HasOlderTimeline))
            QueueHistoryCheck();
    }

    void Hook()
    {
        EmojiPanel.IsVisible = false;
        CancelSidebarSearch();
        if (_vm != null)
        {
            _vm.Chats.CollectionChanged -= OnChatsChanged;
            _vm.PropertyChanged -= OnShellPropertyChanged;
            _vm.ScrollToEnd -= Scroll;
            _vm.ConversationOpened -= ShowOpenedConversation;
            _vm.ScrollToMessage -= ScrollTo;
            _vm.HistoryPrepending -= CaptureHistoryAnchor;
            _vm.HistoryPrepended -= RestoreHistoryAnchor;
        }
        ResetHistoryViewport();
        _chatPosition = null;
        _workspaceViews.Clear();
        _vm = DataContext as ShellViewModel;
        SyncAttachmentComposer();
        _presentedChatId = _vm?.SelectedChat?.Id;
        _showChats = _presentedChatId == null;
        if (_vm != null)
        {
            _vm.Chats.CollectionChanged += OnChatsChanged;
            _vm.PropertyChanged += OnShellPropertyChanged;
            FilterChats();
            UpdateSidebarSearch();
            _vm.ScrollToEnd += Scroll;
            _vm.ConversationOpened += ShowOpenedConversation;
            _vm.ScrollToMessage += ScrollTo;
            _vm.HistoryPrepending += CaptureHistoryAnchor;
            _vm.HistoryPrepended += RestoreHistoryAnchor;
            PresentWorkspace();
        }
        EnsureLogHooks();
        UpdateNavigation();
    }

    void ShowOpenedConversation()
    {
        _showChats = false;
        UpdateNavigation();
        ComposerInput.Focus();
    }

    void EnsureLogHooks()
    {
        _log ??= this.FindControl<ListBox>("Log");
        if (_log == null) return;

        if (!_listHooked)
        {
            // ScrollViewer внутри шаблона пересоздаётся при IsVisible/HasChat —
            // bubbling с ListBox живёт стабильно.
            _log.AddHandler(ScrollViewer.ScrollChangedEvent, OnLogScrollChanged, RoutingStrategies.Bubble, handledEventsToo: true);
            _log.AddHandler(InputElement.PointerWheelChangedEvent, OnHistoryWheel, RoutingStrategies.Tunnel, handledEventsToo: true);
            _log.TemplateApplied += OnLogTemplateApplied;
            _listHooked = true;
        }

        BindLogScrollViewer();
    }

    void OnLogTemplateApplied(object? sender, TemplateAppliedEventArgs e) => BindLogScrollViewer();

    void OnTimelineSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_restoringHistory || !ReferenceEquals(e.Source, sender) ||
            _vm is not { } vm || sender is not ListBox list) return;
        vm.SelectedMessage = list.SelectedItem as MessageItem;
        if (list.SelectedItem is GroupActivityLine)
            list.SetCurrentValue(ListBox.SelectedItemProperty, null);
        else OnLogSelectionChanged(sender, e);
    }

    void BindLogScrollViewer()
    {
        if (_log == null) return;
        var sv = _log.FindDescendantOfType<ScrollViewer>();
        if (ReferenceEquals(sv, _logScroll)) return;
        _logScroll = sv;
    }

    void TeardownLogHooks()
    {
        ResetHistoryViewport();
        _logScroll = null;
        if (_listHooked && _log != null)
        {
            _log.RemoveHandler(ScrollViewer.ScrollChangedEvent, OnLogScrollChanged);
            _log.RemoveHandler(InputElement.PointerWheelChangedEvent, OnHistoryWheel);
            _log.TemplateApplied -= OnLogTemplateApplied;
            _listHooked = false;
        }
        _log = null;
    }

    void OnLogScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        BindLogScrollViewer();
        if (_visiblePage != null || !ReferenceEquals(e.Source, _logScroll) ||
            _restoringHistory || _scrolling) return;
        var positionChanged = e.OffsetDelta.Y != 0 && e.ExtentDelta.Y == 0 && e.ViewportDelta.Y == 0;
        if (positionChanged) _followLatest = IsNearBottom();
        // A pin jump adjusts _followLatest from the resulting viewport in ScrollTo.
        // The pin strip's debounce must not block layout changes after the reader scrolls back down.
        if ((e.ViewportDelta.Y != 0 || e.ExtentDelta.Y > 0) && _followLatest)
            Scroll(force: false);
        Dispatcher.UIThread.Post(SyncPinFromViewport, DispatcherPriority.Background);
        if (positionChanged || _vm?.OlderHistoryLoadFailed != true) QueueHistoryCheck();
    }

    void SyncPinFromViewport()
    {
        UpdateLatestMessages();
        if (_visiblePage != null || _vm == null || !_vm.HasPins || _vm.Messages.Count == 0) return;
        var list = _log ?? this.FindControl<ListBox>("Log");
        if (list == null) return;

        MessageItem? lastVisible = null;
        var bestBottom = double.MinValue;
        var viewport = _logScroll?.FindDescendantOfType<ScrollContentPresenter>();
        if (viewport == null) return;
        var viewH = viewport.Bounds.Height;
        foreach (var c in list.GetVisualDescendants().OfType<ListBoxItem>())
        {
            var topLeft = c.TranslatePoint(new Point(0, 0), viewport);
            if (topLeft == null) continue;
            var y = topLeft.Value.Y;
            var bottom = y + c.Bounds.Height;
            if (bottom <= 0 || y >= viewH) continue;
            if (bottom <= bestBottom) continue;
            if (c.Content is not MessageItem message) continue;
            bestBottom = bottom;
            lastVisible = message;
        }

        if (lastVisible != null)
            _vm.SyncPinToVisible(lastVisible);
    }

    void Scroll(bool force)
    {
        var vm = _vm;
        var chatId = vm?.SelectedChat?.Id;
        var generation = _viewportGeneration;
        Dispatcher.UIThread.Post(() =>
        {
            if (vm == null || !ReferenceEquals(vm, _vm) || chatId == null ||
                vm.SelectedChat?.Id != chatId || generation != _viewportGeneration ||
                _visiblePage != null || vm.Timeline.Count == 0 || _restoringHistory ||
                vm.IsViewingSearchContext ||
                (!force && !_followLatest)) return;
            _scrolling = true;
            try
            {
                _log?.UpdateLayout();
                BindLogScrollViewer();
                _logScroll?.ScrollToEnd();
                _log?.UpdateLayout();
                _followLatest = true;
            }
            finally { _scrolling = false; }
            SyncPinFromViewport();
            QueueHistoryCheck();
        }, DispatcherPriority.Background);
    }

    void ScrollTo(MessageItem item)
    {
        if (this.FindControl<ListBox>("Log") is not { } list) return;
        if (!list.Items.Contains(item)) return;
        _scrolling = true;
        try
        {
            list.UpdateLayout();
            list.ScrollIntoView(item);
            list.UpdateLayout();
            _followLatest = IsNearBottom();
        }
        catch { /* панель ещё не догнала новую страницу */ }
        finally { _scrolling = false; }
        Dispatcher.UIThread.Post(SyncPinFromViewport, DispatcherPriority.Background);
        QueueHistoryCheck();
    }

    void OnDragAreaPressed(object? sender, PointerPressedEventArgs e) => MainWindow.DragFrom(this, e);

    void OnChipClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ReactionChip chip } && DataContext is ShellViewModel vm)
            vm.ToggleChipCommand.Execute(chip);
        e.Handled = true;   // ListBox не увидит нажатие и не выберет сообщение
    }
    
    void OnLogPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is not Control src) return;
        if (src is ScrollBar || src.FindAncestorOfType<ScrollBar>() != null) return;

        Border? bubble = null;
        var onChip = false;
        for (Control? v = src; v != null; v = v.GetVisualParent() as Control)
        {
            if (v is Button) return; // Do not swallow message-menu or reaction button clicks in the tunnel.
            if (v is Border b && b.Classes.Contains("reaction")) onChip = true;
            if (v is Border bb && bb.Classes.Contains("bubble"))
            {
                bubble = bb;
                break;
            }
            if (v is ListBoxItem) break; // дошли до строки, пузырь не найден
        }

        if (bubble != null)
        {
            // Двойной клик по самому сообщению (не по чипу реакции).
            if (e.ClickCount == 2 && !onChip && bubble.DataContext is MessageItem message
                && _vm is { OverlayOpen: false } && _vm.ActivateMessage(message))
                Dispatcher.UIThread.Post(() => ComposerInput.Focus(), DispatcherPriority.Input);
            return;
        }


        if (DataContext is ShellViewModel vm)
            vm.SelectedMessage = null;

        e.Handled = true;
    }
}

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Collections.Specialized;
using System.ComponentModel;

namespace MessengerDesktop.Views.Dialogs;

public partial class ForwardPicker : UserControl
{
    ShellViewModel? _vm;
    bool _filterQueued;

    public ForwardPicker()
    {
        InitializeComponent();
        DestinationSearch.AddHandler(InputElement.KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);
        Destinations.AddHandler(InputElement.KeyDownEvent, OnDestinationsKeyDown, RoutingStrategies.Tunnel);
        AttachedToVisualTree += (_, _) => Connect(DataContext as ShellViewModel);
        DetachedFromVisualTree += (_, _) => Connect(null);
        DataContextChanged += (_, _) => { if (this.IsAttachedToVisualTree()) Connect(DataContext as ShellViewModel); };
    }

    void Connect(ShellViewModel? vm)
    {
        if (_vm != null)
        {
            _vm.PropertyChanged -= OnModelChanged;
            _vm.Chats.CollectionChanged -= OnChatsChanged;
        }
        _vm = vm;
        if (_vm != null)
        {
            _vm.PropertyChanged += OnModelChanged;
            _vm.Chats.CollectionChanged += OnChatsChanged;
        }
        Reset();
    }

    void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.Overlay)) Reset();
        else if (e.PropertyName is nameof(ShellViewModel.ForwardSource) or nameof(ShellViewModel.Busy)
            or nameof(ShellViewModel.AntispamRequired)) UpdateAction();
    }

    void Reset()
    {
        SourcePreview.IsExpanded = false;
        DestinationSearch.Clear();
        Destinations.SelectedItem = null;
        Destinations.FindDescendantOfType<ScrollViewer>()?.ScrollToHome();
        Filter();
    }

    void OnChatsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_vm?.Overlay != "forward" || _filterQueued) return;
        _filterQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _filterQueued = false;
            if (_vm?.Overlay == "forward") Filter();
        }, DispatcherPriority.Background);
    }

    void OnSearchChanged(object? sender, TextChangedEventArgs e) => Filter();
    void OnRecipientChanged(object? sender, SelectionChangedEventArgs e) => UpdateAction();

    void Filter()
    {
        if (Destinations == null || _vm == null) return;
        var selectedId = (Destinations.SelectedItem as ChatItem)?.Id;
        var query = DestinationSearch.Text?.Trim() ?? "";
        var matches = _vm.Overlay == "forward" ? ChatSearchFilter.Match(_vm.Chats, query) : [];
        if (!Destinations.Items.SequenceEqual(matches))
        {
            Destinations.ItemsSource = matches;
            Destinations.SelectedItem = matches.FirstOrDefault(chat => chat.Id == selectedId);
        }
        Destinations.IsVisible = matches.Length > 0;
        ClearDestination.IsVisible = !string.IsNullOrEmpty(DestinationSearch.Text);
        NoResults.IsVisible = matches.Length == 0;
        NoResults.Text = query.Length == 0 ? "Нет чатов для пересылки" : "По этому запросу нет чатов";
        UpdateAction();
    }

    void UpdateAction()
    {
        if (SendForward == null) return;
        var recipient = Destinations.SelectedItem as ChatItem;
        ForwardRecipient.IsVisible = recipient != null;
        ForwardRecipient.Text = recipient == null ? "" : $"Кому: {recipient.Title}";
        SendForward.IsEnabled = recipient != null &&
            _vm is { Overlay: "forward", ForwardSource: not null, Busy: false, AntispamRequired: false };
    }

    void OnClearSearch(object? sender, RoutedEventArgs e)
    {
        DestinationSearch.Clear();
        DestinationSearch.Focus();
    }

    void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !string.IsNullOrEmpty(DestinationSearch.Text))
            DestinationSearch.Clear();
        else if (e.Key is Key.Enter or Key.Down && e.KeyModifiers == KeyModifiers.None &&
                 !SearchResultKeys.IsComposing(DestinationSearch))
        {
            Filter();
            if (e.Key == Key.Down && Destinations.Items.Count > 0)
            {
                if (Destinations.SelectedIndex < 0) Destinations.SelectedIndex = 0;
                Destinations.ScrollIntoView(Destinations.SelectedIndex);
                if (Destinations.ContainerFromIndex(Destinations.SelectedIndex) is { } row) row.Focus();
                else Destinations.Focus();
            }
            else if (e.Key == Key.Enter && !string.IsNullOrWhiteSpace(DestinationSearch.Text))
            {
                var match = ChatSearchFilter.ExactTag(DestinationSearch.Text) is { } tag
                    ? Destinations.Items.OfType<ChatItem>().FirstOrDefault(chat => ChatSearchFilter.IsTagMatch(chat.Tag, tag))
                    : null;
                if (match != null || Destinations.Items.Count == 1)
                    Destinations.SelectedItem = match ?? Destinations.Items[0];
            }
        }
        else return;
        e.Handled = true;
    }

    void OnDestinationsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key == Key.Up && Destinations.SelectedIndex == 0)
            DestinationSearch.Focus();
        else if (e.Key == Key.Escape && !string.IsNullOrEmpty(DestinationSearch.Text))
            OnClearSearch(sender, e);
        else if (e.Key != Key.Enter) return;
        e.Handled = true;
    }
}

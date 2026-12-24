using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
namespace MessengerDesktop.Views.Dialogs;
public partial class PeopleSearch : UserControl
{
    public PeopleSearch()
    {
        InitializeComponent();
        PersonTag.AddHandler(InputElement.KeyDownEvent, OnTagKeyDown, RoutingStrategies.Tunnel);
        ResultsScroll.AddHandler(InputElement.KeyDownEvent, OnTagResultsKeyDown, RoutingStrategies.Tunnel);
    }

    internal bool FocusSearch() => PersonTag.Focus();

    void OnClearTag(object? sender, RoutedEventArgs e)
    {
        PersonTag.Clear();
        PersonTag.Focus();
    }

    void OnTagKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ShellViewModel vm || SearchResultKeys.IsComposing(PersonTag) ||
            e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key is Key.Enter or Key.Down && vm.SearchQuery != (PersonTag.Text ?? ""))
            vm.SearchQuery = PersonTag.Text ?? "";

        if (e.Key == Key.Enter)
        {
            if (!vm.Searching && ChatSearchFilter.ExactTag(PersonTag.Text) is { } exactTag &&
                vm.SearchResults.FirstOrDefault(item => ChatSearchFilter.IsTagMatch(item.Tag, exactTag)) is { } person &&
                vm.PickUserCommand.CanExecute(person))
                vm.PickUserCommand.Execute(person);
            else if (vm.PeopleSearchFailed && vm.SearchCommand.CanExecute(null))
                vm.SearchCommand.Execute(null);
        }
        else if (e.Key == Key.Down)
            SearchResultKeys.Focus(ResultButtons().FirstOrDefault());
        else if (e.Key == Key.Escape && !string.IsNullOrEmpty(PersonTag.Text))
            PersonTag.Clear();
        else return;
        e.Handled = true;
    }

    IEnumerable<Button> ResultButtons() => TagResults.GetVisualDescendants().OfType<Button>()
        .Where(button => button.Classes.Contains("personResult") && button.IsEffectivelyVisible && button.IsEffectivelyEnabled);

    void OnTagResultsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key == Key.Escape && !string.IsNullOrEmpty(PersonTag.Text))
        {
            OnClearTag(sender, e);
            e.Handled = true;
        }
        else
            e.Handled = SearchResultKeys.Navigate(e.Key, PersonTag, ResultButtons(),
                button => button.Command?.Execute(button.CommandParameter));
    }
}

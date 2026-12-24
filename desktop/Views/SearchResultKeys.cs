using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace MessengerDesktop.Views;

internal static class SearchResultKeys
{
    public static bool IsComposing(TextBox input) =>
        input.GetVisualDescendants().OfType<TextPresenter>()
            .Any(presenter => !string.IsNullOrEmpty(presenter.PreeditText));

    public static void Focus(Button? row)
    {
        row?.Focus();
        row?.BringIntoView();
    }

    public static bool Navigate(Key key, TextBox input, IEnumerable<Button> results, Action<Button> activate)
    {
        var rows = results.ToList();
        var index = rows.FindIndex(row => row.IsFocused);
        if (index < 0) return false;
        switch (key)
        {
            case Key.Enter:
                activate(rows[index]);
                return true;
            case Key.Up when index == 0:
                input.Focus();
                return true;
            case Key.Up:
                Focus(rows[index - 1]);
                return true;
            case Key.Down:
                if (index + 1 < rows.Count) Focus(rows[index + 1]);
                return true;
            default:
                return false;
        }
    }
}

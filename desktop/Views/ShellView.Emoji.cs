using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace MessengerDesktop.Views;

public partial class ShellView
{
    void OnEmojiButtonClick(object? sender, RoutedEventArgs e)
    {
        if (EmojiPanel.IsVisible)
        {
            CloseEmojiPicker();
            return;
        }

        if (EmojiTabs.Children.Count == 0)
        {
            foreach (var (name, symbols) in EmojiCatalog.Groups)
            {
                var tab = EmojiKey(symbols.Split(' ')[0], name, 21);
                ToolTip.SetTip(tab, name);
                tab.Click += (_, _) => SelectEmojiGroup(tab, name, symbols);
                EmojiTabs.Children.Add(tab);
            }
            var first = EmojiCatalog.Groups[0];
            SelectEmojiGroup((Button)EmojiTabs.Children[0], first.Name, first.Symbols);
        }
        EmojiPanel.IsVisible = true;
        EmojiKeys.Children[0].Focus();
    }

    static Button EmojiKey(string emoji, string label, int size)
    {
        var button = new Button
        {
            Padding = new Thickness(3),
            Content = new ReactionIcon { Emoji = emoji, Width = size, Height = size },
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(button, label);
        return button;
    }

    void SelectEmojiGroup(Button selected, string name, string symbols)
    {
        EmojiHeading.Text = name;
        foreach (var tab in EmojiTabs.Children)
            tab.Classes.Set("currentEmojiGroup", tab == selected);
        EmojiKeys.Children.Clear();
        foreach (var emoji in symbols.Split(' '))
        {
            var key = EmojiKey(emoji, ReactionCatalog.Label(emoji), 25);
            key.Tag = emoji;
            key.Click += OnPickEmoji;
            EmojiKeys.Children.Add(key);
        }
        EmojiScroll.ScrollToHome();
    }

    void OnPickEmoji(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string emoji } || !EmojiPanel.IsVisible) return;
        CloseEmojiPicker();
        ComposerInput.SelectedText = emoji;
    }

    void CloseEmojiPicker()
    {
        EmojiPanel.IsVisible = false;
        ComposerInput.Focus();
    }

    void DismissEmojiOnOutsidePress(object? sender, PointerPressedEventArgs e)
    {
        if (EmojiPanel.IsVisible && e.Source is Visual source &&
            source != EmojiPanel && !EmojiPanel.IsVisualAncestorOf(source) &&
            source != EmojiButton && !EmojiButton.IsVisualAncestorOf(source))
            EmojiPanel.IsVisible = false;
    }
}

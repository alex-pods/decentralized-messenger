using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace MessengerDesktop;

/// <summary>Shared keyboard-accessible picker for message actions and preferences.</summary>
public sealed class ReactionPicker : StackPanel
{
    readonly List<Button> _choices = [];
    internal IReadOnlyList<Button> Choices => _choices;
    internal Button? MoreButton { get; }
    public event Action<string>? Picked;
    public ReactionPicker() : this(false) { }

    public ReactionPicker(bool compact)
    {
        var primary = new WrapPanel();
        Children.Add(primary);
        foreach (var emoji in ReactionCatalog.Main) primary.Children.Add(CreateChoice(emoji));
        if (!compact)
        {
            foreach (var emoji in ReactionCatalog.More) primary.Children.Add(CreateChoice(emoji));
            return;
        }

        var more = MoreButton = new Button { Classes = { "reactionChoice" } };
        primary.Children.Add(more);
        SetMoreLabel(more, false);
        var extras = new UniformGrid { Columns = 3, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var emoji in ReactionCatalog.More) extras.Children.Add(CreateChoice(emoji));
        Children.Add(extras);
        more.Click += (_, e) =>
        {
            extras.IsVisible = !extras.IsVisible;
            SetMoreLabel(more, extras.IsVisible);
            if (extras.IsVisible) extras.Children[0].Focus();
            e.Handled = true;
        };
    }

    Button CreateChoice(string emoji)
    {
        var button = new Button
        {
            Tag = emoji, Classes = { "reactionChoice" },
            Content = new ReactionIcon { Emoji = emoji, Width = 24, Height = 24 }
        };
        AutomationProperties.SetName(button, ReactionCatalog.Label(emoji));
        ToolTip.SetTip(button, ReactionCatalog.Label(emoji));
        button.Click += (_, _) => Picked?.Invoke(emoji);
        _choices.Add(button);
        return button;
    }

    static void SetMoreLabel(Button button, bool expanded)
    {
        var label = expanded ? "Скрыть дополнительные реакции" : "Больше реакций";
        button.Content = new Glyph
        {
            Data = (Geometry)Application.Current!.FindResource(expanded ? "IcChevronUp" : "IcPlus")!, Width = 18, Height = 18
        };
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
    }

    public void Select(string? emoji) => MarkSelected(candidate => candidate == emoji);

    internal void MarkSelected(Func<string, bool> isSelected)
    {
        foreach (var button in Choices)
        {
            var reaction = (string)button.Tag!;
            var selected = isSelected(reaction);
            button.Classes.Set("chosen", selected);
            AutomationProperties.SetName(button, ReactionCatalog.Label(reaction) + (selected ? ", выбрано" : ""));
        }
    }
}

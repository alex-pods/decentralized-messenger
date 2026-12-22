using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

namespace MessengerDesktop;

/// <summary>Large artwork for a short message composed entirely of emoji.</summary>
public sealed class EmojiStrip : StackPanel
{
    public static readonly StyledProperty<string[]> SymbolsProperty =
        AvaloniaProperty.Register<EmojiStrip, string[]>(nameof(Symbols), []);
    public string[] Symbols { get => GetValue(SymbolsProperty); set => SetValue(SymbolsProperty, value); }

    public EmojiStrip()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 4;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SymbolsProperty) return;
        Children.Clear();
        var size = Symbols.Length switch { 1 => 64, 2 => 52, _ => 42 };
        foreach (var emoji in Symbols)
        {
            if (EmojiCatalog.HasArtwork(emoji))
                Children.Add(new ReactionIcon { Emoji = emoji, Width = size, Height = size });
            else
                Children.Add(new TextBlock { Text = emoji, FontSize = size * .85, VerticalAlignment = VerticalAlignment.Center });
        }
        AutomationProperties.SetName(this, string.Join(" ", Symbols));
    }
}

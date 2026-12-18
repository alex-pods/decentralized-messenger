using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.VisualTree;

namespace MessengerDesktop.Attachments.Viewer;

/// <summary>A six-pixel right isosceles marker, with a larger transparent drag target.</summary>
public sealed class MediaSeekSlider : Slider
{
    public MediaSeekSlider()
    {
        Height = 22;
        MinHeight = 0;
        Template = new FuncControlTemplate<Slider>((slider, scope) =>
        {
            var rail = new Border { Height = 1, Margin = new Thickness(9, 0), VerticalAlignment = VerticalAlignment.Center, Opacity = .45 };
            rail.Bind(Border.BackgroundProperty, new DynamicResourceExtension("LabelBrush"));
            var thumb = new Thumb { Width = 18, Height = 22 };
            thumb.Template = new FuncControlTemplate<Thumb>((_, _) =>
            {
                var triangle = new Avalonia.Controls.Shapes.Path
                {
                    Data = Avalonia.Media.Geometry.Parse("M0,0 L0,6 L6,6 Z"), Width = 6, Height = 6,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 5, 0, 0)
                };
                triangle.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, new DynamicResourceExtension("AccentBrush"));
                return new Border { Background = Avalonia.Media.Brushes.Transparent, Child = triangle };
            });
            var track = new Track { Name = "PART_Track", Orientation = Orientation.Horizontal, Thumb = thumb };
            scope.Register("PART_Track", track);
            track.Bind(Track.MinimumProperty, new Binding(nameof(Minimum)) { Source = slider });
            track.Bind(Track.MaximumProperty, new Binding(nameof(Maximum)) { Source = slider });
            track.Bind(Track.ValueProperty, new Binding(nameof(Value)) { Source = slider, Mode = BindingMode.TwoWay });
            track.Bind(Track.IsDirectionReversedProperty, new Binding(nameof(IsDirectionReversed)) { Source = slider });
            return new Grid { Background = Avalonia.Media.Brushes.Transparent, Children = { rail, track } };
        });
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            e.Source is Visual source && source.GetSelfAndVisualAncestors().OfType<Thumb>().Any()) return;
        var fraction = Math.Clamp((e.GetPosition(this).X - 9) / Math.Max(1, Bounds.Width - 18), 0, 1);
        SetCurrentValue(ValueProperty, Minimum + fraction * (Maximum - Minimum));
        e.Handled = true;
    }
}

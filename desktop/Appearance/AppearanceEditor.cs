using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace MessengerDesktop.Appearance;

public sealed partial class AppearanceEditor : UserControl
{
    readonly ThemeSettings _original = ThemeSettings.Current;
    readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap };
    readonly TextBox _name = new() { Watermark = "Название темы", MaxLength = 64 };
    readonly CheckBox _dark = new() { Content = "Тёмное оформление системных элементов" };
    readonly TextBlock _activeAccent = new() { Classes = { "caption" } };
    readonly ColorPicker[] _colors = new ColorPicker[4];
    readonly List<Button> _cards = new();
    readonly List<Button> _accentChips = new();
    bool _loading;
    bool _saved;
    bool _closed;

    internal event Action? CloseRequested;
    IStorageProvider StorageProvider => TopLevel.GetTopLevel(this)!.StorageProvider;
    internal Func<FilePickerOpenOptions, Task<IReadOnlyList<IStorageFile>>>? OpenPicker { get; set; }
    internal Func<FilePickerSaveOptions, Task<IStorageFile?>>? SavePicker { get; set; }

    Task<IReadOnlyList<IStorageFile>> OpenFiles(FilePickerOpenOptions options) =>
        OpenPicker?.Invoke(options) ?? StorageProvider.OpenFilePickerAsync(options);

    Task<IStorageFile?> SaveFile(FilePickerSaveOptions options) =>
        SavePicker?.Invoke(options) ?? StorageProvider.SaveFilePickerAsync(options);
    Avalonia.Input.Platform.IClipboard? Clipboard => TopLevel.GetTopLevel(this)?.Clipboard;

    public AppearanceEditor(MessengerClient? api = null, string? owner = null, bool standalone = false)
    {
        _api = api; _owner = owner;
        var layout = new DockPanel { Margin = standalone ? new Thickness(20) : default };
        if (standalone)
        {
            var title = new Border { Background = Brushes.Transparent, Child = new TextBlock { Text = "Оформление",
                FontSize = 20, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center } };
            title.PointerPressed += (_, e) => Views.MainWindow.DragFrom(title, e);
            var close = new DismissButton();
            close.Click += (_, _) => CloseRequested?.Invoke();
            Grid.SetColumn(close, 1);
            var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { title, close } };
            DockPanel.SetDock(heading, Dock.Top);
            layout.Children.Add(heading);
        }

        var preview = ConversationPreview();
        preview.Name = "ThemePreview";
        preview.IsVisible = false;
        preview.Margin = new Thickness(0, 0, 0, 6);
        var previewIcon = new Glyph { Data = (Geometry)Application.Current!.FindResource("IcEye")!, Width = 17, Height = 17 };
        var previewToggle = new ToggleButton { Name = "ToggleThemePreview", Content = previewIcon, Classes = { "themePreviewToggle" }, Width = 40 };
        AutomationProperties.SetName(previewToggle, "Предпросмотр переписки");
        ToolTip.SetTip(previewToggle, "Предпросмотр переписки");
        previewToggle.IsCheckedChanged += (_, _) => preview.IsVisible = previewToggle.IsChecked == true;

        var footer = new StackPanel { Spacing = 6, Margin = new Thickness(0, 8, 0, 0) };
        var exitActions = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,8,*,8,*") };
        var cancel = new Button { Content = "Отмена", Classes = { "secondaryAction" }, HorizontalAlignment = HorizontalAlignment.Stretch };
        var save = new Button { Content = "Применить", Classes = { "themeCommit" }, HorizontalAlignment = HorizontalAlignment.Stretch };
        cancel.Click += (_, _) => CloseRequested?.Invoke();
        save.Click += (_, _) => Save();
        footer.Children.Add(_error);
        _error.IsVisible = false;
        _error.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty) _error.IsVisible = !string.IsNullOrWhiteSpace(_error.Text);
        };
        exitActions.Children.Add(previewToggle);
        Grid.SetColumn(cancel, 2);
        exitActions.Children.Add(cancel);
        Grid.SetColumn(save, 4);
        exitActions.Children.Add(save);
        footer.Children.Add(preview);
        footer.Children.Add(exitActions);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);

        var theme = new StackPanel { Spacing = 14 };
        var choices = new UniformGrid { Columns = 2 };
        foreach (var preset in ThemeSettings.Presets)
        {
            var card = PresetCard(preset);
            _cards.Add(card);
            choices.Children.Add(card);
        }
        theme.Children.Add(choices);
        var accents = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var (hex, label) in new[] { ("#33755C", "Зелёный"), ("#3867B2", "Синий"), ("#87613B", "Песочный"), ("#9B5671", "Розовый"), ("#675BA2", "Фиолетовый"), ("#56606B", "Графит") })
        {
            var choice = Color.Parse(hex);
            var tick = new Glyph { Classes = { "swatchCheck" }, Width = 14, Height = 14, StrokeWidth = 2,
                Data = (Geometry)Application.Current!.FindResource("IcCheck")!,
                Foreground = ThemeSettings.Contrast(choice, Colors.White) >= ThemeSettings.Contrast(choice, Colors.Black)
                    ? Brushes.White : Brushes.Black };
            var swatch = new Button { Tag = hex, Classes = { "themeAccent" }, Width = 37, Height = 37, Padding = new Thickness(5), Margin = new Thickness(0, 0, 6, 0),
                Content = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Background = new SolidColorBrush(choice), Child = tick } };
            Avalonia.Automation.AutomationProperties.SetName(swatch, label + " акцент");
            ToolTip.SetTip(swatch, label + " акцент");
            swatch.Click += (_, _) => _colors[3].Color = choice;
            _accentChips.Add(swatch);
            accents.Children.Add(swatch);
        }
        theme.Children.Add(new StackPanel { Spacing = 8, Children =
        {
            new TextBlock { Text = "Цвет акцента", FontWeight = FontWeight.Medium },
            accents, _activeAccent
        } });
        var custom = new StackPanel { Spacing = 8 };
        AutomationProperties.SetName(_name, "Название темы");
        custom.Children.Add(_name);
        _name.TextChanged += (_, _) => PreviewCustom();
        custom.Children.Add(_dark);
        _dark.IsCheckedChanged += (_, _) => PreviewCustom();
        string[] labels = ["Фон приложения", "Панели и окна", "Текст", "Акцент"];
        for (int i = 0; i < _colors.Length; i++)
        {
            var picker = new ColorPicker { Classes = { "themePicker" }, Content = labels[i], IsAlphaEnabled = false };
            Avalonia.Automation.AutomationProperties.SetName(picker, labels[i]);
            _colors[i] = picker;
            picker.ColorChanged += (_, _) => PreviewCustom();
            custom.Children.Add(picker);
        }
        theme.Children.Add(new Expander { Header = "Своя палитра", Content = custom, Classes = { "themeDesigner" },
            HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0) });
        var tabs = new TabControl
        {
            Name = "AppearanceSections",
            Classes = { "appearanceSections" },
            Items =
            {
                Section("Тема", theme, choices),
                Section("Фон чата", WallpaperControls(), _wallpaperChoices),
                Section("Обмен", SharingControls())
            }
        };
        SizeChanged += (_, e) =>
        {
            var shortWindow = e.NewSize.Height <= 460;
            if (standalone) layout.Margin = new Thickness(20, shortWindow ? 10 : 20);
            preview.Height = shortWindow ? 42 : 62;
        };
        layout.Children.Add(tabs);
        Content = layout;
        Load(_original);
        DetachedFromVisualTree += (_, _) => EndEditing();
    }

    static TabItem Section(string label, Control content, UniformGrid? tiles = null)
    {
        var scroll = new ScrollViewer
        {
            Name = "AppearanceScroll",
            Content = content,
            ClipToBounds = true,
            AllowAutoHide = false,
            Classes = { "dialogScroll" },
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        content.Margin = new Thickness(0, 9, 0, 2);
        if (tiles != null)
            scroll.SizeChanged += (_, e) => tiles.Columns = e.NewSize.Width >= 465 ? 4 : 2;
        return new TabItem { Header = label, Classes = { "appearanceSection" }, Content = scroll };
    }

    internal void EndEditing()
    {
        if (_closed) return;
        _closed = true;
        if (!_saved) { ThemeSettings.Apply(_original); WallpaperSettings.Apply(_originalWallpaper); }
        WallpaperSettings.Prune();
    }

    Button PresetCard(ThemeSettings preset)
    {
        var sample = new Grid { ColumnDefinitions = new ColumnDefinitions("22,*"), RowDefinitions = new RowDefinitions("*,*") };
        var sidebar = new Border { Background = Brush.Parse(preset.Surface), CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 0, 4, 0) };
        Grid.SetRowSpan(sidebar, 2);
        sample.Children.Add(sidebar);
        foreach (var outgoing in new[] { false, true })
        {
            var bubble = new Border { Width = outgoing ? 17 : 22, Height = 6,
                Background = Brush.Parse(outgoing ? preset.Accent : preset.Surface), CornerRadius = new CornerRadius(3),
                HorizontalAlignment = outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(bubble, 1);
            Grid.SetRow(bubble, outgoing ? 1 : 0);
            sample.Children.Add(bubble);
        }
        var thumbnail = new Border
        {
            Background = Brush.Parse(preset.Background),
            CornerRadius = new CornerRadius(5),
            Height = 35,
            Padding = new Thickness(6, 5),
            Child = sample
        };
        var card = new Button
        {
            Tag = preset.Name,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(5),
            Margin = new Thickness(0, 0, 6, 6),
            Content = new StackPanel { Spacing = 4, Children = { thumbnail, new TextBlock { Text = preset.Name, HorizontalAlignment = HorizontalAlignment.Center } } }
        };
        card.Click += (_, _) => { Load(preset); ThemeSettings.Apply(preset); };
        return card;
    }

    static Border ConversationPreview()
    {
        Border Message(string text, bool mine)
        {
            var bubble = new Border { Padding = new Thickness(7, 3), CornerRadius = new CornerRadius(6),
                HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Child = new TextBlock { Text = text, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis } };
            bubble.Bind(Border.BackgroundProperty, new DynamicResourceExtension(mine ? "BubbleMine" : "BubbleTheirs"));
            return bubble;
        }
        var incoming = Message("Созвонимся?", false);
        incoming.Margin = new Thickness(0, 0, 4, 0);
        var outgoing = Message("Да, в семь.", true);
        Grid.SetColumn(outgoing, 1);
        var messages = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Margin = new Thickness(7),
            VerticalAlignment = VerticalAlignment.Center,
            Children = { incoming, outgoing } };
        var preview = new Border { CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), ClipToBounds = true,
            Child = new Panel { Children = { new WallpaperLayer(), messages } } };
        preview.Bind(Border.BackgroundProperty, new DynamicResourceExtension("ChassisBrush"));
        preview.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("LineBrush"));
        return preview;
    }

    void Load(ThemeSettings theme)
    {
        _loading = true;
        _name.Text = theme.Name;
        _dark.IsChecked = theme.Dark;
        string[] values = [theme.Background, theme.Surface, theme.Text, theme.Accent];
        for (int i = 0; i < _colors.Length; i++) _colors[i].Color = Color.Parse(values[i]);
        MarkThemeChoices(theme);
        _loading = false;
        UpdateContrastWarning();
    }

    void PreviewCustom()
    {
        if (_closed || _loading || _colors.Any(c => c == null)) return;
        static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        var next = new ThemeSettings(
            string.IsNullOrWhiteSpace(_name.Text) ? "Своя тема" : _name.Text.Trim(),
            _dark.IsChecked == true, Hex(_colors[0].Color), Hex(_colors[1].Color), Hex(_colors[2].Color), Hex(_colors[3].Color));
        if (next == ThemeSettings.Current) return;
        ThemeSettings.Apply(next);
        MarkThemeChoices(next);
        UpdateContrastWarning();
    }

    void MarkThemeChoices(ThemeSettings theme)
    {
        var basePreset = ThemeSettings.Presets.FirstOrDefault(preset => preset.Dark == theme.Dark &&
            string.Equals(preset.Background, theme.Background, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(preset.Surface, theme.Surface, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(preset.Text, theme.Text, StringComparison.OrdinalIgnoreCase));
        foreach (var card in _cards)
        {
            var selected = Equals(card.Tag, basePreset?.Name);
            card.Classes.Set("themePreset", true);
            card.Classes.Set("active", selected);
            AutomationProperties.SetName(card, selected ? card.Tag + ", выбрана" : (string?)card.Tag);
        }
        string? label = null;
        foreach (var chip in _accentChips)
        {
            var selected = string.Equals((string?)chip.Tag, theme.Accent, StringComparison.OrdinalIgnoreCase);
            chip.Classes.Set("active", selected);
            var name = ToolTip.GetTip(chip)?.ToString() ?? theme.Accent;
            Avalonia.Automation.AutomationProperties.SetName(chip, selected ? name + ", выбран" : name);
            if (selected) label = name;
        }
        _activeAccent.Text = label is not null ? $"{label} · {theme.Accent}"
            : $"{(theme.Accent == basePreset?.Accent ? "Цвет темы" : "Свой цвет")} · {theme.Accent}";
    }

    void UpdateContrastWarning()
    {
        _error.Text = ThemeSettings.Contrast(_colors[2].Color, _colors[0].Color) < 4.5 || ThemeSettings.Contrast(_colors[2].Color, _colors[1].Color) < 4.5
            ? "Текст может быть плохо различим. Увеличьте разницу между цветом текста и фона." : "";
    }

    void Save()
    {
        try
        {
            ThemeExchange.Validate(ThemeSettings.Current);
            if (_importing) { _error.Text = "Дождитесь загрузки изображения."; return; }
            var previous = WallpaperSettings.Read();
            WallpaperSettings.Save();
            try { ThemeSettings.Save(); }
            catch { WallpaperSettings.Save(previous); throw; }
            _saved = true;
            CloseRequested?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _error.Text = ex is InvalidDataException ? ex.Message : "Не удалось сохранить тему.";
        }
    }
}

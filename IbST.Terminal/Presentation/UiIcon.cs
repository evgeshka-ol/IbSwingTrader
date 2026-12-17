using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;

namespace IbST.Terminal.Presentation;

public sealed class UiIcon : Avalonia.Controls.Shapes.Path
{
    private static readonly IReadOnlyDictionary<string, Geometry> Icons = new Dictionary<string, string>
    {
        ["Log"] = "M4 2H12L16 6V18H4Z M12 2V6H16 M7 9H13 M7 12H13 M7 15H11",
        ["Watchlist"] = "M10 2L12.5 7H18L14 11L15.5 17L10 14L4.5 17L6 11L2 7H7.5Z",
        ["Scan"] = "M7 3H3V7 M13 3H17V7 M17 13V17H13 M7 17H3V13 M5 10H15",
        ["Dataset"] = "M2 4H18V16H2Z M2 8H18 M2 12H18 M7 4V16 M13 4V16",
        ["Chart"] = "M3 3V17H18 M5 12L9 8L12 11L17 4",
        ["Terminal"] = "M2 4H18V16H2Z M5 7L8 10L5 13 M10 13H15",
        ["Settings"] = "M8 3H12L13 5L16 6L17 9L15 11L15 14L12 16L10 15L7 16L4 14V11L2 9L4 6L7 5Z M12.5 9.5A2.5 2.5 0 1 1 7.5 9.5A2.5 2.5 0 1 1 12.5 9.5",
        ["Close"] = "M5 5L15 15 M15 5L5 15",
        ["Expand"] = "M4 7L10 2L16 7 M4 13L10 18L16 13",
        ["Collapse"] = "M4 3L10 8L16 3 M4 17L10 12L16 17",
        ["Play"] = "M6 3L17 10L6 17Z",
        ["Evaluate"] = "M3 3H17V17H3Z M6 10L9 13L14 7",
        ["Current"] = "M3 3V17H17 M5 12L10 7L15 12 M10 7V16",
        ["Reset"] = "M4 7A7 7 0 1 1 4 14 M4 3V7H8",
        ["Archive"] = "M2 4H18V8H2Z M4 8V17H16V8 M8 11H12",
        ["Back"] = "M9 4L3 10L9 16 M3 10H17",
        ["Folder"] = "M2 5H8L10 7H18V16H2Z",
        ["Save"] = "M3 3H15L17 5V17H3Z M7 3V8H13V3 M6 17V12H14V17",
        ["Add"] = "M10 4V16 M4 10H16",
        ["Rename"] = "M4 13L13 4L16 7L7 16H4Z M11 6L14 9",
        ["Up"] = "M4 10L10 4L16 10 M10 4V16",
        ["Down"] = "M4 10L10 16L16 10 M10 4V16",
        ["Stop"] = "M5 5H15V15H5Z",
        ["NewFile"] = "M4 2H12L16 6V18H4Z M12 2V6H16 M7 12H13 M10 9V15"
    }.ToDictionary(entry => entry.Key, entry => Geometry.Parse(entry.Value), StringComparer.Ordinal);

    public static readonly StyledProperty<string?> GlyphProperty =
        AvaloniaProperty.Register<UiIcon, string?>(nameof(Glyph));

    public string? Glyph { get => GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }

    public UiIcon()
    {
        Width = Height = 14;
        Stretch = Stretch.Uniform;
        StrokeThickness = 1.65;
        StrokeLineCap = PenLineCap.Round;
        StrokeJoin = PenLineJoin.Round;
        Stroke = Brush.Parse("#AEBAC8");
        IsHitTestVisible = false;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == GlyphProperty)
            Data = Glyph is { } glyph ? Icons.GetValueOrDefault(glyph) : null;
    }
}

public sealed class IconButton : Button
{
    public static readonly StyledProperty<string?> GlyphProperty =
        AvaloniaProperty.Register<IconButton, string?>(nameof(Glyph));
    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<IconButton, string?>(nameof(Label));

    public string? Glyph { get => GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public string? Label { get => GetValue(LabelProperty); set => SetValue(LabelProperty, value); }

    protected override Type StyleKeyOverride => typeof(Button);

    public IconButton()
    {
        Classes.Add("icon-action");
        Content = new UiIcon();
        Padding = new Thickness(7);
        MinWidth = MinHeight = 30;
        HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center;
        ToolTip.SetShowOnDisabled(this, true);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == GlyphProperty && Content is UiIcon icon)
            icon.Glyph = Glyph;
        if (change.Property == LabelProperty)
        {
            ToolTip.SetTip(this, Label);
            AutomationProperties.SetName(this, Label);
        }
    }
}

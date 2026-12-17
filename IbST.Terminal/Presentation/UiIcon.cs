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
        ["Close"] = "M5 5L15 15 M15 5L5 15",
        ["Expand"] = "M3 3H17V17H3Z M6 10H14 M10 6V14",
        ["Collapse"] = "M3 3H17V17H3Z M6 10H14",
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

    private static readonly IBrush Ink = Brush.Parse("#AEBAC8");

    // settings-gear from Microsoft Codicons. See ThirdPartyNotices.txt.
    private static readonly Geometry SettingsGear = Geometry.Parse(
        "F1 M12 9C10.3425 9 9.00002 10.3425 9.00002 12C9.00002 13.6575 10.3425 15 12 15" +
        "C13.6575 15 15 13.6575 15 12C15 10.3425 13.6575 9 12 9ZM12 13.5C11.172 13.5 10.5 12.828 10.5 12" +
        "C10.5 11.172 11.172 10.5 12 10.5C12.828 10.5 13.5 11.172 13.5 12C13.5 12.828 12.828 13.5 12 13.5Z" +
        "M21.8475 14.5725L19.9185 12.942C19.8675 12.8985 19.8195 12.8505 19.776 12.7995" +
        "C19.332 12.279 19.3965 11.5005 19.9185 11.058L21.8475 9.4275" +
        "C22.0395 9.2655 22.113 9.0045 22.0365 8.766C21.579 7.3545 20.823 6.06 19.8285 4.962" +
        "C19.7085 4.83 19.5405 4.758 19.368 4.758C19.2975 4.758 19.227 4.77 19.1595 4.794L16.779 5.6415" +
        "C16.716 5.664 16.65 5.682 16.584 5.694C16.509 5.7075 16.434 5.715 16.3605 5.715" +
        "C15.7725 5.715 15.2505 5.298 15.141 4.701L14.6865 2.223C14.6415 1.977 14.451 1.782 14.205 1.7295" +
        "C13.485 1.5765 12.7485 1.5 12.0015 1.5C11.2545 1.5 10.5165 1.578 9.79652 1.7295" +
        "C9.55052 1.782 9.36002 1.977 9.31502 2.223L8.86202 4.701C8.85002 4.767 8.83202 4.8315 8.80952 4.8945" +
        "C8.62802 5.4 8.15102 5.715 7.64102 5.715C7.50302 5.715 7.36202 5.691 7.22402 5.643L4.84352 4.7955" +
        "C4.77602 4.7715 4.70402 4.7595 4.63502 4.7595C4.46252 4.7595 4.29452 4.8315 4.17452 4.9635" +
        "C3.17852 6.0615 2.42402 7.356 1.96502 8.7675C1.88702 9.006 1.96202 9.267 2.15402 9.429L4.08302 11.0595" +
        "C4.13402 11.103 4.18202 11.151 4.22552 11.202C4.66952 11.7225 4.60502 12.501 4.08302 12.9435" +
        "L2.15402 14.574C1.96202 14.736 1.88852 14.997 1.96502 15.2355" +
        "C2.42252 16.647 3.17852 17.9415 4.17452 19.0395C4.29452 19.1715 4.46252 19.2435 4.63502 19.2435" +
        "C4.70552 19.2435 4.77602 19.2315 4.84352 19.2075L7.22402 18.36" +
        "C7.28702 18.3375 7.35302 18.3195 7.41902 18.3075C7.49402 18.294 7.56902 18.288 7.64252 18.288" +
        "C8.23052 18.288 8.75252 18.705 8.86202 19.302L9.31502 21.78" +
        "C9.36002 22.026 9.55052 22.221 9.79652 22.2735C10.5165 22.4265 11.2545 22.503 12.0015 22.503" +
        "C12.7485 22.503 13.4865 22.425 14.205 22.2735C14.451 22.221 14.6415 22.026 14.6865 21.78L15.141 19.302" +
        "C15.153 19.236 15.171 19.1715 15.1935 19.1085C15.375 18.603 15.852 18.288 16.362 18.288" +
        "C16.5 18.288 16.641 18.312 16.779 18.36L19.158 19.2075C19.227 19.2315 19.2975 19.2435 19.3665 19.2435" +
        "C19.539 19.2435 19.707 19.1715 19.827 19.0395C20.823 17.9415 21.5775 16.647 22.035 15.2355" +
        "C22.113 14.997 22.038 14.736 21.846 14.574L21.8475 14.5725ZM19.092 17.589L17.2815 16.944" +
        "C16.9845 16.839 16.6755 16.785 16.362 16.785C15.2085 16.785 14.1705 17.514 13.782 18.5985" +
        "C13.731 18.738 13.6935 18.882 13.6665 19.029L13.3215 20.9055C12.8865 20.9685 12.444 21 12.0015 21" +
        "C11.559 21 11.1165 20.9685 10.68 20.904L10.3365 19.0275C10.098 17.727 8.96552 16.7835 7.64252 16.7835" +
        "C7.48052 16.7835 7.31552 16.7985 7.14902 16.8285C7.00352 16.8555 6.86102 16.893 6.72002 16.9425" +
        "L4.90952 17.5875C4.35752 16.896 3.91652 16.1385 3.59102 15.321L5.05202 14.0865" +
        "C5.61152 13.614 5.95202 12.951 6.01202 12.222C6.07202 11.493 5.84252 10.785 5.36702 10.227" +
        "C5.27102 10.1145 5.16452 10.008 5.05202 9.912L3.59102 8.6775C3.91652 7.86 4.35752 7.101 4.90952 6.411" +
        "L6.72002 7.056C7.01702 7.161 7.32602 7.215 7.64102 7.215C8.79452 7.215 9.83252 6.486 10.221 5.4015" +
        "C10.272 5.2605 10.3095 5.1165 10.3365 4.971L10.68 3.0945C11.1165 3.0315 11.559 2.9985 12.0015 2.9985" +
        "C12.444 2.9985 12.8865 3.03 13.3215 3.093L13.665 4.9695C13.9035 6.27 15.036 7.2135 16.359 7.2135" +
        "C16.521 7.2135 16.686 7.1985 16.851 7.1685C16.9965 7.1415 17.1405 7.104 17.2815 7.0545L19.092 6.4095" +
        "C19.644 7.0995 20.085 7.8585 20.4105 8.676L18.951 9.9105C18.3915 10.383 18.0495 11.046 17.991 11.775" +
        "C17.931 12.504 18.1605 13.2135 18.636 13.77C18.7335 13.884 18.8385 13.989 18.9525 14.085" +
        "L20.4135 15.3195C20.088 16.137 19.647 16.896 19.095 17.586L19.092 17.589Z");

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
        Stroke = Ink;
        IsHitTestVisible = false;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != GlyphProperty)
            return;

        var filled = Glyph == "Settings";
        Data = filled ? SettingsGear : Glyph is { } glyph ? Icons.GetValueOrDefault(glyph) : null;
        Fill = filled ? Ink : null;
        Stroke = filled ? null : Ink;
        Width = Height = filled ? 16 : 14;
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

using IbST.Terminal.Presentation;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using IbSwingTrader.Domain.Settings;

namespace IbST.Terminal.Settings;

internal sealed partial class ConfigurationForm
{
    private static readonly JsonSerializerOptions DisplayOptions = new()
    {
        WriteIndented = true,
        IndentSize = 4,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly string[] ValueTypes = ["Text", "Number", "On / Off", "Section", "List", "Empty"];
    private readonly JsonObject _document;
    private JsonObject _original;

    private readonly ConfigurationPathFields _pathFields;

    internal ConfigurationForm(string contents, string cliDirectory)
    {
        _document = JsonNode.Parse(contents) as JsonObject ??
            throw new JsonException("The settings must be a JSON object.");
        _original = (JsonObject)_document.DeepClone();
        _pathFields = new ConfigurationPathFields(cliDirectory, CurrentDataRoot);

        AgentSettings effective;
        try
        {
            effective = CliConfiguration.Parse(contents);
        }
        catch (JsonException)
        {
            // A valid JSON document can still contain an incorrect setting value.
            effective = new AgentSettings();
        }
        var defaults = (JsonObject?)JsonSerializer.SerializeToNode(effective, DisplayOptions);
        View = ObjectFields(_document, defaults, typeof(AgentSettings), () => Changed?.Invoke());
    }

    internal event Action? Changed;

    internal Control View { get; }

    internal string Serialize(string original) => JsonNode.DeepEquals(_document, _original)
        ? original : _document.ToJsonString(DisplayOptions) + Environment.NewLine;

    internal void MarkSaved() => _original = (JsonObject)_document.DeepClone();

    internal void RestoreExpandedSections(ConfigurationForm previous)
    {
        var expanded = previous.View.GetLogicalDescendants().OfType<Expander>()
            .Where(section => section.IsExpanded).Select(SectionPath).ToHashSet(StringComparer.Ordinal);
        Expand(View);

        void Expand(Control control)
        {
            foreach (var section in control.GetLogicalChildren().OfType<Control>())
            {
                if (section is Expander expander)
                {
                    if (!expanded.Contains(SectionPath(expander)))
                        continue;
                    expander.IsExpanded = true;
                }
                Expand(section);
            }
        }

        static string SectionPath(Expander section) => string.Join("/", section.GetLogicalAncestors()
            .OfType<Expander>().Reverse().Append(section).Select(item => item.Tag));
    }

    private string CurrentDataRoot()
    {
        static JsonNode? Find(JsonObject? parent, string key) => parent?
            .FirstOrDefault(pair => pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;

        var value = Find(Find(_document, nameof(AgentSettings.Paths)) as JsonObject, nameof(PathSettings.DataRoot));
        return value is JsonValue scalar && scalar.TryGetValue<string>(out var path)
            ? path : new PathSettings().DataRoot;
    }

    private StackPanel ObjectFields(JsonObject data, JsonObject? defaults, Type? type, Action changed)
    {
        var panel = new StackPanel { Spacing = 6 };
        var properties = type?.GetProperties(BindingFlags.Instance | BindingFlags.Public) ?? [];
        var names = data.Select(pair => pair.Key).ToList();
        if (defaults is not null)
        {
            var known = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
            names.AddRange(defaults.Select(pair => pair.Key).Where(known.Add));
        }

        foreach (var name in names)
        {
            var property = properties.FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            var defaultName = property?.Name ?? name;
            var fallback = defaults?[defaultName];
            var present = data.TryGetPropertyValue(name, out var saved);
            var original = present ? saved : fallback;
            var label = PropertyLabel(defaultName);
            if (type == typeof(AgentSettings) && defaultName == nameof(AgentSettings.ConfigVersion))
            {
                panel.Children.Add(Field(label, ReadOnlyText(original), name));
                continue;
            }

            if (IsMarketSettings(type) && property?.PropertyType != typeof(bool) &&
                !IsMarketSettings(property?.PropertyType))
            {
                panel.Children.Add(MarketReference(defaultName, original));
                continue;
            }

            if (property is null && original is null)
            {
                panel.Children.Add(Field(label, UnknownEmpty(name, value => Set(name, value)), name));
                continue;
            }

            var editor = _pathFields.Create(defaultName, property?.DeclaringType, DisplayValue(original),
                path => Set(name, JsonValue.Create(path))) ??
                ValueEditor(defaultName, saved, original, property?.PropertyType, value => Set(name, value), fallback);
            panel.Children.Add(IsGroup(original, property?.PropertyType) ? Section(label, editor, name) : Field(label, editor, name));
        }

        return panel;

        void Set(string name, JsonNode? value)
        {
            if (!data.TryGetPropertyValue(name, out var current) || !ReferenceEquals(current, value))
                data[name] = value;
            changed();
        }
    }

    private Control ValueEditor(string name, JsonNode? saved, JsonNode? visible, Type? declaredType,
        Action<JsonNode?> write, JsonNode? fallback = null)
    {
        var type = declaredType is null ? null : Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        var kind = visible?.GetValueKind();
        var itemType = CollectionItem(type);
        var dictionary = type?.IsGenericType == true && type.GetGenericTypeDefinition() == typeof(Dictionary<,>);
        if (dictionary)
            return Deferred(() =>
            {
                var data = saved as JsonObject ?? visible?.DeepClone() as JsonObject ?? new JsonObject();
                return DictionaryFields(data, () => write(data));
            });

        if (itemType is not null || (type is null && kind == JsonValueKind.Array))
            return Deferred(() =>
            {
                var data = saved as JsonArray ?? visible?.DeepClone() as JsonArray ?? new JsonArray();
                return ArrayFields(name, data, itemType, () => write(data));
            });

        if (IsModelObject(type) || (type is null && kind == JsonValueKind.Object))
            return Deferred(() =>
            {
                var data = saved as JsonObject ?? new JsonObject();
                return ObjectFields(data, fallback as JsonObject ?? DefaultObject(type), type, () => write(data));
            });

        if (type?.IsEnum == true)
            return EnumEditor(name, visible, type, write);
        if (type == typeof(bool) || (type is null && kind is JsonValueKind.True or JsonValueKind.False))
            return BooleanEditor(name, visible, write);
        if (IsNumber(type) || (type is null && kind == JsonValueKind.Number))
            return NumberEditor(name, visible, declaredType, write);
        if (type == typeof(DateTime))
            return DateTimeEditor(name, visible, write);

        return TextEditor(name, visible, write);
    }

    private static bool IsMarketSettings(Type? type) => type == typeof(MarketSessionsSettings) ||
        type == typeof(SessionWindowSettings) || type == typeof(TwsOverridesSettings);

    private static Control MarketReference(string name, JsonNode? value)
    {
        var label = PropertyLabel(name);
        return value switch
        {
            JsonObject nested => Section(label, Deferred(() =>
            {
                var panel = new StackPanel { Spacing = 6 };
                foreach (var (key, entry) in nested)
                    panel.Children.Add(MarketReference(key, entry));
                return panel;
            }), name),
            JsonArray days when name.Equals(nameof(MarketSessionsSettings.TradingDays), StringComparison.OrdinalIgnoreCase) =>
                Field(label, ReadOnlyText(days.Count == 0 ? "None configured" :
                    string.Join(", ", days.Select(TradingDayLabel))), name),
            JsonArray records when records.Any(entry => entry is JsonObject) =>
                Section(label, Deferred(() => ReadOnlyRecords(records)), name),
            _ => Field(label, ReadOnlyText(value), name)
        };
    }

    private static string TradingDayLabel(JsonNode? value)
    {
        var label = DisplayValue(value);
        return Enum.TryParse<DayOfWeek>(label, true, out var day) && Enum.IsDefined(day)
            ? day.ToString() : label;
    }

    private static Control ReadOnlyRecords(JsonArray data)
    {
        var panel = new StackPanel { Spacing = 6 };
        foreach (var record in data)
        {
            var text = record is JsonObject entry
                ? string.Join(" · ", entry.OrderBy(pair => pair.Key != "Date")
                    .Select(pair => ReadOnlyValue(pair.Value)).Where(value => value != "—"))
                : ReadOnlyValue(record);
            panel.Children.Add(ReadOnlyText(text));
        }
        return panel;
    }

    private static TextBlock ReadOnlyText(JsonNode? value) => ReadOnlyText(ReadOnlyValue(value));

    private static TextBlock ReadOnlyText(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
    };

    private static string ReadOnlyValue(JsonNode? value) => value switch
    {
        JsonArray array => array.Count == 0 ? "None configured" : string.Join(", ", array.Select(ReadOnlyValue)),
        JsonValue scalar when scalar.TryGetValue<bool>(out var enabled) => enabled ? "On" : "Off",
        null => "—",
        _ => DisplayValue(value)
    };

    private Control ArrayFields(string name, JsonArray data, Type? itemType, Action changed)
    {
        var rows = new StackPanel { Spacing = 6 };
        var items = new StackPanel { Spacing = 6 };
        var noun = CollectionNoun(name);
        var add = new IconButton { Glyph = "Add", Label = $"Add {noun}" };
        var type = new ComboBox { ItemsSource = ValueTypes, SelectedIndex = 0, MinWidth = 110 };
        AutomationProperties.SetName(type, $"New {noun.ToLowerInvariant()} type");
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (itemType is null)
            tools.Children.Add(type);
        tools.Children.Add(add);
        rows.Children.Add(items);
        rows.Children.Add(tools);

        add.Click += (_, _) =>
        {
            data.Add(itemType is null ? NewValue(type.SelectedIndex) : DefaultValue(itemType));
            changed();
            Refresh(data.Count - 1);
        };

        Refresh();
        return rows;

        void Refresh(int? openPosition = null)
        {
            items.Children.Clear();
            if (data.Count == 0)
                items.Children.Add(new TextBlock { Text = $"No {noun.ToLowerInvariant()}s" });
            for (var index = 0; index < data.Count; index++)
            {
                var position = index;
                var item = data[index];
                var label = EntryLabel(noun, item, index);
                void Save(JsonNode? value)
                {
                    if (!ReferenceEquals(data[position], value))
                        data[position] = value;
                    changed();
                }

                var editor = item is null && itemType is null ? UnknownEmpty(label, Save)
                    : ValueEditor(label, item, item, itemType, Save);
                if (IsGroup(item, itemType))
                {
                    var section = Section(label, editor, label);
                    section.IsExpanded = position == openPosition;
                    editor = section;
                }
                else
                    editor = Field(label, editor, label);

                var up = ItemButton("Up", $"Move {noun.ToLowerInvariant()} {index + 1} up", index > 0, () => Move(position, position - 1));
                var down = ItemButton("Down", $"Move {noun.ToLowerInvariant()} {index + 1} down", index < data.Count - 1, () => Move(position, position + 1));
                var remove = ItemButton("Close", $"Remove {noun.ToLowerInvariant()} {index + 1}", true, () =>
                {
                    data.RemoveAt(position);
                    changed();
                    Refresh();
                });
                items.Children.Add(RowWithButtons(editor, up, down, remove));
            }
        }

        void Move(int from, int to)
        {
            var item = data[from];
            data.RemoveAt(from);
            data.Insert(to, item);
            changed();
            Refresh();
        }
    }

    private static Control DictionaryFields(JsonObject data, Action changed)
    {
        var rows = new StackPanel { Spacing = 6 };
        var items = new StackPanel { Spacing = 6 };
        var keyInput = new TextBox { PlaceholderText = "New key", MinWidth = 110 };
        AutomationProperties.SetName(keyInput, "New key");
        var add = new IconButton { Glyph = "Add", Label = "Add entry", IsEnabled = false };
        keyInput.TextChanged += (_, _) => add.IsEnabled = CanUse(keyInput.Text);
        add.Click += (_, _) =>
        {
            if (!CanUse(keyInput.Text))
                return;
            data.Add(keyInput.Text!.Trim(), JsonValue.Create(""));
            keyInput.Clear();
            changed();
            Refresh();
        };
        rows.Children.Add(items);
        rows.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { keyInput, add } });
        Refresh();
        return rows;

        bool CanUse(string? value) => !string.IsNullOrWhiteSpace(value) &&
            !data.Any(pair => pair.Key.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase));

        void Refresh()
        {
            items.Children.Clear();
            foreach (var (key, value) in data)
            {
                var entryKey = key;
                var name = new TextBox { Text = key, MinWidth = 110 };
                AutomationProperties.SetName(name, $"Key for {key}");
                var rename = new IconButton { Glyph = "Rename", Label = "Rename", IsEnabled = false };
                name.TextChanged += (_, _) => rename.IsEnabled = CanUse(name.Text);
                rename.Click += (_, _) =>
                {
                    if (!CanUse(name.Text))
                        return;
                    var index = data.IndexOf(entryKey);
                    var current = data[entryKey];
                    data.RemoveAt(index);
                    data.Insert(index, name.Text!.Trim(), current);
                    changed();
                    Refresh();
                };
                var input = TextEditor(key, value, updated =>
                {
                    data[entryKey] = updated;
                    changed();
                });
                var remove = ItemButton("Close", $"Remove {key}", true, () =>
                {
                    data.Remove(entryKey);
                    changed();
                    Refresh();
                });
                items.Children.Add(RowWithButtons(TwoColumns(name, input), rename, remove));
            }
        }
    }

    private static Control EnumEditor(string name, JsonNode? current, Type type, Action<JsonNode?> write)
    {
        var values = Enum.GetNames(type);
        var text = DisplayValue(current);
        var selected = Enum.TryParse(type, text, ignoreCase: true, out var value) && value is not null
            ? Enum.GetName(type, value) : null;
        var combo = new ComboBox
        {
            ItemsSource = values,
            SelectedItem = selected,
            PlaceholderText = "Select a value",
            MinWidth = 150
        };
        AutomationProperties.SetName(combo, name);
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is string choice)
                write(JsonValue.Create(choice));
        };
        return combo;
    }

    private static Control BooleanEditor(string name, JsonNode? current, Action<JsonNode?> write)
    {
        var toggle = new ToggleSwitch
        {
            IsChecked = current?.GetValueKind() == JsonValueKind.True,
            OnContent = "On", OffContent = "Off"
        };
        AutomationProperties.SetName(toggle, name);
        toggle.IsCheckedChanged += (_, _) => write(JsonValue.Create(toggle.IsChecked == true));
        return toggle;
    }

    private static Control NumberEditor(string name, JsonNode? current, Type? declaredType, Action<JsonNode?> write)
    {
        var text = DisplayValue(current);
        var valid = decimal.TryParse(text, NumberStyles.Float, Invariant, out var value);
        var integral = (Nullable.GetUnderlyingType(declaredType ?? typeof(decimal)) ?? declaredType) == typeof(int);
        var number = new NumericUpDown
        {
            Minimum = integral ? int.MinValue : decimal.MinValue,
            Maximum = integral ? int.MaxValue : decimal.MaxValue,
            Increment = integral ? 1m : 0.1m,
            FormatString = integral ? "0" : "0.############################",
            NumberFormat = Invariant.NumberFormat,
            ParsingNumberStyle = integral ? NumberStyles.Integer : NumberStyles.Float,
            PlaceholderText = Nullable.GetUnderlyingType(declaredType ?? typeof(decimal)) is not null ? "Default" : "Enter a number",
            MaxWidth = 240,
            MinWidth = 120,
            HorizontalAlignment = HorizontalAlignment.Left,
            Value = valid && (!integral || value is >= int.MinValue and <= int.MaxValue) ? value : null
        };
        AutomationProperties.SetName(number, name);
        number.ValueChanged += (_, args) =>
        {
            if (args.NewValue is { } updated)
                write(JsonValue.Create(updated));
            else if (Nullable.GetUnderlyingType(declaredType ?? typeof(decimal)) is not null)
                write(null);
        };
        return number;
    }

    private static Control DateTimeEditor(string name, JsonNode? current, Action<JsonNode?> write)
    {
        var text = DisplayValue(current);
        var dateText = text[..Math.Min(10, text.Length)];
        if (text.Length != 0 && !DateTime.TryParseExact(dateText, "yyyy-MM-dd", Invariant, DateTimeStyles.None, out _))
            return TextEditor(name, current, write, "ISO date and time", allowNull: true);

        var calendar = DatePicker(name, dateText);
        var time = new TextBox
        {
            Text = text.Length > 10 ? text[10..].TrimStart('T', ' ') : "",
            PlaceholderText = "Optional time and offset"
        };
        AutomationProperties.SetName(time, $"{name} time");
        calendar.SelectedDateChanged += (_, _) => Save();
        time.TextChanged += (_, _) => Save();
        return TwoColumns(calendar, time);

        void Save()
        {
            var timeText = time.Text?.Trim() ?? "";
            var date = calendar.SelectedDate?.ToString("yyyy-MM-dd", Invariant);
            write(date is null ? null : JsonValue.Create(timeText.Length == 0 ? date : $"{date}T{timeText}"));
        }
    }

    private static CalendarDatePicker DatePicker(string name, string text)
    {
        var valid = DateTime.TryParseExact(text, "yyyy-MM-dd", Invariant, DateTimeStyles.None, out var date);
        var calendar = new CalendarDatePicker
        {
            SelectedDateFormat = CalendarDatePickerFormat.Custom,
            CustomDateFormatString = "yyyy-MM-dd",
            SelectedDate = valid ? date : null,
            PlaceholderText = "YYYY-MM-DD",
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 155
        };
        AutomationProperties.SetName(calendar, name);
        calendar.DateValidationError += (_, args) => args.ThrowException = false;
        return calendar;
    }

    private static Control TextEditor(string name, JsonNode? current, Action<JsonNode?> write,
        string? hint = null, bool allowNull = false)
    {
        var text = new TextBox { Text = DisplayValue(current), PlaceholderText = hint };
        AutomationProperties.SetName(text, name);
        text.TextChanged += (_, _) =>
            write(allowNull && string.IsNullOrEmpty(text.Text) ? null : JsonValue.Create(text.Text ?? ""));
        return text;
    }

    private Control UnknownEmpty(string name, Action<JsonNode?> write)
    {
        var choices = new ComboBox { ItemsSource = ValueTypes[..^1], PlaceholderText = "Unset", MinWidth = 110 };
        AutomationProperties.SetName(choices, $"Value type for {name}");
        var holder = new ContentControl { Content = choices };
        choices.SelectionChanged += (_, _) =>
        {
            if (choices.SelectedIndex < 0)
                return;
            var value = NewValue(choices.SelectedIndex);
            write(value);
            var editor = ValueEditor(name, value, value, null, write);
            holder.Content = IsGroup(value, null) ? Section(name, editor, name) : editor;
        };
        return holder;
    }

    private static JsonNode? NewValue(int selection) => selection switch
    {
        0 => JsonValue.Create(""),
        1 => JsonValue.Create(0),
        2 => JsonValue.Create(false),
        3 => new JsonObject(),
        4 => new JsonArray(),
        _ => null
    };

    private static JsonObject? DefaultObject(Type? type) => IsModelObject(type) ? DefaultValue(type!) as JsonObject : null;

    private static JsonNode? DefaultValue(Type type)
    {
        var value = type == typeof(string) ? "" : Activator.CreateInstance(type);
        return JsonSerializer.SerializeToNode(value, type, DisplayOptions);
    }

    private static Type? CollectionItem(Type? type)
    {
        if (type?.IsArray == true)
            return type.GetElementType();
        return type?.IsGenericType == true && type.GetGenericTypeDefinition() == typeof(List<>)
            ? type.GetGenericArguments()[0] : null;
    }

    private static bool IsModelObject(Type? type) => type is { IsClass: true } &&
        type.Namespace is "IbSwingTrader.Domain.Settings" or "IbSwingTrader.Domain.Market";

    private static bool IsGroup(JsonNode? value, Type? type) =>
        IsModelObject(type) || CollectionItem(type) is not null ||
        (type?.IsGenericType == true && type.GetGenericTypeDefinition() == typeof(Dictionary<,>)) ||
        (type is null && value is JsonArray or JsonObject);

    private static bool IsNumber(Type? type) => type == typeof(int) || type == typeof(decimal) ||
        type == typeof(double) || type == typeof(long);

    private static string DisplayValue(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : value?.ToJsonString() ?? "";

    private static string CollectionNoun(string name) => name switch
    {
        "ScanCodes" => "Code",
        "SortColumns" or "Columns" => "Column",
        "AllowedOutcomesToEvaluate" or "CandidateOutcomesToRemove" or "EvaluationOutcomesToRemove" => "Outcome",
        "DenyList" => "Ticker",
        "AllowedStockTypeMarkers" => "Marker",
        "RejectTickersEndingWith" => "Suffix",
        _ => "Value"
    };

    private static string EntryLabel(string noun, JsonNode? node, int index)
    {
        var label = $"{noun} {index + 1}";
        if (node is not JsonObject record)
            return label;

        var title = DisplayValue(record[noun == "Code" ? "Code" : "Column"] ?? record["Name"]);
        return string.IsNullOrWhiteSpace(title) ? label : $"{label} · {title}";
    }

    private static Control Deferred(Func<Control> build) =>
        new DeferredContent(build);

    private sealed class DeferredContent(Func<Control> build) : ContentControl
    {
        internal void Realize()
        {
            Content ??= build();
        }
    }

    private static Expander Section(string label, Control content, string key)
    {
        var section = new Expander
        {
            Header = new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
            Tag = key,
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        ToolTip.SetTip((Control)section.Header, key);
        if (content is DeferredContent deferred)
        {
            section.PropertyChanged += (_, change) =>
            {
                if (change.Property == Expander.IsExpandedProperty && section.IsExpanded)
                    deferred.Realize();
            };
        }
        return section;
    }

    private static Grid Field(string label, Control editor, string key)
    {
        var caption = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(caption, key);
        return TwoColumns(caption, editor);
    }

    private static Grid TwoColumns(Control first, Control second)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,3*"), ColumnSpacing = 12 };
        Grid.SetColumn(second, 1);
        grid.Children.Add(first);
        grid.Children.Add(second);
        return grid;
    }

    private static Grid RowWithButtons(Control input, params Button[] buttons)
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Top };
        foreach (var button in buttons)
            actions.Children.Add(button);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(actions, 1);
        row.Children.Add(input);
        row.Children.Add(actions);
        return row;
    }

    private static Button ItemButton(string icon, string label, bool enabled, Action action)
    {
        var button = new IconButton { Glyph = icon, Label = label, IsEnabled = enabled, Padding = new Thickness(8, 4) };
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
        button.Click += (_, _) => action();
        return button;
    }

    private static string PropertyLabel(string name) => WordBoundary().Replace(name, " ");

    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex WordBoundary();
}

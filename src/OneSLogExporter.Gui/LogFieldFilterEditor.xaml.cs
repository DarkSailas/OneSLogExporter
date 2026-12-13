using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using OneSLogExporter.Core.Models;

namespace OneSLogExporter.Gui;

public partial class LogFieldFilterEditor : UserControl
{
    private sealed record Choice(string Name, string Text, bool NeedsKey)
    {
        public override string ToString() => Text;
    }

    private sealed record Operation(LogFieldOperation Code, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record Row(ComboBox Field, ComboBox Key, ComboBox Operator, TextBox Value);

    private static readonly Operation[] Operations =
    [
        new(LogFieldOperation.Contains, "Содержит"),
        new(LogFieldOperation.Equals, "Равно"),
        new(LogFieldOperation.NotContains, "Не содержит"),
        new(LogFieldOperation.NotEquals, "Не равно"),
        new(LogFieldOperation.AtLeast, "Не меньше (≥)"),
        new(LogFieldOperation.AtMost, "Не больше (≤)"),
        new(LogFieldOperation.Empty, "Пусто"),
        new(LogFieldOperation.NotEmpty, "Заполнено")
    ];

    private Choice[] _fields = [];
    private string[] _keys = [];
    private Func<LogFieldRule, string?>? _validate;
    private readonly Dictionary<Grid, Row> _rows = [];

    public event EventHandler? FiltersApplied;
    public IReadOnlyList<LogFieldRule> AppliedRules { get; private set; } = [];

    public static readonly DependencyProperty IsOpenProperty =
        DependencyProperty.Register(nameof(IsOpen), typeof(bool), typeof(LogFieldFilterEditor));

    private static readonly DependencyPropertyKey FilterLabelPropertyKey =
        DependencyProperty.RegisterReadOnly(nameof(FilterLabel), typeof(string), typeof(LogFieldFilterEditor),
            new PropertyMetadata("По полям ▾"));

    public static readonly DependencyProperty FilterLabelProperty = FilterLabelPropertyKey.DependencyProperty;

    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    public string FilterLabel => (string)GetValue(FilterLabelProperty);

    public LogFieldFilterEditor()
    {
        InitializeComponent();
        UpdateActions();
    }

    internal void Configure<T>()
    {
        _fields = LogFieldFilters<T>.Fields.Select(f => new Choice(f.Name, f.ToString(),
            f.ValueType == typeof(Dictionary<string, string>))).ToArray();
        _validate = rule => LogFieldFilters<T>.TryCompile(rule, out _, out var error) ? null : error;
    }

    internal void UpdateKeys(IEnumerable<string> keys)
    {
        _keys = keys.Distinct(StringComparer.Ordinal).Take(256).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var row in _rows.Values)
        {
            var text = row.Key.Text;
            row.Key.ItemsSource = _keys;
            row.Key.Text = text;
        }
    }

    internal void Restore(IEnumerable<LogFieldRule>? rules)
    {
        var candidates = rules?.Take(32).ToArray() ?? [];
        var accepted = candidates.Where(rule => rule is not null && _validate?.Invoke(rule) is null).ToArray();
        RuleRows.Children.Clear();
        _rows.Clear();
        foreach (var rule in accepted)
            AddRow(rule);
        SetApplied(accepted);
        if (accepted.Length != candidates.Length)
        {
            SetCurrentValue(IsOpenProperty, true);
            ShowFeedback("Некоторые условия из профиля недоступны.");
        }
    }

    private Row AddRow(LogFieldRule? rule)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        foreach (var width in new[] { new GridLength(2.4, GridUnitType.Star), new GridLength(1.4, GridUnitType.Star),
                     new GridLength(145), new GridLength(2, GridUnitType.Star), GridLength.Auto })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });

        var field = new ComboBox
        {
            ItemsSource = _fields, IsEditable = true, IsTextSearchEnabled = true, MaxDropDownHeight = 320,
            SelectedItem = _fields.FirstOrDefault(f => f.Name == rule?.Field)
        };
        var key = new ComboBox { ItemsSource = _keys, IsEditable = true, Text = rule?.Key ?? "" };
        var operation = new ComboBox
        {
            ItemsSource = Operations,
            SelectedItem = Operations.FirstOrDefault(o => o.Code == rule?.Operation) ?? Operations[0]
        };
        var value = new TextBox { Text = rule?.Value ?? "" };
        var remove = new Button { Content = "Убрать", Padding = new Thickness(7, 3, 7, 3) };
        AddControl(grid, field, 0, "Поле", "Выберите поле или введите его имя");
        AddControl(grid, key, 1, "Ключ свойства 1С", "Выберите ключ из журнала или введите его с учётом регистра");
        AddControl(grid, operation, 2, "Условие", null);
        AddControl(grid, value, 3, "Значение", "Введите значение для сравнения");
        AddControl(grid, remove, 4, "Убрать условие", null);

        var row = new Row(field, key, operation, value);
        field.SelectionChanged += (_, _) => UpdateRow(row);
        field.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => UpdateRow(row)));
        operation.SelectionChanged += (_, _) => UpdateRow(row);
        remove.Click += (_, _) =>
        {
            _rows.Remove(grid);
            RuleRows.Children.Remove(grid);
            ShowFeedback("");
            UpdateActions();
            AddButton.Focus();
        };
        UpdateRow(row);
        _rows.Add(grid, row);
        RuleRows.Children.Add(grid);
        UpdateActions();
        return row;
    }

    private static void AddControl(Grid grid, FrameworkElement control, int column, string name, string? tooltip)
    {
        var container = new StackPanel { Margin = new Thickness(0, 0, column < 4 ? 8 : 0, 0) };
        if (column < 4)
        {
            var label = new TextBlock { Text = name, Margin = new Thickness(0, 0, 0, 2) };
            label.SetResourceReference(TextBlock.ForegroundProperty, "MidAsh");
            container.Children.Add(label);
        }
        else
        {
            container.VerticalAlignment = VerticalAlignment.Bottom;
        }
        container.Children.Add(control);
        control.MinHeight = 30;
        control.ToolTip = tooltip;
        AutomationProperties.SetName(control, name);
        Grid.SetColumn(container, column);
        grid.Children.Add(container);
    }

    private Choice? ResolveField(ComboBox combo)
    {
        var text = combo.Text.Trim();
        return _fields.FirstOrDefault(f => string.Equals(f.Name, text, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(f.Text, text, StringComparison.OrdinalIgnoreCase)) ?? combo.SelectedItem as Choice;
    }

    private void UpdateRow(Row row)
    {
        var needsKey = ResolveField(row.Field)?.NeedsKey == true;
        if (row.Key.Parent is FrameworkElement container && container.Parent is Grid grid)
        {
            container.Visibility = needsKey ? Visibility.Visible : Visibility.Collapsed;
            grid.ColumnDefinitions[1].Width = needsKey ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        }
        row.Value.IsEnabled = (row.Operator.SelectedItem as Operation)?.Code
            is not (LogFieldOperation.Empty or LogFieldOperation.NotEmpty);
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 32)
        {
            ShowFeedback("Можно добавить до 32 условий.");
            return;
        }

        var row = AddRow(null);
        row.Field.Focus();
        row.Field.IsDropDownOpen = true;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        var rules = new List<LogFieldRule>(_rows.Count);
        foreach (var row in _rows.Values)
        {
            var field = ResolveField(row.Field);
            if (field is null)
            {
                ShowFeedback($"Условие {rules.Count + 1}. Выберите поле из списка.");
                row.Field.Focus();
                return;
            }

            var op = ((Operation)row.Operator.SelectedItem).Code;
            var rule = new LogFieldRule(field.Name, op, row.Value.Text, field.NeedsKey ? row.Key.Text : null);
            if (_validate?.Invoke(rule) is { } error)
            {
                ShowFeedback($"Условие {rules.Count + 1}. {error}");
                if (field.NeedsKey && string.IsNullOrWhiteSpace(row.Key.Text)) row.Key.Focus();
                else row.Value.Focus();
                return;
            }

            rules.Add(rule);
        }

        SetApplied(rules);
        FiltersApplied?.Invoke(this, EventArgs.Empty);
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        Restore(null);
        FiltersApplied?.Invoke(this, EventArgs.Empty);
        AddButton.Focus();
    }

    private void SetApplied(IReadOnlyList<LogFieldRule> rules)
    {
        AppliedRules = rules;
        SetValue(FilterLabelPropertyKey, rules.Count == 0 ? "По полям ▾" : $"По полям ({rules.Count}) ▾");
        ShowFeedback("");
        UpdateActions();
    }

    private void UpdateActions()
    {
        var hasRules = _rows.Count > 0 || AppliedRules.Count > 0;
        ApplyButton.Visibility = ResetButton.Visibility = hasRules ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowFeedback(string message)
    {
        Feedback.Text = message;
        Feedback.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}

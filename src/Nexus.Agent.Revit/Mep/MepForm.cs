using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Autodesk.Revit.DB;

namespace Nexus.Agent.Revit.Mep;

/// <summary>
/// A small form for the MEP tools: lengths typed in the project's units (1'-6", 450 mm…), numbers, choices and
/// check boxes. The last values are kept for the Revit session, so repeating a tool is one click.
/// </summary>
internal sealed class MepForm
{
    private static readonly Dictionary<string, string> Remembered = new(StringComparer.Ordinal);

    private readonly Document _doc;
    private readonly string _key;
    private readonly Window _window;
    private readonly StackPanel _fields = new();
    private readonly TextBlock _error = new() { Foreground = System.Windows.Media.Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly List<Func<string?>> _checks = new();
    private readonly List<Action> _remember = new();

    public MepForm(Document doc, string title, string intro)
    {
        _doc = doc;
        _key = title;
        _window = new Window
        {
            Title = "Nexus - " + title,
            SizeToContent = SizeToContent.Height,
            Width = 440,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ShowInTaskbar = false,
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
            FontSize = 13,
        };
        try { new WindowInteropHelper(_window).Owner = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle; } catch { /* centred on screen */ }

        var root = new DockPanel { Margin = new Thickness(20, 16, 20, 16) };
        var head = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        head.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold });
        head.Children.Add(new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), Foreground = System.Windows.Media.Brushes.DimGray });
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 84, Padding = new Thickness(10, 4, 10, 4) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 84, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(8, 0, 0, 0) };
        ok.Click += (_, _) =>
        {
            foreach (var check in _checks)
                if (check() is { } problem)
                {
                    _error.Text = problem;
                    return;
                }
            foreach (var r in _remember) r();
            _window.DialogResult = true;
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        DockPanel.SetDock(_error, Dock.Bottom);
        root.Children.Add(_error);
        root.Children.Add(_fields);
        _window.Content = root;
    }

    private string Key(string label) => _key + "|" + label;

    private void Label(string text) =>
        _fields.Children.Add(new TextBlock { Text = text, Margin = new Thickness(0, 10, 0, 4), FontWeight = FontWeights.SemiBold });

    /// <summary>A length in the project's units; read it after <see cref="Show"/> (feet).</summary>
    public Func<double> Length(string label, double defaultFeet, bool allowZero = false, string? hint = null)
    {
        Label(label);
        var units = _doc.GetUnits();
        string start = Remembered.TryGetValue(Key(label), out var kept) ? kept : UnitFormatUtils.Format(units, SpecTypeId.Length, defaultFeet, false);
        var box = new TextBox { Text = start, Padding = new Thickness(4, 3, 4, 3) };
        _fields.Children.Add(box);
        if (hint is not null) _fields.Children.Add(new TextBlock { Text = hint, Foreground = System.Windows.Media.Brushes.Gray, FontSize = 11, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap });
        double value = defaultFeet;
        _checks.Add(() =>
        {
            if (!UnitFormatUtils.TryParse(units, SpecTypeId.Length, box.Text, out value)) return $"{label}: '{box.Text}' is not a length.";
            if (value < 0 || (!allowZero && value <= 0)) return $"{label} must be more than zero.";
            return null;
        });
        _remember.Add(() => Remembered[Key(label)] = box.Text);
        return () => value;
    }

    public Func<int> Count(string label, int defaultValue, int min, int max)
    {
        Label(label);
        string start = Remembered.TryGetValue(Key(label), out var kept) ? kept : defaultValue.ToString();
        var box = new TextBox { Text = start, Padding = new Thickness(4, 3, 4, 3), Width = 80, HorizontalAlignment = HorizontalAlignment.Left };
        _fields.Children.Add(box);
        int value = defaultValue;
        _checks.Add(() => int.TryParse(box.Text.Trim(), out value) && value >= min && value <= max ? null : $"{label}: enter a whole number from {min} to {max}.");
        _remember.Add(() => Remembered[Key(label)] = box.Text);
        return () => value;
    }

    /// <summary>One of <paramref name="options"/>; returns its index.</summary>
    public Func<int> Choice(string label, params string[] options)
    {
        Label(label);
        var combo = new ComboBox { ItemsSource = options, Padding = new Thickness(4, 3, 4, 3) };
        combo.SelectedIndex = Remembered.TryGetValue(Key(label), out var kept) && Array.IndexOf(options, kept) is var i && i >= 0 ? i : 0;
        _fields.Children.Add(combo);
        _remember.Add(() => Remembered[Key(label)] = (string)combo.SelectedItem);
        return () => Math.Max(0, combo.SelectedIndex);
    }

    /// <summary>One of <paramref name="items"/> by name; returns the chosen item.</summary>
    public Func<T> Pick<T>(string label, IReadOnlyList<T> items, Func<T, string> name, T? preferred = default) where T : class
    {
        Label(label);
        var names = items.Select(name).ToList();
        var combo = new ComboBox { ItemsSource = names, Padding = new Thickness(4, 3, 4, 3) };
        int start = Remembered.TryGetValue(Key(label), out var kept) ? names.IndexOf(kept) : -1;
        if (start < 0 && preferred is not null) start = items.ToList().IndexOf(preferred);
        combo.SelectedIndex = Math.Max(0, start);
        _fields.Children.Add(combo);
        _checks.Add(() => items.Count == 0 ? $"{label}: there is nothing to choose in this model." : null);
        _remember.Add(() => { if (combo.SelectedItem is string s) Remembered[Key(label)] = s; });
        return () => items[Math.Max(0, combo.SelectedIndex)];
    }

    public Func<bool> Check(string text, bool defaultValue)
    {
        var box = new CheckBox { Content = text, Margin = new Thickness(0, 10, 0, 0) };
        box.IsChecked = Remembered.TryGetValue(Key(text), out var kept) ? kept == "1" : defaultValue;
        _fields.Children.Add(box);
        _remember.Add(() => Remembered[Key(text)] = box.IsChecked == true ? "1" : "0");
        return () => box.IsChecked == true;
    }

    public void Note(string text) =>
        _fields.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Foreground = System.Windows.Media.Brushes.DimGray });

    public bool Show() => _window.ShowDialog() == true;
}

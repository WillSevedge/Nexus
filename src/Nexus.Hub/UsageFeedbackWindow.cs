using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Nexus.Contracts;
using Nexus.Hub.Core.Usage;

namespace Nexus.Hub;

/// <summary>
/// ⋯ › Report time saved: one task, in the person's own numbers — how long it takes the usual way, how long with AI
/// or Nexus (checking and corrections included), how often, and whether it worked. This is what turns usage counts
/// into a defensible time-saved figure.
/// </summary>
internal sealed class UsageFeedbackWindow : Window
{
    private static readonly string[] Categories =
    {
        "Drawing checks and verification", "List comparisons (instruments, lines, equipment)", "PDF extraction and documents",
        "Excel formulas and spreadsheets", "Calculations and technical research", "Codes, standards and regulatory research",
        "Scripts and automation", "Sheets, title blocks and revisions", "Modeling and drafting", "Other",
    };

    private readonly TextBox _task = new() { MinWidth = 420 };
    private readonly ComboBox _category = new() { IsEditable = true, MinWidth = 420 };
    private readonly ComboBox _helper = new() { Width = 200 };
    private readonly TextBox _manual = new() { Width = 90 };
    private readonly TextBox _assisted = new() { Width = 90 };
    private readonly TextBox _perMonth = new() { Width = 90 };
    private readonly CheckBox _worked = new() { Content = "It worked (the result was usable after checking)", IsChecked = true, Margin = new Thickness(0, 12, 0, 0) };
    private readonly TextBox _note = new() { MinWidth = 420, Height = 56, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock _estimate = new() { Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _error = new() { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };

    public UsageFeedback? Result { get; private set; }

    public UsageFeedbackWindow()
    {
        Title = "Report time saved";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Nexus.Background");
        SetResourceReference(ForegroundProperty, "Nexus.Text");
        if (TryFindResource("Nexus.Font") is System.Windows.Media.FontFamily font) FontFamily = font;
        try { Icon = Application.Current?.MainWindow?.Icon; } catch { /* default icon */ }

        foreach (var c in Categories) _category.Items.Add(c);
        _helper.Items.Add("AI");
        _helper.Items.Add("Nexus");
        _helper.Items.Add("AI and Nexus");
        _helper.SelectedIndex = 0;
        _error.SetResourceReference(TextBlock.ForegroundProperty, "Nexus.Danger");

        var form = new StackPanel { Margin = new Thickness(24, 20, 24, 16), MaxWidth = 520 };
        form.Children.Add(Styled(new TextBlock { Text = "Report time saved" }, "Nexus.Text.Heading"));
        form.Children.Add(Styled(new TextBlock
        {
            Text = "One task you did with help. Your numbers, not a guess by Nexus: they are what the time-saved figure in the usage report is made of.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4),
        }, "Nexus.Text.Secondary"));

        form.Children.Add(Label("Task"));
        form.Children.Add(_task);
        form.Children.Add(Hint("e.g. \"Check the instrument list against the P&IDs\""));
        form.Children.Add(Label("Kind of task"));
        form.Children.Add(_category);
        form.Children.Add(Label("What helped"));
        form.Children.Add(_helper);

        var numbers = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        for (int i = 0; i < 3; i++) numbers.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        AddNumber(numbers, 0, "Minutes the usual way", _manual);
        AddNumber(numbers, 1, "Minutes with help", _assisted);
        AddNumber(numbers, 2, "Times a month", _perMonth);
        form.Children.Add(numbers);
        form.Children.Add(Hint("\"With help\" includes writing the prompt, checking the result and fixing it."));
        form.Children.Add(_worked);
        form.Children.Add(Label("Note (optional)"));
        form.Children.Add(_note);
        form.Children.Add(_estimate);
        form.Children.Add(_error);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var save = Styled(new Button { Content = "Record", IsDefault = true }, "Nexus.PrimaryButton");
        var cancel = Styled(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) }, "Nexus.CommandButton");
        save.Click += (_, _) => OnSave();
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        form.Children.Add(buttons);
        Content = form;

        foreach (var box in new[] { _manual, _assisted, _perMonth }) box.TextChanged += (_, _) => UpdateEstimate();
        _worked.Click += (_, _) => UpdateEstimate();
        Loaded += (_, _) => _task.Focus();
        UpdateEstimate();
    }

    private void AddNumber(Grid grid, int column, string label, TextBox box)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        panel.Children.Add(Label(label));
        panel.Children.Add(box);
        Grid.SetColumn(panel, column);
        grid.Children.Add(panel);
    }

    private static bool TryNumber(TextBox box, out double value) =>
        double.TryParse(box.Text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out value) && value >= 0
        || double.TryParse(box.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value >= 0;

    private UsageFeedback? Read(out string? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(_task.Text)) problem = "Describe the task.";
        else if (!TryNumber(_manual, out _)) problem = "Minutes the usual way: a number.";
        else if (!TryNumber(_assisted, out _)) problem = "Minutes with help: a number.";
        else if (!TryNumber(_perMonth, out _)) problem = "Times a month: a number (it can be less than 1, e.g. 0.5 for every other month).";
        if (problem is not null) return null;
        TryNumber(_manual, out double manual);
        TryNumber(_assisted, out double assisted);
        TryNumber(_perMonth, out double perMonth);
        return new UsageFeedback
        {
            Task = _task.Text.Trim(),
            Category = string.IsNullOrWhiteSpace(_category.Text) ? null : _category.Text.Trim(),
            Helper = _helper.SelectedItem as string ?? "AI",
            ManualMinutes = manual,
            AssistedMinutes = assisted,
            TimesPerMonth = perMonth,
            Successful = _worked.IsChecked == true,
            Note = string.IsNullOrWhiteSpace(_note.Text) ? null : _note.Text.Trim(),
        };
    }

    private void UpdateEstimate()
    {
        var f = Read(out _);
        _estimate.Text = f is null ? "" : !f.Successful
            ? "Recorded as a task where help did not work: it counts as no time saved."
            : f.AssistedMinutes >= f.ManualMinutes
                ? "Not faster with help: it counts as no time saved (still worth recording)."
                : $"By these numbers: about {UsageReport.HoursSaved(f):0.#} hours a month.";
    }

    private void OnSave()
    {
        var f = Read(out var problem);
        if (f is null)
        {
            _error.Text = problem;
            _error.Visibility = Visibility.Visible;
            return;
        }
        Result = f;
        DialogResult = true;
    }

    private TextBlock Label(string text) => new() { Text = text, Margin = new Thickness(0, 12, 0, 4), FontWeight = FontWeights.SemiBold };
    private TextBlock Hint(string text) => Styled(new TextBlock { Text = text, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap }, "Nexus.Text.Secondary");

    private T Styled<T>(T element, string? style) where T : FrameworkElement
    {
        if (style is not null && TryFindResource(style) is Style s) element.Style = s;
        return element;
    }
}

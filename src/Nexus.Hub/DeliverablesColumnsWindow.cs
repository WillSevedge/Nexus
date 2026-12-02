using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Nexus.Hub.Core.Excel;

namespace Nexus.Hub;

/// <summary>
/// List columns…: where the deliverables list is in the workbook. Pick the worksheet, the header row and the column
/// of each field (the drawing number is required); the preview shows the list as Nexus will read it. Saved per
/// workbook. "Find automatically" goes back to finding the list by its headers.
/// </summary>
internal sealed class DeliverablesColumnsWindow : Window
{
    private static readonly (string Field, string Label)[] FieldLabels =
    {
        (DeliverablesLayout.Number, "Drawing number (required)"),
        (DeliverablesLayout.Title, "Drawing title"),
        (DeliverablesLayout.Rev, "Revision"),
        (DeliverablesLayout.Date, "Date"),
        (DeliverablesLayout.Status, "Status"),
        (DeliverablesLayout.Discipline, "Discipline"),
        (DeliverablesLayout.Type, "Type"),
    };

    private static readonly ListHeader None = new(0, "(not used)");

    private readonly IReadOnlyDictionary<string, IListGrid> _sheets;
    private readonly ComboBox _sheet = new() { MinWidth = 220 };
    private readonly TextBox _headerRow = new() { Width = 64 };
    private readonly Dictionary<string, ComboBox> _fields = new(StringComparer.OrdinalIgnoreCase);
    private readonly DataGrid _preview;
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private readonly Button _save;
    private bool _loading;

    /// <summary>The layout chosen; null when "Find automatically" was picked.</summary>
    public DeliverablesLayout? Result { get; private set; }

    public DeliverablesColumnsWindow(string workbookName, IReadOnlyDictionary<string, IListGrid> sheets, DeliverablesLayout? start)
    {
        _sheets = sheets;
        Title = "List columns — " + workbookName;
        Width = 1080;
        Height = 680;
        MinWidth = 820;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Nexus.Background");
        SetResourceReference(ForegroundProperty, "Nexus.Text");
        if (TryFindResource("Nexus.Font") is System.Windows.Media.FontFamily font) FontFamily = font;
        try { Icon = Application.Current?.MainWindow?.Icon; } catch { /* default icon */ }

        var root = new DockPanel { Margin = new Thickness(24, 20, 24, 16) };

        // Heading
        var head = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(head, Dock.Top);
        head.Children.Add(Styled(new TextBlock { Text = "Deliverables list columns" }, "Nexus.Text.Heading"));
        head.Children.Add(Styled(new TextBlock
        {
            Text = "Where the drawing list is in " + workbookName + ": the worksheet, the row with the column headers, and the column of each field. " +
                   "Drawings are matched to sheets by their number. Nexus only reads these cells.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
        }, "Nexus.Text.Secondary"));
        root.Children.Add(head);

        // Buttons
        var buttons = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        var auto = Styled(new Button { Content = "Find automatically", ToolTip = "Forget this choice: find the list by its headers (Dwg/Doc No., Drawing Title, Rev…)" }, "Nexus.SecondaryButton");
        auto.Click += (_, _) => { Result = null; DialogResult = true; };
        DockPanel.SetDock(auto, Dock.Left);
        buttons.Children.Add(auto);
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _save = Styled(new Button { Content = "Use these columns", IsDefault = true }, "Nexus.PrimaryButton");
        _save.Click += (_, _) => { Result = Current(); DialogResult = true; };
        var cancel = Styled(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) }, "Nexus.CommandButton");
        right.Children.Add(_save);
        right.Children.Add(cancel);
        buttons.Children.Add(right);
        root.Children.Add(buttons);

        // Form (left) and preview (right)
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var form = new StackPanel();
        var formCard = Styled(new Border { Padding = new Thickness(16), Child = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } }, "Nexus.Card");
        body.Children.Add(formCard);

        form.Children.Add(Label("Worksheet"));
        _sheet.ItemsSource = sheets.Keys.ToList();
        _sheet.SelectionChanged += (_, _) => { if (!_loading) SheetChanged(); };
        form.Children.Add(_sheet);

        form.Children.Add(Label("Header row"));
        var rowLine = new StackPanel { Orientation = Orientation.Horizontal };
        _headerRow.LostFocus += (_, _) => { if (!_loading) HeaderRowChanged(); };
        _headerRow.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { HeaderRowChanged(); e.Handled = true; } };
        rowLine.Children.Add(_headerRow);
        var find = Styled(new Button { Content = "Find headers", Margin = new Thickness(8, 0, 0, 0), ToolTip = "Find the header row and columns on this worksheet" }, "Nexus.CommandButton");
        find.Click += (_, _) => SheetChanged();
        rowLine.Children.Add(find);
        form.Children.Add(rowLine);

        foreach (var (field, label) in FieldLabels)
        {
            form.Children.Add(Label(label));
            var combo = new ComboBox { MinWidth = 220 };
            combo.SelectionChanged += (_, _) => { if (!_loading) UpdatePreview(); };
            _fields[field] = combo;
            form.Children.Add(combo);
        }

        var previewPanel = new DockPanel();
        DockPanel.SetDock(_summary, Dock.Top);
        previewPanel.Children.Add(_summary);
        _preview = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent,
            RowBackground = System.Windows.Media.Brushes.Transparent, EnableRowVirtualization = true,
        };
        _preview.SetResourceReference(DataGrid.HorizontalGridLinesBrushProperty, "Nexus.Border");
        foreach (var (header, path) in new[] { ("Row", nameof(Deliverable.Row)), ("Number", nameof(Deliverable.Number)), ("Title", nameof(Deliverable.Title)),
                     ("Rev", nameof(Deliverable.Rev)), ("Date", nameof(Deliverable.Date)), ("Status", nameof(Deliverable.Status)),
                     ("Discipline", nameof(Deliverable.Discipline)), ("Type", nameof(Deliverable.Type)) })
            _preview.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(path) });
        previewPanel.Children.Add(_preview);
        var previewCard = Styled(new Border { Padding = new Thickness(16), Child = previewPanel }, "Nexus.Card");
        Grid.SetColumn(previewCard, 2);
        body.Children.Add(previewCard);
        root.Children.Add(body);
        Content = root;

        // Start: the saved/found layout, else the first worksheet that looks like a list.
        _loading = true;
        string? sheet = start is { Sheet.Length: > 0 } && sheets.ContainsKey(start.Sheet) ? sheets.Keys.First(k => string.Equals(k, start.Sheet, StringComparison.OrdinalIgnoreCase)) : null;
        sheet ??= sheets.Keys.OrderByDescending(k => k.Contains("Deliverable", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
        _sheet.SelectedItem = sheet;
        _loading = false;
        if (sheet is not null && start is { Sheet.Length: > 0 } && string.Equals(start.Sheet, sheet, StringComparison.OrdinalIgnoreCase))
            Load(Deliverables.Resolve(sheets[sheet], start));
        else
            SheetChanged();
    }

    private IListGrid? Sheet => _sheet.SelectedItem is string name && _sheets.TryGetValue(name, out var g) ? g : null;

    private int HeaderRow => int.TryParse(_headerRow.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) && r > 0 ? r : 0;

    /// <summary>A new worksheet (or Find headers): its header row and columns found from the headers, when there are any.</summary>
    private void SheetChanged()
    {
        if (Sheet is not { } grid) return;
        var found = Deliverables.Detect(grid);
        Load(found ?? new DeliverablesLayout { Sheet = grid.Name, HeaderRow = FirstFilledRow(grid) });
    }

    /// <summary>Another header row: keep the fields whose header text is in the new row.</summary>
    private void HeaderRowChanged()
    {
        if (Sheet is not { } grid || HeaderRow == 0) return;
        var layout = Current();
        layout.Columns.Clear(); // match by header text only in a new row
        Load(Deliverables.Resolve(grid, layout));
    }

    private void Load(DeliverablesLayout layout)
    {
        if (Sheet is not { } grid) return;
        _loading = true;
        _headerRow.Text = layout.HeaderRow > 0 ? layout.HeaderRow.ToString(CultureInfo.InvariantCulture) : "";
        var headers = new List<ListHeader> { None };
        headers.AddRange(Deliverables.Headers(grid, layout.HeaderRow));
        foreach (var (field, combo) in _fields)
        {
            combo.ItemsSource = headers;
            int column = layout.Column(field);
            combo.SelectedItem = headers.FirstOrDefault(h => h.Column == column && column > 0) ?? None;
        }
        _loading = false;
        UpdatePreview();
    }

    private DeliverablesLayout Current()
    {
        var layout = new DeliverablesLayout { Sheet = Sheet?.Name ?? "", HeaderRow = HeaderRow, Chosen = true };
        foreach (var (field, combo) in _fields)
            if (combo.SelectedItem is ListHeader { Column: > 0 } h)
            {
                layout.Columns[field] = h.Column;
                layout.Headers[field] = h.Text;
            }
        return layout;
    }

    private void UpdatePreview()
    {
        var layout = Current();
        bool ok = Sheet is not null && layout.HeaderRow > 0 && layout.Column(DeliverablesLayout.Number) > 0;
        _save.IsEnabled = ok;
        if (!ok)
        {
            _preview.ItemsSource = null;
            _summary.Text = layout.HeaderRow == 0 ? "Enter the header row (the row with the column names)." : "Choose the column that holds the drawing numbers.";
            return;
        }
        var read = Deliverables.ReadWith(Sheet!, layout);
        _preview.ItemsSource = read.Items;
        _summary.Text = $"{read.Items.Count} drawing(s) read from '{layout.Sheet}'" +
                        (read.Unnumbered > 0 ? $" · {read.Unnumbered} row(s) with a title but no number (not compared)" : "") +
                        (read.Items.Count == 0 ? ". Nothing under these headers has a number: try another column or header row." : ".");
    }

    private static int FirstFilledRow(IListGrid grid)
    {
        for (int r = 1; r <= Math.Min(40, grid.LastRow); r++)
            if (Deliverables.Headers(grid, r).Count >= 2) return r;
        return 1;
    }

    private TextBlock Label(string text) => Styled(new TextBlock { Text = text, Margin = new Thickness(0, 12, 0, 4), FontWeight = FontWeights.SemiBold }, null);

    private T Styled<T>(T element, string? style) where T : FrameworkElement
    {
        if (style is not null && TryFindResource(style) is Style s) element.Style = s;
        return element;
    }
}

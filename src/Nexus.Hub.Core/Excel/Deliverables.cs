using System.Globalization;
using ClosedXML.Excel;

namespace Nexus.Hub.Core.Excel;

/// <summary>One drawing or document on the workbook's deliverables list.</summary>
public sealed class Deliverable
{
    public int Row { get; init; }
    public string Number { get; init; } = "";
    public string Title { get; init; } = "";
    public string Rev { get; init; } = "";
    public string Date { get; init; } = "";
    public string Status { get; init; } = "";
    public string Discipline { get; init; } = "";
    public string Type { get; init; } = "";
}

/// <summary>
/// Where the deliverables list is: the worksheet, its header row, and which column holds each field (by header
/// text, with the column number as a fallback when the header was renamed). Chosen in "List columns…", or found
/// automatically from the headers.
/// </summary>
public sealed class DeliverablesLayout
{
    public const string Number = "Number", Title = "Title", Rev = "Rev", Date = "Date", Status = "Status", Discipline = "Discipline", Type = "Type";
    public static readonly string[] Fields = { Number, Title, Rev, Date, Status, Discipline, Type };

    public string Sheet { get; set; } = "";
    public int HeaderRow { get; set; }
    /// <summary>Field → header text in the header row.</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Field → column number (1 = A), used when the header text is no longer found.</summary>
    public Dictionary<string, int> Columns { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>False when found from the headers; true when picked by the user.</summary>
    public bool Chosen { get; set; }

    public int Column(string field) => Columns.TryGetValue(field, out int c) ? c : 0;

    public DeliverablesLayout Clone() => new()
    {
        Sheet = Sheet, HeaderRow = HeaderRow, Chosen = Chosen,
        Headers = new(Headers, StringComparer.OrdinalIgnoreCase), Columns = new(Columns, StringComparer.OrdinalIgnoreCase),
    };
}

/// <summary>A worksheet's cells as text (what Excel shows): from the saved file or from Excel while it is open.</summary>
public interface IListGrid
{
    string Name { get; }
    int LastRow { get; }
    int LastColumn { get; }
    string Text(int row, int column);
}

/// <summary>Cells already read into memory (from Excel's own values).</summary>
public sealed class TextGrid : IListGrid
{
    private readonly string[,] _cells;
    private readonly int _firstRow, _firstColumn;

    /// <param name="cells">Zero-based; [0,0] is the cell at <paramref name="firstRow"/>, <paramref name="firstColumn"/>.</param>
    public TextGrid(string name, string[,] cells, int firstRow = 1, int firstColumn = 1)
    {
        Name = name;
        _cells = cells;
        _firstRow = firstRow;
        _firstColumn = firstColumn;
    }

    public string Name { get; }
    public int LastRow => _firstRow + _cells.GetLength(0) - 1;
    public int LastColumn => _firstColumn + _cells.GetLength(1) - 1;

    public string Text(int row, int column)
    {
        int r = row - _firstRow, c = column - _firstColumn;
        return r < 0 || c < 0 || r >= _cells.GetLength(0) || c >= _cells.GetLength(1) ? "" : _cells[r, c] ?? "";
    }
}

/// <summary>A worksheet of the saved file (ClosedXML), read as Excel last calculated it.</summary>
internal sealed class SavedGrid : IListGrid
{
    private readonly IXLWorksheet _ws;
    public SavedGrid(IXLWorksheet ws)
    {
        _ws = ws;
        LastRow = ws.LastRowUsed()?.RowNumber() ?? 0;
        LastColumn = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
    }
    public string Name => _ws.Name;
    public int LastRow { get; }
    public int LastColumn { get; }
    public string Text(int row, int column) => Deliverables.CellText(_ws.Cell(row, column));
}

/// <summary>What Nexus reads from the linked workbook: the deliverables list, and where Model Export is.</summary>
public sealed class DeliverablesWorkbook
{
    public string Path { get; init; } = "";
    public string ListSheet { get; set; } = "";
    public List<Deliverable> Items { get; } = new();
    /// <summary>Rows on the list without a drawing number (documents not numbered yet): not compared.</summary>
    public int Unnumbered { get; set; }
    /// <summary>Of those, rows whose Type is a document (specifications, scope of work...), not a drawing.</summary>
    public int UnnumberedDocuments { get; set; }
    /// <summary>The table Nexus fills (Model Export); null when the workbook has none.</summary>
    public ExcelTableInfo? ModelExport { get; set; }
    public List<string> Warnings { get; } = new();
    /// <summary>The layout the list was read with (found or chosen); null when no list was found.</summary>
    public DeliverablesLayout? Layout { get; set; }
    /// <summary>True when the list was read from Excel while open (unsaved changes included).</summary>
    public bool Live { get; set; }
    /// <summary>Every worksheet name, for "List columns…".</summary>
    public List<string> SheetNames { get; } = new();
}

/// <summary>One header cell: its column and text ("B · Dwg/Doc No.").</summary>
public sealed record ListHeader(int Column, string Text)
{
    public string Letter => ExcelCellWriter.ColumnLetters(Column);
    public override string ToString() => Text.Length > 0 ? $"{Letter} · {Text}" : Letter;
}

/// <summary>
/// Reads the deliverables list of a workbook such as the Budget Tool (the workbook is the source of truth: Nexus
/// only reads it, and only ever writes its Model Export table). The list is on the worksheet and columns chosen in
/// "List columns…"; otherwise it is found by its headers (Dwg/Doc No., Rev., Date, Status, Drawing Title...),
/// preferably on a worksheet called "Deliverables List". Values are the ones Excel shows: read from Excel itself
/// while the workbook is open there, otherwise as last calculated and saved.
/// </summary>
public static class Deliverables
{
    public const string ModelExportTable = "ModelExport";

    private static readonly string[] NumberHeaders = { "Dwg/Doc No.", "Dwg/Doc No", "Dwg No", "Dwg No.", "Dwg. No.", "Drawing No", "Drawing Number", "Sheet Number", "Sheet No", "Doc No", "Document No", "Document Number", "Number" };
    private static readonly HashSet<string> NumberHeaderKeys = NumberHeaders.Select(SheetFieldMap.Normalize).ToHashSet(StringComparer.Ordinal);
    private static readonly string[] TitleHeaders = { "Drawing Title / Document Description", "Drawing Title", "Title", "Sheet Name", "Sheet Title", "Description", "Document Description", "Document Title" };
    private static readonly string[] RevHeaders = { "Rev.", "Rev", "Revision", "Current Revision" };
    private static readonly string[] DateHeaders = { "Date", "Rev Date", "Revision Date", "Issue Date" };
    private static readonly string[] StatusHeaders = { "Status", "Dwg Status", "Drawing Status", "Sheet Status" };
    private static readonly string[] DisciplineHeaders = { "Discipline" };
    private static readonly string[] TypeHeaders = { "Type" };

    /// <summary>Stop after this many rows in a row with nothing in them.</summary>
    private const int MaxBlankRows = 30;

    /// <summary>
    /// Reads the list. <paramref name="layout"/>: the worksheet and columns chosen by the user (null: found from the
    /// headers). <paramref name="live"/>: worksheets read from Excel while it has the workbook open; they are used
    /// instead of the saved file's.
    /// </summary>
    public static DeliverablesWorkbook Read(string path, DeliverablesLayout? layout = null, IReadOnlyDictionary<string, IListGrid>? live = null)
    {
        using var wb = OpenForRead(path);
        var result = new DeliverablesWorkbook { Path = path };
        result.SheetNames.AddRange(wb.Worksheets.Select(w => w.Name));

        foreach (var ws in wb.Worksheets)
            foreach (var t in ws.Tables)
                if (string.Equals(t.Name, ModelExportTable, StringComparison.OrdinalIgnoreCase)
                    || (result.ModelExport is null && string.Equals(ws.Name, "Model Export", StringComparison.OrdinalIgnoreCase)))
                    result.ModelExport = ExcelWorkbook.TableInfoOf(ws, t);

        IListGrid GridOf(IXLWorksheet ws)
        {
            if (live is not null && live.TryGetValue(ws.Name, out var g)) { result.Live = true; return g; }
            return new SavedGrid(ws);
        }

        // The worksheet and columns the user chose.
        if (layout is { Sheet.Length: > 0 })
        {
            var ws = wb.Worksheets.FirstOrDefault(w => string.Equals(w.Name, layout.Sheet, StringComparison.OrdinalIgnoreCase));
            if (ws is not null)
            {
                var grid = GridOf(ws);
                var used = Resolve(grid, layout);
                result.ListSheet = ws.Name;
                result.Layout = used;
                if (used.Column(DeliverablesLayout.Number) == 0)
                    result.Warnings.Add($"The drawing number column chosen for '{ws.Name}' is not there any more. Choose it again in List columns….");
                else
                    ReadList(grid, used, result);
                return result;
            }
            result.Warnings.Add($"The worksheet '{layout.Sheet}' chosen in List columns… is not in this workbook; the list was looked for by its headers.");
        }

        var candidates = wb.Worksheets.OrderByDescending(ws => string.Equals(ws.Name, "Deliverables List", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(ws => ws.Name.Contains("Deliverable", StringComparison.OrdinalIgnoreCase));
        foreach (var ws in candidates)
        {
            if (result.ModelExport is { } me && me.Worksheet == ws.Name) continue;
            var grid = GridOf(ws);
            if (Detect(grid) is not { } found) { result.Live = false; continue; }
            result.ListSheet = ws.Name;
            result.Layout = found;
            ReadList(grid, found, result);
            return result;
        }
        result.Live = false;
        result.Warnings.Add("No deliverables list was found (a worksheet with a 'Dwg/Doc No.' or 'Sheet Number' header). Choose it in List columns….");
        return result;
    }

    /// <summary>The worksheets of the saved workbook as grids (for List columns…).</summary>
    public static Dictionary<string, IListGrid> SavedSheets(string path)
    {
        using var wb = OpenForRead(path);
        var sheets = new Dictionary<string, IListGrid>(StringComparer.OrdinalIgnoreCase);
        foreach (var ws in wb.Worksheets)
        {
            // Copied out (the workbook is closed after this): only what a list could use.
            var saved = new SavedGrid(ws);
            int rows = Math.Min(saved.LastRow, 5000), columns = Math.Min(saved.LastColumn, 80);
            var cells = new string[Math.Max(0, rows), Math.Max(0, columns)];
            for (int r = 1; r <= rows; r++)
                for (int c = 1; c <= columns; c++)
                    cells[r - 1, c - 1] = saved.Text(r, c);
            sheets[ws.Name] = new TextGrid(ws.Name, cells);
        }
        return sheets;
    }

    /// <summary>The non-empty header cells of <paramref name="row"/>.</summary>
    public static List<ListHeader> Headers(IListGrid grid, int row)
    {
        var list = new List<ListHeader>();
        if (row < 1) return list;
        for (int c = 1; c <= Math.Min(80, grid.LastColumn); c++)
            if (grid.Text(row, c).Trim() is { Length: > 0 } t) list.Add(new ListHeader(c, t));
        return list;
    }

    /// <summary>The layout's columns looked up again in its header row (header text first, column number second).</summary>
    public static DeliverablesLayout Resolve(IListGrid grid, DeliverablesLayout layout)
    {
        var used = layout.Clone();
        var byText = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var h in Headers(grid, layout.HeaderRow)) byText.TryAdd(SheetFieldMap.Normalize(h.Text), h.Column);
        foreach (var field in DeliverablesLayout.Fields)
        {
            int column = 0;
            if (layout.Headers.TryGetValue(field, out var text) && text.Length > 0 && byText.TryGetValue(SheetFieldMap.Normalize(text), out int c)) column = c;
            else if (layout.Columns.TryGetValue(field, out int saved) && saved > 0) column = saved;
            if (column > 0)
            {
                used.Columns[field] = column;
                used.Headers[field] = grid.Text(layout.HeaderRow, column).Trim();
            }
            else
            {
                used.Columns.Remove(field);
                used.Headers.Remove(field);
            }
        }
        return used;
    }

    /// <summary>The header row and columns of the list (first 40 rows; the first match from the left wins).</summary>
    public static DeliverablesLayout? Detect(IListGrid grid)
    {
        int lastRow = Math.Min(40, grid.LastRow);
        int lastColumn = Math.Min(60, grid.LastColumn);
        DeliverablesLayout? best = null;
        int bestScore = 0;
        for (int r = 1; r <= lastRow; r++)
        {
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int c = 1; c <= lastColumn; c++)
            {
                string text = grid.Text(r, c).Trim();
                if (text.Length > 0) names.TryAdd(SheetFieldMap.Normalize(text), c);
            }
            int Find(string[] options) => options.Select(o => names.TryGetValue(SheetFieldMap.Normalize(o), out int c) ? c : 0).FirstOrDefault(c => c > 0);
            int number = Find(NumberHeaders);
            if (number == 0) continue;
            int title = Find(TitleHeaders), rev = Find(RevHeaders);
            if (title == 0 && rev == 0) continue; // a lone "Number" is not a list
            var layout = new DeliverablesLayout { Sheet = grid.Name, HeaderRow = r };
            void Put(string field, int column)
            {
                if (column <= 0) return;
                layout.Columns[field] = column;
                layout.Headers[field] = grid.Text(r, column).Trim();
            }
            Put(DeliverablesLayout.Number, number); Put(DeliverablesLayout.Title, title); Put(DeliverablesLayout.Rev, rev);
            Put(DeliverablesLayout.Date, Find(DateHeaders)); Put(DeliverablesLayout.Status, Find(StatusHeaders));
            Put(DeliverablesLayout.Discipline, Find(DisciplineHeaders)); Put(DeliverablesLayout.Type, Find(TypeHeaders));
            // A header row with numbers under it beats one without (a title block or summary above the list).
            int score = 1 + Math.Min(1000, CountNumbered(grid, layout));
            if (score > bestScore) { best = layout; bestScore = score; }
            if (score > 1) break;
        }
        return best;
    }

    private static int CountNumbered(IListGrid grid, DeliverablesLayout layout)
    {
        var probe = new DeliverablesWorkbook();
        ReadList(grid, layout, probe);
        return probe.Items.Count;
    }

    /// <summary>The list read with <paramref name="layout"/> (for the preview in List columns…).</summary>
    public static DeliverablesWorkbook ReadWith(IListGrid grid, DeliverablesLayout layout)
    {
        var result = new DeliverablesWorkbook { ListSheet = grid.Name, Layout = layout };
        if (layout.Column(DeliverablesLayout.Number) > 0) ReadList(grid, layout, result);
        return result;
    }

    private static void ReadList(IListGrid grid, DeliverablesLayout layout, DeliverablesWorkbook result)
    {
        int last = grid.LastRow;
        int blanks = 0;
        string At(int r, string field) => layout.Column(field) is var c && c == 0 ? "" : grid.Text(r, c).Trim();
        for (int r = layout.HeaderRow + 1; r <= last; r++)
        {
            string number = At(r, DeliverablesLayout.Number), title = At(r, DeliverablesLayout.Title);
            if (number.Length == 0 && title.Length == 0)
            {
                if (++blanks >= MaxBlankRows) break;
                continue;
            }
            blanks = 0;
            // Another header row ("Dwg/Doc No." again): a second table starts, this list ends.
            if (NumberHeaderKeys.Contains(SheetFieldMap.Normalize(number))) break;
            if (number.Length == 0)
            {
                result.Unnumbered++;
                if (At(r, DeliverablesLayout.Type).Contains("Document", StringComparison.OrdinalIgnoreCase)) result.UnnumberedDocuments++;
                continue;
            }
            result.Items.Add(new Deliverable
            {
                Row = r, Number = number, Title = title, Rev = At(r, DeliverablesLayout.Rev), Date = At(r, DeliverablesLayout.Date),
                Status = At(r, DeliverablesLayout.Status), Discipline = At(r, DeliverablesLayout.Discipline), Type = At(r, DeliverablesLayout.Type),
            });
        }
    }

    /// <summary>What Excel shows: the saved result for formulas (also for cells filled by a spilled formula).</summary>
    internal static string CellText(IXLCell cell)
    {
        try
        {
            if (cell.HasFormula)
            {
                var cached = cell.CachedValue;
                if (cached.IsError) return "";
                if (cached.IsDateTime) return cached.GetDateTime().ToString("d", CultureInfo.CurrentCulture);
                if (cached.IsNumber && cell.Style.DateFormat.Format is { Length: > 0 } && LooksLikeDate(cell))
                    return DateTime.FromOADate(cached.GetNumber()).ToString("d", CultureInfo.CurrentCulture);
                return cached.ToString(CultureInfo.CurrentCulture);
            }
            var value = cell.Value;
            if (value.IsError) return "";
            return cell.GetFormattedString();
        }
        catch
        {
            return "";
        }
    }

    private static bool LooksLikeDate(IXLCell cell)
    {
        string f = cell.Style.NumberFormat.Format ?? "";
        int id = cell.Style.NumberFormat.NumberFormatId;
        return id is >= 14 and <= 22 || (f.Length > 0 && !f.Contains('@') && f.IndexOfAny(new[] { 'd', 'y' }) >= 0);
    }

    private static XLWorkbook OpenForRead(string path)
    {
        // FileShare.ReadWrite: read even while Excel has the workbook open (the last saved version).
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var memory = new MemoryStream();
        using (stream) stream.CopyTo(memory);
        memory.Position = 0;
        return new XLWorkbook(memory);
    }

    // ------------------------------------------------------------------ Model Export link

    /// <summary>
    /// The fixed link Nexus fills Model Export with: one row per sheet (Fill), Source = program, the sheet fields by
    /// header name, formula columns left to Excel. Nexus → Excel only.
    /// </summary>
    public static ExcelLink ModelExportLink(string path, ExcelTableInfo table, ResultTable model, SheetFieldMap fields)
    {
        var columns = ExcelCompare.AutoMap(table.Headers, model, fields);
        foreach (var c in columns)
        {
            c.Direction = ExcelDirection.ToExcel;
            if (table.FormulaHeaders.Contains(c.Header))
            {
                c.IsFormula = true;
                c.ColumnId = "";
            }
        }
        return new ExcelLink
        {
            WorkbookPath = path,
            Worksheet = table.Worksheet,
            Table = table.Name,
            HeaderRow = table.HeaderRow,
            Mode = ExcelLinkMode.Fill,
            KeyColumnId = SheetFieldMap.NumberColumnId,
            Columns = columns,
        };
    }
}

// ------------------------------------------------------------------ comparison

public enum DeliverableResult { Match, Differs, NotInModel, NotOnList }

/// <summary>One drawing number, as the list has it and as the model has it.</summary>
public sealed class DeliverableComparison
{
    public string Number { get; init; } = "";
    public Deliverable? List { get; init; }
    public TableRow? Model { get; init; }
    public string ModelTitle { get; init; } = "";
    public string ModelRev { get; init; } = "";
    public string ModelDate { get; init; } = "";
    public string ModelStatus { get; init; } = "";
    public string Program { get; init; } = "";
    public string File { get; init; } = "";
    public bool TitleDiffers { get; init; }
    public bool RevDiffers { get; init; }
    public bool DateDiffers { get; init; }
    public bool StatusDiffers { get; init; }
    /// <summary>The model sheet has no number: it was matched by its file name (one-sheet DWGs named after the sheet).</summary>
    public bool MatchedByFile { get; init; }
    public DeliverableResult Result { get; init; }
}

public static class DeliverablesCompare
{
    public static string TitleId => SheetFieldMap.ColumnId("Title");
    public static string RevId => SheetFieldMap.ColumnId("Revision");
    public static string DateId => SheetFieldMap.ColumnId("Revision Date");
    public static string StatusId => SheetFieldMap.ColumnId("Status");

    /// <summary>
    /// Lines the list up with the model's sheets by number. A field only differs when both sides have a value for it
    /// (a list without a Status column, or a model without dates, is not a difference).
    /// </summary>
    public static List<DeliverableComparison> Compare(IEnumerable<Deliverable> list, ResultTable model)
    {
        var byNumber = new Dictionary<string, TableRow>(StringComparer.OrdinalIgnoreCase);
        var unnumbered = new List<TableRow>();
        foreach (var row in model.Rows)
            if (row.Values.TryGetValue(SheetFieldMap.NumberColumnId, out var n) && !string.IsNullOrWhiteSpace(n.Value))
                byNumber.TryAdd(ExcelCompare.NormalizeKey(n.Value), row);
            else
                unnumbered.Add(row);
        // Sheets without a number (a DWG whose title block has no number attribute) are matched by file name when the
        // file holds that one sheet: "C-101.dwg", "C-101 - SITE PLAN.dwg".
        var singleSheetFiles = unnumbered.GroupBy(r => r.Document, StringComparer.OrdinalIgnoreCase)
            .Where(g => model.Rows.Count(r => string.Equals(r.Document, g.Key, StringComparison.OrdinalIgnoreCase)) == 1)
            .Select(g => g.First()).ToList();
        var byFile = new Dictionary<string, TableRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in list.OrderByDescending(i => i.Number.Length)) // longest numbers first: C-101A before C-101
        {
            string key = ExcelCompare.NormalizeKey(item.Number);
            if (key.Length == 0 || byNumber.ContainsKey(key) || byFile.ContainsKey(key)) continue;
            var found = singleSheetFiles.Where(r => !byFile.ContainsValue(r) && FileNameHas(r.Document, key)).ToList();
            if (found.Count == 1) byFile[key] = found[0];
        }

        string Value(TableRow? row, string id) => row is not null && row.Values.TryGetValue(id, out var v) ? v.Value ?? "" : "";
        bool Differs(string listValue, string modelValue, bool modelHasField) =>
            modelHasField && listValue.Trim().Length + modelValue.Trim().Length > 0 && !ExcelCompare.SameValue(modelValue, listValue);

        var result = new List<DeliverableComparison>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in list)
        {
            string key = ExcelCompare.NormalizeKey(item.Number);
            if (!seen.Add(key)) continue;
            bool byName = false;
            if (!byNumber.TryGetValue(key, out var row) && byFile.TryGetValue(key, out row)) byName = true;
            if (row is null)
            {
                result.Add(new DeliverableComparison { Number = item.Number, List = item, Result = DeliverableResult.NotInModel });
                continue;
            }
            bool Has(string id) => row.Values.ContainsKey(id);
            var c = new DeliverableComparison
            {
                Number = item.Number, List = item, Model = row,
                ModelTitle = Value(row, TitleId), ModelRev = Value(row, RevId), ModelDate = Value(row, DateId), ModelStatus = Value(row, StatusId),
                Program = ExcelSources.ProgramOf(row), File = row.Document,
                TitleDiffers = Differs(item.Title, Value(row, TitleId), Has(TitleId)),
                RevDiffers = Differs(item.Rev, Value(row, RevId), Has(RevId)),
                DateDiffers = item.Date.Length > 0 && Differs(item.Date, Value(row, DateId), Has(DateId)),
                StatusDiffers = item.Status.Length > 0 && Differs(item.Status, Value(row, StatusId), Has(StatusId)),
                MatchedByFile = byName,
            };
            result.Add(Copy(c, c.TitleDiffers || c.RevDiffers || c.DateDiffers || c.StatusDiffers ? DeliverableResult.Differs : DeliverableResult.Match));
        }
        foreach (var (key, row) in byNumber)
        {
            if (seen.Contains(key)) continue;
            result.Add(new DeliverableComparison
            {
                Number = row.Values[SheetFieldMap.NumberColumnId].Value ?? key, Model = row,
                ModelTitle = Value(row, TitleId), ModelRev = Value(row, RevId), ModelDate = Value(row, DateId), ModelStatus = Value(row, StatusId),
                Program = ExcelSources.ProgramOf(row), File = row.Document, Result = DeliverableResult.NotOnList,
            });
        }
        // Sheets without a number that no list drawing matched: shown, so they are not silently left out.
        foreach (var row in unnumbered)
        {
            if (byFile.ContainsValue(row)) continue;
            result.Add(new DeliverableComparison
            {
                Number = $"({Path.GetFileNameWithoutExtension(row.Document)})", Model = row,
                ModelTitle = Value(row, TitleId), ModelRev = Value(row, RevId), ModelDate = Value(row, DateId), ModelStatus = Value(row, StatusId),
                Program = ExcelSources.ProgramOf(row), File = row.Document, Result = DeliverableResult.NotOnList,
            });
        }
        return result;
    }

    /// <summary>The file name holds the drawing number as a whole token ("C-101 - Site.dwg" has C-101, not C-10).</summary>
    public static bool FileNameHas(string document, string number)
    {
        string name = Path.GetFileNameWithoutExtension(document);
        for (int i = name.IndexOf(number, StringComparison.OrdinalIgnoreCase); i >= 0;
             i = name.IndexOf(number, i + 1, StringComparison.OrdinalIgnoreCase))
        {
            bool startOk = i == 0 || !char.IsLetterOrDigit(name[i - 1]);
            int end = i + number.Length;
            bool endOk = end == name.Length || !char.IsLetterOrDigit(name[end]);
            if (startOk && endOk) return true;
        }
        return false;
    }

    private static DeliverableComparison Copy(DeliverableComparison c, DeliverableResult r) => new()
    {
        Number = c.Number, List = c.List, Model = c.Model, ModelTitle = c.ModelTitle, ModelRev = c.ModelRev, ModelDate = c.ModelDate,
        ModelStatus = c.ModelStatus, Program = c.Program, File = c.File, TitleDiffers = c.TitleDiffers, RevDiffers = c.RevDiffers,
        DateDiffers = c.DateDiffers, StatusDiffers = c.StatusDiffers, MatchedByFile = c.MatchedByFile, Result = r,
    };
}

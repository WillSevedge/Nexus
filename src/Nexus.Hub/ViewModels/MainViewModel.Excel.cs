using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;
using Nexus.Contracts;
using Nexus.Hub.Core;
using Nexus.Hub.Core.Excel;
using Nexus.Hub.Core.History;
using Nexus.Hub.Excel;

namespace Nexus.Hub.ViewModels;

/// <summary>
/// The linked workbook (e.g. the Budget Tool) is the source of truth: Nexus compares its deliverables list with the
/// model (differences are fixed in the model), and the only thing it writes is the Model Export table.
/// </summary>
public sealed partial class MainViewModel
{
    private readonly SemaphoreSlim _excelGate = new(1, 1);
    private FileSystemWatcher? _excelWatcher;
    private CancellationTokenSource? _excelSaveDelay;
    /// <summary>Saves Nexus makes itself are not reported as changes (UTC ticks).</summary>
    private long _ignoreExcelSavesUntil;
    private string _excelState = "";
    private DeliverablesViewModel? _deliverables;

    /// <summary>The Deliverables page.</summary>
    public DeliverablesViewModel DeliverablesList => _deliverables ??= new DeliverablesViewModel(this);

    internal bool DeliverablesPlaceholders
    {
        get => _settings.DeliverablesPlaceholders;
        set { _settings.DeliverablesPlaceholders = value; _settings.Save(); }
    }

    /// <summary>The open file a table row was read from.</summary>
    internal DocumentNode? DocumentOf(TableRow row) =>
        (row.Source.Tag as ResultRun)?.Agent?.Documents.FirstOrDefault(d => d.Info.Id == row.Source.Result.DocumentId);

    /// <summary>Shows the Sheets view (the list is compared with it) and waits for it to load.</summary>
    internal async Task EnsureSheetsViewAsync()
    {
        if (!IsSheetsView && Datasets.FirstOrDefault(d => d.Id == SheetsDatasetId) is { } sheets) SelectedDataset = sheets;
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (_busy && waited.Elapsed < TimeSpan.FromSeconds(90)) await Task.Delay(200);
    }

    /// <summary>The worksheet and columns chosen for this workbook's deliverables list; null: found from the headers.</summary>
    public DeliverablesLayout? DeliverablesLayoutFor(string path) =>
        _settings.DeliverablesLayouts.TryGetValue(Path.GetFileName(path), out var layout) ? layout : null;

    public void SaveDeliverablesLayout(string path, DeliverablesLayout? layout)
    {
        if (layout is null) _settings.DeliverablesLayouts.Remove(Path.GetFileName(path));
        else _settings.DeliverablesLayouts[Path.GetFileName(path)] = layout;
        _settings.Save();
    }

    /// <summary>
    /// The deliverables list as Excel shows it now: read from Excel itself when it has the workbook open (unsaved
    /// changes included), otherwise from the saved file.
    /// </summary>
    public async Task<DeliverablesWorkbook> ReadDeliverablesAsync(string path)
    {
        var layout = DeliverablesLayoutFor(path);
        IReadOnlyDictionary<string, IListGrid>? live = null;
        try
        {
            var reading = ExcelLive.RunSta(() =>
            {
                object? wb = ExcelLive.FindOpenWorkbook(path);
                if (wb is null) return null;
                try
                {
                    // Only the worksheet the list is on (or could be on): not the whole workbook.
                    dynamic book = wb;
                    var names = new List<string>();
                    foreach (dynamic ws in book.Worksheets) names.Add((string)ws.Name);
                    var wanted = layout is { Sheet.Length: > 0 } && names.Contains(layout.Sheet, StringComparer.OrdinalIgnoreCase)
                        ? new List<string> { layout.Sheet }
                        : names.Where(n => n.Contains("Deliverable", StringComparison.OrdinalIgnoreCase)).ToList();
                    return wanted.Count == 0 ? null : (IReadOnlyDictionary<string, IListGrid>)ExcelLive.ReadSheets(wb, wanted);
                }
                finally { Marshal.ReleaseComObject(wb); }
            });
            // Excel busy (a cell being edited, a dialog open) must not hold up the list: the saved file is read instead.
            if (await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(8))) == reading) live = await reading;
            else
            {
                HubLog.Info("Excel did not answer within 8 seconds; the deliverables list is read from the saved file.");
                _ = reading.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            HubLog.Info("Reading the deliverables list from Excel failed; the saved file is read instead: " + ex.Message);
        }
        HubLog.Info($"Deliverables: reading {Path.GetFileName(path)} ({(live is null ? "saved file" : "live from Excel")}).");
        return await Task.Run(() => Deliverables.Read(path, layout, live));
    }

    public string? WorkbookPath => _settings.ExcelWorkbook is { Length: > 0 } p ? p : null;
    public bool HasExcelLink => WorkbookPath is not null;
    public string ExcelLinkTitle => WorkbookPath is { } p ? Path.GetFileName(p) : "No workbook chosen";

    /// <summary>The loaded table, for the deliverables comparison.</summary>
    internal ResultTable? Table => _table;

    public RelayCommand UpdateExcelCommand => _updateExcel ??= new RelayCommand(() => ExportModelAsync(), () => _table is not null && HasExcelLink);
    private RelayCommand? _updateExcel;

    /// <summary>"Exported 10:42 · watching for saves" for the Excel card.</summary>
    public string ExcelState
    {
        get => _excelState;
        private set => Set(ref _excelState, value);
    }

    // ------------------------------------------------------------------ workbook

    /// <summary>Choose (or change) the workbook. Returns false when cancelled.</summary>
    internal bool ChooseWorkbook()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose the workbook with the deliverables list",
            Filter = "Excel workbooks (*.xlsx;*.xlsm)|*.xlsx;*.xlsm|All files (*.*)|*.*",
            FileName = WorkbookPath ?? "",
        };
        if (dialog.ShowDialog() != true) return false;
        SetWorkbook(dialog.FileName);
        return true;
    }

    private void SetWorkbook(string? path)
    {
        _settings.ExcelWorkbook = path;
        _settings.Save();
        ExcelState = "";
        Raise(nameof(WorkbookPath));
        Raise(nameof(HasExcelLink));
        Raise(nameof(ExcelLinkTitle));
        WatchExcel();
    }

    /// <summary>Forgets the workbook (the file itself is not touched): no comparison, no export, no watching.</summary>
    public RelayCommand ClearWorkbookCommand => _clearWorkbook ??= new RelayCommand(() =>
    {
        string name = ExcelLinkTitle;
        SetWorkbook(null);
        _ = DeliverablesList.RefreshAsync();
        Status = $"{name} is no longer used. Choose… picks a workbook again.";
        return Task.CompletedTask;
    }, () => HasExcelLink);
    private RelayCommand? _clearWorkbook;

    private Task LinkExcelAsync()
    {
        if (ChooseWorkbook()) Status = $"Using {ExcelLinkTitle}. Compare shows it next to the model.";
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ compare

    /// <summary>Opens the Deliverables page (choosing the workbook first when there is none).</summary>
    private async Task CompareExcelAsync()
    {
        if (WorkbookPath is null && !ChooseWorkbook()) return;
        if (IsDeliverables) await DeliverablesList.RefreshAsync();
        else Workspace = Workspaces.Deliverables; // reads the list when shown
    }

    // ------------------------------------------------------------------ match the model to the list

    /// <summary>Open files new sheets can go in (programs that can create sheets: Revit).</summary>
    internal List<DocumentNode> SheetTargets() =>
        Agents.SelectMany(a => a.Documents).Where(d => d.Agent.Connection.CanCreateSheets).ToList();

    /// <summary>
    /// Writes the deliverables list into Revit (the workbook is never written): ticked sheets that differ get the
    /// list's name, status and revision, and ticked missing drawings are created in <paramref name="target"/>
    /// (placeholder sheets unless <paramref name="placeholders"/> is false). One request, so one transaction and one
    /// Undo, per model. Returns what happened.
    /// </summary>
    internal async Task<string> SyncFromListAsync(IReadOnlyList<DeliverableItem> items, DocumentNode? target, bool placeholders)
    {
        if (_table is null || !IsSheetsView) return "The sheets are not loaded.";
        // The sheets are read again afterwards, which drops edits typed in the table.
        if (PendingEdits > 0 && !ConfirmDiscardEdits()) return "Nothing changed.";
        var statusNames = string.Join("|", _sheetFields.Fields.FirstOrDefault(f => f.Name == "Status")?.Rules
            .Where(r => r.Host == HostKinds.Revit).SelectMany(r => r.Names) ?? new[] { "Sheet Status" });
        Dictionary<string, string> StatusValue(string status) =>
            status.Trim().Length > 0 ? new Dictionary<string, string> { [statusNames] = status.Trim() } : new();

        var requests = new Dictionary<DocumentNode, CreateSheetsRequest>();
        CreateSheetsRequest For(DocumentNode doc) =>
            requests.TryGetValue(doc, out var r) ? r : requests[doc] = new CreateSheetsRequest { DocumentId = doc.Info.Id };
        var problems = new List<string>();
        int updates = 0, creates = 0;

        foreach (var item in items.Where(i => !i.IsMissing && i.HasUpdate && i.C.Model is not null && i.C.List is not null))
        {
            var doc = DocumentOf(item.C.Model!);
            if (doc is null || !doc.Agent.Connection.CanCreateSheets)
            {
                problems.Add($"{item.Number}: its model is no longer open in Revit");
                continue;
            }
            var list = item.C.List!;
            string number = item.C.Model!.Values.TryGetValue(SheetFieldMap.NumberColumnId, out var n) && n.Value is { Length: > 0 } v ? v : item.Number;
            For(doc).Sheets.Add(new NewSheet
            {
                Number = number,
                Update = true,
                Name = item.TitleDiffers ? list.Title : "",
                Values = item.StatusDiffers ? StatusValue(list.Status) : new(),
                Revision = item.RevDiffers ? list.Rev.Trim() : null,
            });
            updates++;
        }

        var missing = items.Where(i => i.IsMissing && i.C.List is not null).ToList();
        if (missing.Count > 0)
        {
            if (target is null) problems.Add($"{missing.Count} sheet(s) not created: no Revit model is open with Nexus");
            else
            {
                var request = For(target);
                request.Placeholder = placeholders;
                foreach (var item in missing)
                {
                    var list = item.C.List!;
                    request.Sheets.Add(new NewSheet
                    {
                        Number = list.Number, Name = list.Title, Values = StatusValue(list.Status),
                        Revision = placeholders || list.Rev.Trim().Length == 0 ? null : list.Rev.Trim(),
                    });
                    creates++;
                }
            }
        }
        if (requests.Count == 0) return problems.Count > 0 ? string.Join("; ", problems) + "." : "Nothing to do.";

        var what = new List<string>();
        if (updates > 0) what.Add($"update {updates} sheet(s) with the list's values");
        if (creates > 0) what.Add($"create {creates} {(placeholders ? "placeholder sheet(s)" : "sheet(s)")} in {target!.Title}");
        string listed = string.Join(", ", items.Take(12).Select(i => i.Number)) + (items.Count > 12 ? $" and {items.Count - 12} more" : "");
        if (!Dialogs.Confirm($"{char.ToUpperInvariant(what[0][0])}{what[0][1..]}{(what.Count > 1 ? " and " + what[1] : "")}?",
                listed + ".\n\nEach model changes in one step: one Undo in Revit reverses it.", "Apply", kind: NoticeKind.Info,
                owner: Application.Current.MainWindow))
            return "Nothing changed.";

        int created = 0, updated = 0;
        var undo = new List<string>();
        var log = new List<ChangeLogEntry>();
        foreach (var (doc, request) in requests)
        {
            try
            {
                Status = $"Writing {request.Sheets.Count} sheet(s) to {doc.Title}…";
                var result = await doc.Agent.Connection.CreateSheetsAsync(request);
                created += result.Sheets.Count(x => x.Created);
                updated += result.Sheets.Count(x => x.Updated);
                if (result.UndoName is { } u && (result.Sheets.Any(x => x.Created || x.Updated))) undo.Add($"{result.DocumentTitle}: \"{u}\"");
                problems.AddRange(result.Sheets.Where(x => x.Message is not null).Select(x => $"{x.Number}: {x.Message}"));
                log.AddRange(result.Sheets.Where(x => x.Created || x.Updated).Select(x => new ChangeLogEntry
                {
                    TimeUtc = DateTime.UtcNow, User = Environment.UserName, Program = doc.Agent.Connection.Host.Name, File = result.DocumentTitle,
                    Item = x.Number, Property = "Sheet (from the deliverables list)",
                    Before = "", After = x.Created ? (request.Placeholder ? "created (placeholder)" : "created") : string.Join(", ", x.Changes),
                    Status = "Applied",
                }));
                HubLog.Info($"{result.DocumentTitle}: deliverables list wrote {result.Sheets.Count(x => x.Created)} new, {result.Sheets.Count(x => x.Updated)} updated sheet(s)");
            }
            catch (AgentRequestException ex)
            {
                HubLog.Warn($"Writing the deliverables list to {doc.Title} failed: {ex.Error}");
                problems.Add($"{doc.Title}: nothing written ({ex.Error.Message})");
            }
        }
        if (log.Count > 0) ChangeLog.Append(log);
        if (created + updated > 0)
        {
            if (target is not null && !target.IsChecked && created > 0) target.Restore(true);
            await LoadAsync(confirm: false);
        }
        var parts = new List<string>();
        if (updated > 0) parts.Add($"{updated} sheet(s) updated");
        if (created > 0) parts.Add($"{created} {(placeholders ? "placeholder sheet(s)" : "sheet(s)")} created");
        if (parts.Count == 0) parts.Add("Nothing was changed");
        string message = string.Join(", ", parts) + (undo.Count > 0 ? $" (Undo in Revit: {string.Join("; ", undo)})" : "") + ".";
        if (problems.Count > 0) message += " " + string.Join("; ", problems.Take(5)) + (problems.Count > 5 ? "…" : "") + ".";
        Status = message;
        return message;
    }

    // ------------------------------------------------------------------ export to Model Export

    private sealed record ExcelPush(ExcelFillPlan Plan, bool Live, bool Written, string Backup);

    /// <summary>
    /// Fills the workbook's Model Export table with the loaded sheets: one row per sheet, sorted by program then
    /// number. Nothing else in the workbook is written. Rows of files that are not open now are kept.
    /// </summary>
    public async Task<bool> ExportModelAsync()
    {
        if (WorkbookPath is null && !ChooseWorkbook()) return false;
        string path = WorkbookPath!;
        string file = Path.GetFileName(path);
        var table = _table;
        if (table is null || !IsSheetsView || !table.ColumnsById.ContainsKey(SheetFieldMap.NumberColumnId))
        {
            Notify(NoticeKind.Info, "Open the Sheets view to export", $"Model Export in {file} is filled from the sheets of the ticked files.");
            return false;
        }
        if (!File.Exists(path))
        {
            Notify(NoticeKind.Warning, $"{file} was not found", path, "Choose workbook…", LinkExcelAsync);
            return false;
        }

        await _excelGate.WaitAsync();
        try
        {
            ExcelState = $"Exporting to {file}…";
            var info = await Task.Run(() => Deliverables.Read(path, DeliverablesLayoutFor(path)));
            if (info.ModelExport is not { } me)
            {
                ExcelState = "";
                Notify(NoticeKind.Warning, $"{file} has no Model Export table",
                    "Nexus fills an Excel table named ModelExport (or the table on a 'Model Export' tab). Nothing was written.");
                return false;
            }
            var link = Deliverables.ModelExportLink(path, me, table, _sheetFields);
            var writable = link.Columns.Where(c => ExcelSources.WritesExcel(c)).Select(c => c.Header).ToList();
            HubLog.Info($"Export to {file} › {me.Worksheet}: columns written: {(writable.Count == 0 ? "none" : string.Join(", ", writable))}; " +
                        $"not matched: {string.Join(", ", link.Columns.Where(c => c.ColumnId.Length == 0 && !c.IsFormula).Select(c => c.Header))}");
            if (writable.Count == 0)
            {
                ExcelState = "";
                Notify(NoticeKind.Warning, $"No Model Export column matches the sheet data",
                    $"The headers on '{me.Worksheet}' are: {string.Join(", ", me.Headers.Where(h => h.Length > 0))}. Nexus fills columns named like " +
                    "Sheet Number, Sheet Name, Rev, Rev Date, Status, Source or File. Nothing was written.");
                return false;
            }
            var memory = ExcelFillMemory.Load(path);
            bool firstTime = memory.Files.Count == 0;
            var open = Runs.Where(r => !r.Failed).Select(r => r.DocumentTitle).ToList();
            var rows = ExcelFill.Ordered(memory.Merge(ExcelFill.Rows(table, link), open), link);

            var push = await PushAsync(link, rows, allowClear: !firstTime);
            if (!push.Written && !push.Plan.IsEmpty)
            {
                // First export: rows already in Model Export that Nexus did not put there.
                if (!Dialogs.Confirm($"Replace the rows in Model Export?",
                        $"Model Export has {push.Plan.ClearedRows} row(s) that do not come from the files open now. They are replaced by the " +
                        $"{push.Plan.Rows} sheet(s) from Nexus. Formula columns are not touched.", "Replace", kind: NoticeKind.Info))
                {
                    ExcelState = "";
                    return false;
                }
                push = await PushAsync(link, rows, allowClear: true);
            }

            memory.Save(path);
            var plan = push.Plan;
            HubLog.Info($"Export to {file}: {rows.Count} sheet(s), {(push.Live ? "into the open workbook in Excel" : "into the file")}: {plan.Summary}");
            if (!push.Live && push.Written && await Task.Run(() => MissingAfterWrite(link, rows)) is { } missing)
            {
                ExcelState = "Last export did not stick";
                Notify(NoticeKind.Warning, $"Model Export in {file} does not show the sheets after writing", missing,
                    "Try again", () => ExportModelAsync());
                return false;
            }
            string time = DateTime.Now.ToString("t");
            ExcelState = plan.IsEmpty ? $"Model Export up to date · {time}" : $"Exported {time}{(push.Live ? " (in Excel: save it there)" : "")}";
            Status = plan.IsEmpty
                ? "Model Export already matches the model."
                : push.Live
                    ? $"Model Export: {plan.Summary}. The values are in Excel now; save the workbook there to keep them."
                    : $"Model Export: {plan.Summary}.";
            if (!plan.IsEmpty)
                HubLog.Info($"Exported to {file} › Model Export: {plan.Summary}{(push.Live ? " (in Excel)" : $". Backup: {push.Backup}")}");
            return true;
        }
        catch (Exception ex)
        {
            HubLog.Warn($"Exporting to {file} failed.", ex);
            ExcelState = "Last export failed";
            Notify(NoticeKind.Warning, $"Model Export in {file} was not updated", ex.Message, "Try again", () => ExportModelAsync());
            return false;
        }
        finally
        {
            _excelGate.Release();
        }
    }

    /// <summary>Reads the file back: null when every exported sheet number is in Model Export, else what is missing.</summary>
    private static string? MissingAfterWrite(ExcelLink link, List<IReadOnlyDictionary<string, string>> rows)
    {
        if (link.KeyHeader is not { } keyHeader) return null;
        var expected = rows.Select(r => r.TryGetValue(keyHeader, out var k) ? ExcelCompare.NormalizeKey(k) : "").Where(k => k.Length > 0).ToList();
        if (expected.Count == 0) return null;
        var found = ExcelWorkbook.Read(link).Rows.Select(r => ExcelCompare.NormalizeKey(r.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lost = expected.Where(k => !found.Contains(k)).ToList();
        return lost.Count == 0 ? null
            : $"{lost.Count} of {expected.Count} sheet number(s) are not in the file after writing (e.g. {string.Join(", ", lost.Take(5))}). " +
              "If the workbook is open in Excel or syncing (OneDrive/SharePoint), close it there and export again.";
    }

    /// <summary>
    /// On an Excel thread: reads Model Export (as Excel shows it now when the workbook is open), plans the fill and
    /// writes it into Excel or the file, unless rows would be cleared without leave.
    /// </summary>
    private Task<ExcelPush> PushAsync(ExcelLink link, List<IReadOnlyDictionary<string, string>> rows, bool allowClear) =>
        ExcelLive.RunSta(() =>
        {
            var data = ExcelWorkbook.Read(link);
            object? workbook = ExcelLive.FindOpenWorkbook(link.WorkbookPath);
            // Open in Excel but out of reach: writing the file would be undone by Excel's copy (AutoSave or its next save).
            if (workbook is null && ExcelLive.OpenElsewhereReason(link.WorkbookPath) is { } reason)
            {
                string name = Path.GetFileName(link.WorkbookPath);
                throw new InvalidOperationException(
                    $"{name} looks open in Excel ({reason}), but Nexus cannot reach that Excel window, so nothing was written " +
                    "(Excel would put its own copy back). Open the workbook from its synced folder in File Explorer (not from Teams, " +
                    "SharePoint or a browser) and export again, or close it in Excel and export again. If Excel is closed, delete the " +
                    $"'~${name}' file next to it.");
            }
            try
            {
                if (workbook is not null) ExcelLive.Refresh(workbook, link, data);
                var plan = ExcelWorkbook.PlanFill(link, data, rows);
                if (plan.IsEmpty || (plan.ClearedRows > 0 && !allowClear))
                    return new ExcelPush(plan, workbook is not null, false, "");
                if (workbook is not null)
                {
                    ExcelLive.Apply(workbook, plan);
                    return new ExcelPush(plan, true, true, "");
                }
                IgnoreExcelSaves(TimeSpan.FromMinutes(2));
                try
                {
                    return new ExcelPush(plan, false, true, ExcelWorkbook.WriteFill(link, plan));
                }
                finally
                {
                    IgnoreExcelSaves(TimeSpan.FromSeconds(4));
                }
            }
            finally
            {
                if (workbook is not null) Marshal.ReleaseComObject(workbook);
            }
        });

    // ------------------------------------------------------------------ watching the workbook

    private void IgnoreExcelSaves(TimeSpan span) =>
        Interlocked.Exchange(ref _ignoreExcelSavesUntil, DateTime.UtcNow.Add(span).Ticks);

    /// <summary>Watches the workbook's folder for saves (Excel saves to a temporary file and renames it).</summary>
    private void WatchExcel()
    {
        _excelWatcher?.Dispose();
        _excelWatcher = null;
        if (WorkbookPath is not { } workbook) return;
        try
        {
            string path = Path.GetFullPath(workbook);
            string? folder = Path.GetDirectoryName(path);
            if (folder is null || !Directory.Exists(folder)) return;
            var watcher = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            void OnEvent(string changed)
            {
                if (string.Equals(changed, path, StringComparison.OrdinalIgnoreCase))
                    Application.Current?.Dispatcher.BeginInvoke(() => OnExcelSaved(workbook));
            }
            watcher.Changed += (_, e) => OnEvent(e.FullPath);
            watcher.Created += (_, e) => OnEvent(e.FullPath);
            watcher.Renamed += (_, e) => OnEvent(e.FullPath);
            watcher.Error += (_, e) => HubLog.Warn("Watching the workbook stopped.", e.GetException());
            watcher.EnableRaisingEvents = true;
            _excelWatcher = watcher;
        }
        catch (Exception ex)
        {
            HubLog.Warn("Could not watch the workbook.", ex);
        }
    }

    /// <summary>A save: wait until Excel has finished writing, then refresh the comparison or say what differs.</summary>
    private async void OnExcelSaved(string workbook)
    {
        _excelSaveDelay?.Cancel();
        var delay = _excelSaveDelay = new CancellationTokenSource();
        try { await Task.Delay(1500, delay.Token); }
        catch (OperationCanceledException) { return; }
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _ignoreExcelSavesUntil) || workbook != WorkbookPath) return;

        if (IsDeliverables)
        {
            await DeliverablesList.RefreshAsync();
            return;
        }
        var table = _table;
        if (table is null || !IsSheetsView) return;
        string file = Path.GetFileName(workbook);
        try
        {
            var differences = await Task.Run(() =>
                DeliverablesCompare.Compare(Deliverables.Read(workbook, DeliverablesLayoutFor(workbook)).Items, table).Count(c => c.Result != DeliverableResult.Match));
            if (differences > 0)
                Notify(NoticeKind.Info, $"{file} was saved: {differences} drawing(s) differ from the model",
                    "Compare shows the deliverables list next to the model.", "Compare…", CompareExcelAsync);
            else
                Status = $"{file} was saved; the deliverables list matches the model.";
        }
        catch (Exception ex)
        {
            HubLog.Warn($"Reading {file} after a save failed.", ex);
        }
    }
}

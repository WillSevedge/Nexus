using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Data;
using Nexus.Contracts;
using Nexus.Hub.Core;
using Nexus.Hub.Core.Excel;
using Nexus.Hub.Excel;

namespace Nexus.Hub.ViewModels;

/// <summary>
/// One drawing on the deliverables list next to the model's sheet with that number: what differs, and what the
/// one action does (Update the Revit sheet, Create it, or nothing). DWGs are compared, never written.
/// </summary>
public sealed class DeliverableItem : Observable
{
    private bool _tick;

    public DeliverableItem(DeliverableComparison c)
    {
        C = c;
        var row = c.Model;
        IsRevit = row?.Source.Host.HostKind == HostKinds.Revit;
        IsPlaceholder = row is not null && SheetIndexSync.IsPlaceholderSheet(row);
        var list = c.List;
        // Placeholder sheets cannot carry revisions in Revit: their Rev and Date are not compared.
        TitleDiffers = c.TitleDiffers && (list?.Title.Trim().Length ?? 0) > 0;
        StatusDiffers = c.StatusDiffers && (list?.Status.Trim().Length ?? 0) > 0;
        RevDiffers = c.RevDiffers && !IsPlaceholder && (list?.Rev.Trim().Length ?? 0) > 0;
        DateDiffers = c.DateDiffers && !IsPlaceholder;
        _tick = CanTick;
    }

    public DeliverableComparison C { get; }
    public bool IsRevit { get; }
    public bool IsPlaceholder { get; }

    public string Number => C.Number;
    public string Title => C.List?.Title ?? C.ModelTitle;
    public string Rev => C.List?.Rev ?? C.ModelRev;
    public string Date => C.List?.Date ?? C.ModelDate;
    public string Status => C.List?.Status ?? C.ModelStatus;
    public string Discipline => C.List?.Discipline ?? "";

    public bool TitleDiffers { get; }
    public bool RevDiffers { get; }
    public bool DateDiffers { get; }
    public bool StatusDiffers { get; }
    public string TitleTip => Tip(C.ModelTitle, TitleDiffers);
    public string RevTip => IsPlaceholder ? "Placeholder sheet: Revit keeps no revisions on it, so Rev is not compared." : Tip(C.ModelRev, RevDiffers);
    public string DateTip => IsPlaceholder ? "Placeholder sheet: Revit keeps no revisions on it, so Date is not compared."
        : DateDiffers ? $"Model: {Empty(C.ModelDate)}\nThe date comes from the sheet's revision in Revit (Sheet Issues/Revisions)." : "";
    public string StatusTip => Tip(C.ModelStatus, StatusDiffers);

    private static string Empty(string s) => s.Trim().Length == 0 ? "(empty)" : s;
    private static string Tip(string model, bool differs) => differs ? "Model: " + Empty(model) : "";

    public bool IsOnList => C.List is not null;
    public bool IsMissing => C.Result == DeliverableResult.NotInModel;
    /// <summary>Differences Update can write (Rev date is set by the revision, not written on its own).</summary>
    public bool HasUpdate => IsRevit && (TitleDiffers || StatusDiffers || RevDiffers);
    public bool Differs => TitleDiffers || StatusDiffers || RevDiffers || DateDiffers;

    public string State => !IsOnList ? "Not on list"
        : IsMissing ? "Missing"
        : Differs ? (IsRevit ? "Differs" : "Differs (DWG)")
        : "Match";

    public string StateTip => State switch
    {
        "Missing" => "On the list, not in any open model. Create makes it in Revit.",
        "Differs" => "The Revit sheet has other values than the list. Update writes the list's values (bold) onto it.",
        "Differs (DWG)" => "The DWG's title block has other values than the list. DWGs are compared, not written: change them in AutoCAD.",
        "Not on list" => "In the models, not on the list. Add it to the list in Excel if it belongs there.",
        _ => "The model matches the list.",
    };

    public string Action => IsMissing ? "Create" : HasUpdate ? "Update" : "";
    public bool CanTick => IsOnList && (IsMissing || HasUpdate);

    public string InModel => C.Model is null ? "" : $"{C.Program} · {C.File}" + (IsPlaceholder ? " · placeholder" : "") + (C.MatchedByFile ? " (matched by file name)" : "");

    public bool Tick
    {
        get => _tick;
        set
        {
            if (!CanTick) value = false;
            if (Set(ref _tick, value)) Changed?.Invoke();
        }
    }

    public event Action? Changed;
}

/// <summary>
/// The Deliverables page: the Excel deliverables list (the source of truth, read from row 9 down on the Deliverables
/// List tab, live while Excel has it open) next to the open models. Drawings the models lack can be created in Revit
/// (as placeholder sheets by default); Revit sheets that differ can be updated with the list's values. Each model
/// changes in one transaction (one Undo). DWGs are compared only. Nexus writes the workbook's Model Export tab only.
/// </summary>
public sealed class DeliverablesViewModel : Observable
{
    private readonly MainViewModel _main;
    private DeliverablesWorkbook? _workbook;
    private bool _busy, _showNotOnList, _placeholders = true, _silent;
    private int _version;
    private string _message = "", _source = "", _emptyTitle = "", _emptyText = "";
    private DocumentNode? _target;
    private List<DocumentNode> _targets = new();
    private DateTime _lastRead = DateTime.MinValue;

    public DeliverablesViewModel(MainViewModel main)
    {
        _main = main;
        _placeholders = main.DeliverablesPlaceholders;
        View = CollectionViewSource.GetDefaultView(Items);
        View.Filter = o => o is DeliverableItem i && (i.IsOnList || _showNotOnList);
        RefreshCommand = new RelayCommand(RefreshAsync, () => !_busy);
        ApplyCommand = new RelayCommand(ApplyAsync, () => !_busy && TickedCount > 0);
        ColumnsCommand = new RelayCommand(ChooseColumnsAsync, () => !_busy && _main.WorkbookPath is not null);
        ChangeWorkbookCommand = new RelayCommand(async () => { if (_main.ChooseWorkbook()) await RefreshAsync(); }, () => !_busy);
        ExportCommand = new RelayCommand(async () => { if (await _main.ExportModelAsync()) Message = _main.Status; }, () => !_busy);
        ToggleNotOnListCommand = new RelayCommand(() => { ShowNotOnList = !ShowNotOnList; return Task.CompletedTask; });
    }

    public ObservableCollection<DeliverableItem> Items { get; } = new();
    public ICollectionView View { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand ApplyCommand { get; }
    public RelayCommand ColumnsCommand { get; }
    public RelayCommand ChangeWorkbookCommand { get; }
    public RelayCommand ExportCommand { get; }
    public RelayCommand ToggleNotOnListCommand { get; }

    public string WorkbookName => _main.ExcelLinkTitle;
    public bool HasWorkbook => _main.WorkbookPath is not null;

    /// <summary>"Deliverables List · header row 9 · numbers in C · live from Excel · 11:42".</summary>
    public string Source { get => _source; private set => Set(ref _source, value); }
    public string Message { get => _message; set => Set(ref _message, value); }

    public bool IsBusy
    {
        get => _busy;
        private set { if (Set(ref _busy, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); }
    }

    public int DrawingCount => Items.Count(i => i.IsOnList);
    public int MatchCount => Items.Count(i => i.State == "Match");
    public int DiffersCount => Items.Count(i => i.IsOnList && i.Differs && !i.IsMissing);
    public int MissingCount => Items.Count(i => i.IsMissing);
    public int NotOnListCount => Items.Count(i => !i.IsOnList);
    public bool HasNotOnList => NotOnListCount > 0;
    public int DocumentCount { get; private set; }
    public int UnnumberedCount { get; private set; }

    /// <summary>"31 drawings · 3 differ · 2 missing · 26 match".</summary>
    public string Summary => DrawingCount == 0 ? "" :
        $"{DrawingCount} drawing{S(DrawingCount)} · {DiffersCount} differ · {MissingCount} missing · {MatchCount} match";

    /// <summary>"24 documents skipped · 147 sheets in the models are not on the list".</summary>
    public string Footnote
    {
        get
        {
            var parts = new List<string>();
            if (DocumentCount > 0) parts.Add($"{DocumentCount} document{S(DocumentCount)} skipped (not drawings)");
            if (UnnumberedCount > 0) parts.Add($"{UnnumberedCount} row{S(UnnumberedCount)} without a Dwg/Doc No.");
            return string.Join(" · ", parts);
        }
    }

    public string NotOnListText => NotOnListCount == 0 ? ""
        : ShowNotOnList ? $"Hide the {NotOnListCount} sheet{S(NotOnListCount)} not on the list"
        : $"{NotOnListCount} sheet{S(NotOnListCount)} in the models {(NotOnListCount == 1 ? "is" : "are")} not on the list · show";

    public bool ShowNotOnList
    {
        get => _showNotOnList;
        set
        {
            if (!Set(ref _showNotOnList, value)) return;
            View.Refresh();
            Raise(nameof(NotOnListText));
        }
    }

    public bool HasRows => DrawingCount > 0;
    public string EmptyTitle { get => _emptyTitle; private set => Set(ref _emptyTitle, value); }
    public string EmptyText { get => _emptyText; private set => Set(ref _emptyText, value); }

    /// <summary>Header tick: all, none, or some of the rows that can be ticked.</summary>
    public bool? AllTicked
    {
        get
        {
            var can = Items.Where(i => i.CanTick).ToList();
            if (can.Count == 0 || can.All(i => !i.Tick)) return false;
            return can.All(i => i.Tick) ? true : null;
        }
        set
        {
            bool tick = value ?? false;
            _silent = true;
            foreach (var i in Items.Where(i => i.CanTick)) i.Tick = tick;
            _silent = false;
            OnTickChanged();
        }
    }

    public int TickedCount => Items.Count(i => i.Tick);
    private int TickedUpdates => Items.Count(i => i.Tick && !i.IsMissing);
    private int TickedCreates => Items.Count(i => i.Tick && i.IsMissing);

    public string ApplyText
    {
        get
        {
            int u = TickedUpdates, c = TickedCreates;
            if (u + c == 0) return "Nothing ticked";
            var parts = new List<string>();
            if (u > 0) parts.Add($"Update {u}");
            if (c > 0) parts.Add($"Create {c}");
            return string.Join(" · ", parts) + " in Revit";
        }
    }

    public bool HasCreates => MissingCount > 0;

    /// <summary>New sheets are placeholder sheets (default) rather than sheets with a title block.</summary>
    public bool Placeholders
    {
        get => _placeholders;
        set
        {
            if (!Set(ref _placeholders, value)) return;
            _main.DeliverablesPlaceholders = value;
            Raise(nameof(UseTitleBlock));
        }
    }

    public bool UseTitleBlock { get => !_placeholders; set => Placeholders = !value; }

    /// <summary>The open Revit models new sheets can go in.</summary>
    public List<DocumentNode> Targets
    {
        get => _targets;
        private set
        {
            _targets = value;
            Raise();
            Raise(nameof(HasManyTargets));
            Raise(nameof(HasOneTarget));
        }
    }

    public bool HasManyTargets => _targets.Count > 1;
    public bool HasOneTarget => _targets.Count <= 1;

    public DocumentNode? Target
    {
        get => _target;
        set { if (Set(ref _target, value)) Raise(nameof(TargetText)); }
    }

    public string TargetText => _target is null ? "No Revit model open" : _target.Title;

    private static string S(int n) => n == 1 ? "" : "s";

    // ------------------------------------------------------------------ read

    /// <summary>Reads again when the page is shown or the hub comes back to the front (not more than every few seconds).</summary>
    public Task RefreshIfStaleAsync() => DateTime.UtcNow - _lastRead > TimeSpan.FromSeconds(4) && !_busy ? RefreshAsync() : Task.CompletedTask;

    /// <summary>Reads the list (from Excel when it is open) and compares it with the models' sheets.</summary>
    public async Task RefreshAsync()
    {
        Raise(nameof(WorkbookName));
        Raise(nameof(HasWorkbook));
        Targets = _main.SheetTargets();
        if (_target is null || !_targets.Contains(_target))
            Target = _targets.FirstOrDefault(d => d.IsChecked) ?? _targets.FirstOrDefault();
        Raise(nameof(TargetText));
        if (_main.WorkbookPath is not { } path)
        {
            Show(Array.Empty<DeliverableComparison>());
            Empty("No workbook chosen", "Choose the Budget Tool workbook: its Deliverables List is compared with the open models.");
            return;
        }
        int version = ++_version;
        IsBusy = true;
        try
        {
            await _main.EnsureSheetsViewAsync();
            var table = _main.Table;
            if (table is null || !_main.IsSheetsView)
            {
                Show(Array.Empty<DeliverableComparison>());
                Empty("No sheets loaded", "Open a model in Revit (or a drawing in AutoCAD) and tick it under Sheets & data.");
                return;
            }
            var info = await _main.ReadDeliverablesAsync(path);
            if (version != _version) return;
            _workbook = info;
            _lastRead = DateTime.UtcNow;
            // Documents (specs, scope of work, estimates) are on the list but are not drawings.
            var drawings = info.Items.Where(i => !IsDocument(i)).ToList();
            DocumentCount = info.Items.Count - drawings.Count + info.UnnumberedDocuments;
            UnnumberedCount = info.Unnumbered - info.UnnumberedDocuments;
            var comparison = await Task.Run(() => DeliverablesCompare.Compare(drawings, table));
            if (version != _version) return;
            Show(comparison);

            var layout = info.Layout;
            string where = layout is null ? "" : $" · header row {layout.HeaderRow}"
                + (layout.Column(DeliverablesLayout.Number) is var c && c > 0 ? $" · numbers in column {new ListHeader(c, "").Letter}" : "");
            Source = info.ListSheet.Length == 0 ? "" : $"{info.ListSheet}{where} · {(info.Live ? "live from Excel" : "as last saved")} · {DateTime.Now:t}";
            Message = string.Join(" ", info.Warnings);

            if (info.ListSheet.Length == 0)
                Empty("No deliverables list found", "Nexus looks for a worksheet with Dwg/Doc No. and Drawing Title headers. Choose it with ⚙ › List columns….");
            else if (drawings.Count == 0)
                Empty("No drawings on the list yet",
                    (DocumentCount > 0 ? $"The list has {DocumentCount} document{S(DocumentCount)} (specifications, scope, estimates) and no drawings. " : "The list is empty. ") +
                    "Add drawings with a Dwg/Doc No. in the discipline tabs' Drawings section and they appear here.");
        }
        catch (Exception ex)
        {
            if (version == _version)
            {
                Show(Array.Empty<DeliverableComparison>());
                Empty("Could not read the workbook", ex.Message);
            }
        }
        finally
        {
            if (version == _version) IsBusy = false;
        }
    }

    private static bool IsDocument(Deliverable d) => d.Type.Contains("Document", StringComparison.OrdinalIgnoreCase);

    private void Empty(string title, string text)
    {
        EmptyTitle = title;
        EmptyText = text;
        Raise(nameof(ShowEmpty));
    }

    public bool ShowEmpty => EmptyTitle.Length > 0;

    private void Show(IReadOnlyList<DeliverableComparison> comparison)
    {
        foreach (var i in Items) i.Changed -= OnTickChanged;
        Items.Clear();
        foreach (var c in comparison
                     .OrderBy(c => c.Result switch { DeliverableResult.NotInModel => 1, DeliverableResult.Differs => 0, DeliverableResult.NotOnList => 3, _ => 2 })
                     .ThenBy(c => c.Number, NaturalComparer.Instance))
        {
            var item = new DeliverableItem(c);
            item.Changed += OnTickChanged;
            Items.Add(item);
        }
        Empty("", "");
        View.Refresh();
        foreach (var name in new[] { nameof(DrawingCount), nameof(MatchCount), nameof(DiffersCount), nameof(MissingCount), nameof(NotOnListCount), nameof(HasNotOnList),
                     nameof(Summary), nameof(Footnote), nameof(NotOnListText), nameof(HasRows), nameof(HasCreates), nameof(DocumentCount) })
            Raise(name);
        OnTickChanged();
    }

    private void OnTickChanged()
    {
        if (_silent) return;
        Raise(nameof(AllTicked));
        Raise(nameof(TickedCount));
        Raise(nameof(ApplyText));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    // ------------------------------------------------------------------ write

    /// <summary>Updates the ticked Revit sheets and creates the ticked missing ones, one transaction per model.</summary>
    private async Task ApplyAsync()
    {
        var ticked = Items.Where(i => i.Tick).ToList();
        if (ticked.Count == 0) return;
        IsBusy = true;
        try
        {
            Message = await _main.SyncFromListAsync(ticked, _target, _placeholders);
        }
        finally
        {
            IsBusy = false;
        }
        string done = Message;
        await RefreshAsync();
        Message = done;
    }

    // ------------------------------------------------------------------ list columns

    /// <summary>List columns…: pick the worksheet, header row and the column of each field, with a preview.</summary>
    private async Task ChooseColumnsAsync()
    {
        if (_main.WorkbookPath is not { } path) return;
        Dictionary<string, IListGrid> sheets;
        IsBusy = true;
        try
        {
            sheets = await Task.Run(() => Deliverables.SavedSheets(path));
            var current = _workbook?.Layout?.Sheet ?? _main.DeliverablesLayoutFor(path)?.Sheet;
            if (current is { Length: > 0 })
            {
                try
                {
                    var live = await ExcelLive.RunSta(() =>
                    {
                        object? wb = ExcelLive.FindOpenWorkbook(path);
                        if (wb is null) return null;
                        try { return ExcelLive.ReadSheets(wb, new[] { current }); }
                        finally { Marshal.ReleaseComObject(wb); }
                    });
                    if (live is not null) foreach (var (k, v) in live) sheets[k] = v;
                }
                catch { /* the saved file is shown */ }
            }
        }
        catch (Exception ex)
        {
            Message = "Could not read the workbook: " + ex.Message;
            return;
        }
        finally
        {
            IsBusy = false;
        }
        var start = _main.DeliverablesLayoutFor(path) ?? _workbook?.Layout;
        var dialog = new DeliverablesColumnsWindow(Path.GetFileName(path), sheets, start) { Owner = System.Windows.Application.Current.MainWindow };
        if (dialog.ShowDialog() != true) return;
        _main.SaveDeliverablesLayout(path, dialog.Result);
        await RefreshAsync();
    }
}

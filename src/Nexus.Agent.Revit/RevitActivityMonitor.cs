using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using Nexus.Agent;
using Nexus.Contracts;

namespace Nexus.Agent.Revit;

/// <summary>
/// Usage tracking in Revit: listens to Revit's own events and records what the person does — documents opened,
/// saved, synchronized (and how long that took), every committed change (Revit's transaction name and how many
/// elements it added, changed and deleted), undos (rework), warnings and errors, and optionally every built-in
/// command. Each handler only reads what Revit hands it and queues one small event: nothing here changes the model,
/// shows anything, or waits for the disk.
/// </summary>
internal sealed class RevitActivityMonitor : IDisposable
{
    private readonly UIControlledApplication _app;
    private readonly UsageJournal _usage;
    private readonly AgentLog _log;
    private readonly Dictionary<string, DateTime> _opening = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _syncing = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AddInCommandBinding> _bindings = new();
    private string? _activeDocument;
    private DateTime _lastViewEvent;

    public RevitActivityMonitor(UIControlledApplication app, UsageJournal usage, AgentLog log)
    {
        _app = app;
        _usage = usage;
        _log = log;
        var c = app.ControlledApplication;
        c.DocumentOpening += OnOpening;
        c.DocumentOpened += OnOpened;
        c.DocumentCreated += OnCreated;
        c.DocumentSaved += OnSaved;
        c.DocumentSavedAs += OnSavedAs;
        c.DocumentClosing += OnClosing;
        c.DocumentSynchronizingWithCentral += OnSyncing;
        c.DocumentSynchronizedWithCentral += OnSynced;
        c.DocumentChanged += OnChanged;
        c.FailuresProcessing += OnFailures;
        app.ViewActivated += OnViewActivated;
        if (usage.Settings.TrackRevitCommands) BindCommands();
        _usage.Record(UsageKinds.Session, "start");
    }

    // ------------------------------------------------------------------ documents

    private static string Title(Document? doc)
    {
        try { return doc?.Title ?? ""; } catch { return ""; }
    }

    private void OnOpening(object? sender, DocumentOpeningEventArgs e) => Safe(() =>
    {
        if (!string.IsNullOrEmpty(e.PathName)) _opening[System.IO.Path.GetFileName(e.PathName)] = DateTime.UtcNow;
    });

    private void OnOpened(object? sender, DocumentOpenedEventArgs e) => Safe(() =>
    {
        var doc = e.Document;
        long? ms = null;
        string file = "";
        try { file = System.IO.Path.GetFileName(doc?.PathName ?? ""); } catch { /* ignored */ }
        if (file.Length > 0 && _opening.TryGetValue(file, out var started))
        {
            ms = (long)(DateTime.UtcNow - started).TotalMilliseconds;
            _opening.Remove(file);
        }
        bool failed = e.Status != RevitAPIEventStatus.Succeeded;
        _usage.Record(UsageKinds.Document, "open", outcome: failed ? UsageOutcomes.Failed : UsageOutcomes.Ok,
            document: doc is null ? file : Title(doc), durationMs: ms, data: doc is null ? null : DocumentData(doc));
    });

    private void OnCreated(object? sender, DocumentCreatedEventArgs e) =>
        Safe(() => _usage.Record(UsageKinds.Document, "new", document: Title(e.Document)));

    private void OnSaved(object? sender, DocumentSavedEventArgs e) => Safe(() =>
        _usage.Record(UsageKinds.Document, "save", outcome: e.Status == RevitAPIEventStatus.Succeeded ? UsageOutcomes.Ok : UsageOutcomes.Failed,
            document: Title(e.Document)));

    private void OnSavedAs(object? sender, DocumentSavedAsEventArgs e) => Safe(() =>
        _usage.Record(UsageKinds.Document, "saveAs", outcome: e.Status == RevitAPIEventStatus.Succeeded ? UsageOutcomes.Ok : UsageOutcomes.Failed,
            document: Title(e.Document)));

    private void OnClosing(object? sender, DocumentClosingEventArgs e) =>
        Safe(() => _usage.Record(UsageKinds.Document, "close", document: Title(e.Document)));

    private void OnSyncing(object? sender, DocumentSynchronizingWithCentralEventArgs e) =>
        Safe(() => _syncing[Title(e.Document)] = DateTime.UtcNow);

    private void OnSynced(object? sender, DocumentSynchronizedWithCentralEventArgs e) => Safe(() =>
    {
        string title = Title(e.Document);
        long? ms = null;
        if (_syncing.TryGetValue(title, out var started))
        {
            ms = (long)(DateTime.UtcNow - started).TotalMilliseconds;
            _syncing.Remove(title);
        }
        _usage.Record(UsageKinds.Document, "sync", outcome: e.Status == RevitAPIEventStatus.Succeeded ? UsageOutcomes.Ok : UsageOutcomes.Failed,
            document: title, durationMs: ms);
    });

    private static Dictionary<string, string> DocumentData(Document doc)
    {
        var data = new Dictionary<string, string>();
        try
        {
            data["family"] = doc.IsFamilyDocument ? "true" : "false";
            data["workshared"] = doc.IsWorkshared ? "true" : "false";
        }
        catch { /* ignored */ }
        return data;
    }

    private void OnViewActivated(object? sender, ViewActivatedEventArgs e) => Safe(() =>
    {
        string title = Title(e.Document);
        if (!string.Equals(title, _activeDocument, StringComparison.Ordinal))
        {
            _activeDocument = title;
            _usage.Record(UsageKinds.Document, "activate", document: title);
            _lastViewEvent = DateTime.UtcNow;
            return;
        }
        // Switching views is activity (it counts toward active time) but not worth a line each time: one a minute.
        if (DateTime.UtcNow - _lastViewEvent < TimeSpan.FromMinutes(1)) return;
        _lastViewEvent = DateTime.UtcNow;
        _usage.Record(UsageKinds.Command, "View", document: title);
    });

    // ------------------------------------------------------------------ changes

    private void OnChanged(object? sender, DocumentChangedEventArgs e) => Safe(() =>
    {
        var doc = e.GetDocument();
        string title = Title(doc);
        var names = e.GetTransactionNames();
        int added = e.GetAddedElementIds().Count, modified = e.GetModifiedElementIds().Count, deleted = e.GetDeletedElementIds().Count;
        string kind = e.Operation switch
        {
            UndoOperation.TransactionUndone => UsageKinds.Undo,
            UndoOperation.TransactionRedone => UsageKinds.Redo,
            _ => UsageKinds.Transaction,
        };
        // Nexus's own changes are recorded as operations by the agent (with who asked for them); here they show the
        // elements they touched. Everything else the person did in Revit.
        foreach (var name in names.Count == 0 ? new List<string> { "(unnamed)" } : names.ToList())
        {
            bool nexus = name.StartsWith("Nexus", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Bulk Rename", StringComparison.OrdinalIgnoreCase);
            _usage.Record(new UsageEvent
            {
                Kind = kind,
                Name = name,
                Origin = nexus ? UsageOrigins.Hub : UsageOrigins.User,
                Document = title,
                Items = added + modified + deleted,
                Data = new Dictionary<string, string>
                {
                    ["added"] = added.ToString(),
                    ["modified"] = modified.ToString(),
                    ["deleted"] = deleted.ToString(),
                },
            });
        }
    });

    /// <summary>Element ids and numbers in a warning make every occurrence different; without them they group.</summary>
    private static readonly Regex Ids = new(@"\b(id|ID|Id)\s*\d+|\d{3,}", RegexOptions.Compiled);

    internal static string NormalizeWarning(string text)
    {
        text = Ids.Replace(text ?? "", "#");
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length > 160 ? text.Substring(0, 160) : text;
    }

    private void OnFailures(object? sender, FailuresProcessingEventArgs e) => Safe(() =>
    {
        var accessor = e.GetFailuresAccessor();
        var messages = accessor.GetFailureMessages();
        if (messages.Count == 0) return;
        string doc = Title(accessor.GetDocument());
        string transaction = "";
        try { transaction = accessor.GetTransactionName(); } catch { /* ignored */ }
        // One event per distinct message in this change, with how many elements it is about.
        foreach (var group in messages.GroupBy(m => (m.GetSeverity(), NormalizeWarning(m.GetDescriptionText()))))
        {
            var (severity, text) = group.Key;
            int elements = group.Sum(m => { try { return m.GetFailingElementIds().Count; } catch { return 0; } });
            _usage.Record(new UsageEvent
            {
                Kind = severity == FailureSeverity.Warning ? UsageKinds.Warning : UsageKinds.Error,
                Name = text,
                Outcome = severity == FailureSeverity.Warning ? UsageOutcomes.Ok : UsageOutcomes.Failed,
                Document = doc,
                Items = elements,
                Data = string.IsNullOrEmpty(transaction) ? null : new Dictionary<string, string> { ["transaction"] = transaction },
            });
        }
    });

    // ------------------------------------------------------------------ commands (optional)

    /// <summary>
    /// Every postable built-in command, watched with BeforeExecuted only (so Revit still runs the command itself).
    /// A command another add-in has already bound is skipped.
    /// </summary>
    private void BindCommands()
    {
        int bound = 0, skipped = 0;
        foreach (PostableCommand command in Enum.GetValues(typeof(PostableCommand)))
        {
            try
            {
                var id = RevitCommandId.LookupPostableCommandId(command);
                if (id is null || !id.CanHaveBinding || id.HasBinding) { skipped++; continue; }
                var binding = _app.CreateAddInCommandBinding(id);
                binding.BeforeExecuted += OnBeforeCommand;
                _bindings.Add(binding);
                bound++;
            }
            catch { skipped++; }
        }
        _log.Info($"Usage: watching {bound} Revit commands ({skipped} not available or bound by another add-in).");
    }

    private void OnBeforeCommand(object? sender, BeforeExecutedEventArgs e) => Safe(() =>
    {
        string name = e.CommandId?.Name ?? "?";
        // "ID_OBJECTS_WALL" → "OBJECTS_WALL": readable enough, and stable across languages.
        if (name.StartsWith("ID_", StringComparison.Ordinal)) name = name.Substring(3);
        _usage.Record(UsageKinds.Command, name, document: Title(e.ActiveDocument));
    });

    // ------------------------------------------------------------------

    private void Safe(Action action)
    {
        try { action(); }
        catch (Exception ex) { _log.Warn("Usage tracking: an event could not be recorded.", ex); }
    }

    public void Dispose()
    {
        try
        {
            var c = _app.ControlledApplication;
            c.DocumentOpening -= OnOpening;
            c.DocumentOpened -= OnOpened;
            c.DocumentCreated -= OnCreated;
            c.DocumentSaved -= OnSaved;
            c.DocumentSavedAs -= OnSavedAs;
            c.DocumentClosing -= OnClosing;
            c.DocumentSynchronizingWithCentral -= OnSyncing;
            c.DocumentSynchronizedWithCentral -= OnSynced;
            c.DocumentChanged -= OnChanged;
            c.FailuresProcessing -= OnFailures;
            _app.ViewActivated -= OnViewActivated;
            foreach (var b in _bindings) b.BeforeExecuted -= OnBeforeCommand;
        }
        catch { /* shutting down */ }
        _usage.Record(UsageKinds.Session, "stop");
    }
}

/// <summary>Records Nexus's own ribbon buttons (one line in each command's Execute).</summary>
internal static class RevitUsage
{
    public static void Command(string name, string? document = null) =>
        AgentApplication.Instance?.Usage?.Record(UsageKinds.Command, "Nexus: " + name, document: document);
}

using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Nexus.Agent;
using Nexus.Contracts;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace Nexus.Agent.Acad;

/// <summary>
/// Usage tracking in AutoCAD, Civil 3D and Plant 3D: every command (how long it ran, and whether it finished, was
/// cancelled or failed), undo commands (rework), unknown commands (mistyped), and drawings opened, saved, made
/// active and closed. Handlers only queue one small event each; nothing waits for the disk.
/// </summary>
internal sealed class AcadActivityMonitor : IDisposable
{
    private readonly UsageJournal _usage;
    private readonly AgentLog _log;
    private readonly DocumentCollection _documents;
    private readonly HashSet<Document> _watched = new();
    /// <summary>Commands running in each drawing, innermost last (transparent commands nest).</summary>
    private readonly Dictionary<Document, List<(string Name, DateTime Started)>> _running = new();

    /// <summary>Commands that take something back: counted as rework.</summary>
    private static readonly HashSet<string> UndoCommands = new(StringComparer.OrdinalIgnoreCase) { "U", "UNDO", "OOPS" };
    /// <summary>Commands that are only noise for usage (Nexus's own plumbing, the command line itself).</summary>
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase) { "NEXUSJOB", "" };

    public AcadActivityMonitor(UsageJournal usage, AgentLog log)
    {
        _usage = usage;
        _log = log;
        _documents = AcApp.DocumentManager;
        _documents.DocumentCreated += OnCreated;
        _documents.DocumentToBeDestroyed += OnToBeDestroyed;
        _documents.DocumentActivated += OnActivated;
        foreach (Document doc in _documents) Watch(doc);
        _usage.Record(UsageKinds.Session, "start");
    }

    private static string Title(Document? doc)
    {
        try { return doc is null ? "" : Path.GetFileName(doc.Name); } catch { return ""; }
    }

    private void Watch(Document doc)
    {
        if (!_watched.Add(doc)) return;
        doc.CommandWillStart += OnCommandWillStart;
        doc.CommandEnded += OnCommandEnded;
        doc.CommandCancelled += OnCommandCancelled;
        doc.CommandFailed += OnCommandFailed;
        doc.UnknownCommand += OnUnknownCommand;
        try { doc.Database.SaveComplete += OnSaveComplete; } catch { /* ignored */ }
    }

    private void Unwatch(Document doc)
    {
        if (!_watched.Remove(doc)) return;
        try
        {
            doc.CommandWillStart -= OnCommandWillStart;
            doc.CommandEnded -= OnCommandEnded;
            doc.CommandCancelled -= OnCommandCancelled;
            doc.CommandFailed -= OnCommandFailed;
            doc.UnknownCommand -= OnUnknownCommand;
            doc.Database.SaveComplete -= OnSaveComplete;
        }
        catch { /* closing */ }
        _running.Remove(doc);
    }

    // ------------------------------------------------------------------ drawings

    private void OnCreated(object? sender, DocumentCollectionEventArgs e) => Safe(() =>
    {
        Watch(e.Document);
        _usage.Record(UsageKinds.Document, "open", document: Title(e.Document));
    });

    private void OnToBeDestroyed(object? sender, DocumentCollectionEventArgs e) => Safe(() =>
    {
        _usage.Record(UsageKinds.Document, "close", document: Title(e.Document));
        Unwatch(e.Document);
    });

    private void OnActivated(object? sender, DocumentCollectionEventArgs e) =>
        Safe(() => _usage.Record(UsageKinds.Document, "activate", document: Title(e.Document)));

    private void OnSaveComplete(object? sender, DatabaseIOEventArgs e) =>
        Safe(() => _usage.Record(UsageKinds.Document, "save", document: Path.GetFileName(e.FileName ?? "")));

    // ------------------------------------------------------------------ commands

    private void OnCommandWillStart(object? sender, CommandEventArgs e) => Safe(() =>
    {
        if (sender is not Document doc) return;
        if (!_running.TryGetValue(doc, out var stack)) _running[doc] = stack = new();
        stack.Add((e.GlobalCommandName ?? "", DateTime.UtcNow));
    });

    private void OnCommandEnded(object? sender, CommandEventArgs e) => Finish(sender, e, UsageOutcomes.Ok);
    private void OnCommandCancelled(object? sender, CommandEventArgs e) => Finish(sender, e, UsageOutcomes.Cancelled);
    private void OnCommandFailed(object? sender, CommandEventArgs e) => Finish(sender, e, UsageOutcomes.Failed);

    private void Finish(object? sender, CommandEventArgs e, string outcome) => Safe(() =>
    {
        string name = e.GlobalCommandName ?? "";
        long? ms = null;
        if (sender is Document doc && _running.TryGetValue(doc, out var stack))
        {
            int i = stack.FindLastIndex(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            if (i >= 0)
            {
                ms = (long)(DateTime.UtcNow - stack[i].Started).TotalMilliseconds;
                stack.RemoveAt(i);
            }
        }
        if (Ignored.Contains(name)) return;
        _usage.Record(new UsageEvent
        {
            Kind = UndoCommands.Contains(name) ? UsageKinds.Undo : UsageKinds.Command,
            Name = name,
            Outcome = outcome,
            Document = Title(sender as Document),
            DurationMs = ms,
        });
    });

    private void OnUnknownCommand(object? sender, UnknownCommandEventArgs e) => Safe(() =>
        _usage.Record(UsageKinds.Error, "Unknown command", outcome: UsageOutcomes.Failed, document: Title(sender as Document),
            error: e.GlobalCommandName));

    // ------------------------------------------------------------------

    private void Safe(Action action)
    {
        try { action(); }
        catch (System.Exception ex) { _log.Warn("Usage tracking: an event could not be recorded.", ex); }
    }

    public void Dispose()
    {
        try
        {
            _documents.DocumentCreated -= OnCreated;
            _documents.DocumentToBeDestroyed -= OnToBeDestroyed;
            _documents.DocumentActivated -= OnActivated;
            foreach (var doc in _watched.ToList()) Unwatch(doc);
        }
        catch { /* shutting down */ }
        _usage.Record(UsageKinds.Session, "stop");
    }
}

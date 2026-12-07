using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nexus.Contracts;

/// <summary>What happened. One <see cref="UsageEvent"/> has one kind.</summary>
public static class UsageKinds
{
    /// <summary>A program (Revit, AutoCAD, the hub, the MCP server) started or stopped. Name: "start" / "stop".</summary>
    public const string Session = "session";
    /// <summary>A document was opened, saved, closed or made active. Name: "open", "save", "close", "activate".</summary>
    public const string Document = "document";
    /// <summary>A program command ran (AutoCAD LINE, a Revit ribbon command, a Nexus button). Name: the command.</summary>
    public const string Command = "command";
    /// <summary>A change was committed to the model (a Revit transaction). Name: the transaction (e.g. "Wall", "Delete").</summary>
    public const string Transaction = "transaction";
    /// <summary>A change was undone. Name: what was undone. Rework: counted as an operation done incorrectly.</summary>
    public const string Undo = "undo";
    /// <summary>An undone change was redone.</summary>
    public const string Redo = "redo";
    /// <summary>The program warned about a change (a Revit warning). Name: the warning text, without element ids.</summary>
    public const string Warning = "warning";
    /// <summary>The program refused or rolled back a change (a Revit error, a failed or cancelled command).</summary>
    public const string Error = "error";
    /// <summary>Nexus did something in a program for the hub, an AI assistant or the CLI (read, write, PDF, tool…).</summary>
    public const string Operation = "operation";
    /// <summary>An AI assistant called a Nexus tool (recorded by the MCP server). Name: the tool.</summary>
    public const string AiTool = "aiTool";
    /// <summary>A person described a task and how long it takes with and without help (see <see cref="UsageFeedback"/>).</summary>
    public const string Feedback = "feedback";
}

/// <summary>Who asked for it.</summary>
public static class UsageOrigins
{
    /// <summary>The person, working in the program.</summary>
    public const string User = "user";
    /// <summary>The person, through the Nexus hub (grid edits, Print &amp; PDF, rename…).</summary>
    public const string Hub = "hub";
    /// <summary>An AI assistant (Claude…) through the Nexus MCP server.</summary>
    public const string Ai = "ai";
    /// <summary>The nexus command-line tool (scripts).</summary>
    public const string Cli = "cli";
    public const string Unknown = "unknown";

    /// <summary>The origin of a request from the client that sent it (<see cref="Envelope.Client"/>).</summary>
    public static string FromClient(string? client) => client?.ToLowerInvariant() switch
    {
        "hub" => Hub,
        "mcp" => Ai,
        "cli" => Cli,
        _ => Unknown,
    };
}

public static class UsageOutcomes
{
    public const string Ok = "ok";
    /// <summary>Some of it worked (some changes applied, some refused).</summary>
    public const string Partial = "partial";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

/// <summary>
/// One line of the usage journal. Small on purpose: what happened, where, for whom, how long and whether it worked.
/// No model content, values or file contents are recorded.
/// </summary>
public sealed class UsageEvent
{
    public DateTime Utc { get; set; } = DateTime.UtcNow;
    public string User { get; set; } = "";
    public string Machine { get; set; } = "";
    /// <summary>The program that recorded it: revit, autocad, hub, mcp, cli.</summary>
    public string Source { get; set; } = "";
    /// <summary>The product as people know it: "Revit", "Civil 3D", "Plant 3D"…</summary>
    public string? Product { get; set; }
    public string? Version { get; set; }
    /// <summary>The process that recorded it, so one session's events can be told apart.</summary>
    public int Session { get; set; }
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string Origin { get; set; } = UsageOrigins.User;
    public string Outcome { get; set; } = UsageOutcomes.Ok;
    /// <summary>The document's title, or a short hash of it when names are not recorded (see <see cref="UsageSettings"/>).</summary>
    public string? Document { get; set; }
    public long? DurationMs { get; set; }
    /// <summary>How many things it touched: sheets written, elements changed, entities drawn…</summary>
    public int? Items { get; set; }
    /// <summary>How many of those failed or were refused.</summary>
    public int? Failed { get; set; }
    /// <summary>Why it failed: an error code or message (no stack traces).</summary>
    public string? Error { get; set; }
    /// <summary>Anything else, as short name/value pairs (feedback answers, element counts…).</summary>
    public Dictionary<string, string>? Data { get; set; }
}

/// <summary>
/// A person's own account of one task: what they did, how long it takes without help and with it (review and
/// corrections included), how often they do it, and whether it worked. The only reliable source of "time saved".
/// </summary>
public sealed class UsageFeedback
{
    public string Task { get; set; } = "";
    /// <summary>What helped: "AI" (an assistant), "Nexus" (a hub or add-in tool), or both.</summary>
    public string Helper { get; set; } = "AI";
    /// <summary>Minutes the task takes the usual way.</summary>
    public double ManualMinutes { get; set; }
    /// <summary>Minutes it took with help, including checking and fixing the result.</summary>
    public double AssistedMinutes { get; set; }
    /// <summary>How many times a month the person does this task.</summary>
    public double TimesPerMonth { get; set; }
    public bool Successful { get; set; } = true;
    /// <summary>Optional category for rolling up: "Drawing checks", "PDF extraction", "Excel", "Scripts"…</summary>
    public string? Category { get; set; }
    public string? Note { get; set; }

    public const string KeyManual = "manualMinutes", KeyAssisted = "assistedMinutes", KeyPerMonth = "timesPerMonth",
        KeyHelper = "helper", KeyCategory = "category", KeyNote = "note";

    public UsageEvent ToEvent() => new()
    {
        Kind = UsageKinds.Feedback,
        Name = Task.Trim(),
        Origin = UsageOrigins.User,
        Outcome = Successful ? UsageOutcomes.Ok : UsageOutcomes.Failed,
        Data = new Dictionary<string, string>
        {
            [KeyHelper] = Helper,
            [KeyManual] = ManualMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [KeyAssisted] = AssistedMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [KeyPerMonth] = TimesPerMonth.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [KeyCategory] = Category ?? "",
            [KeyNote] = Note ?? "",
        },
    };

    public static UsageFeedback? FromEvent(UsageEvent e)
    {
        if (e.Kind != UsageKinds.Feedback || e.Data is null) return null;
        double Num(string key) => e.Data.TryGetValue(key, out var s) &&
            double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0;
        string? Text(string key) => e.Data.TryGetValue(key, out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
        return new UsageFeedback
        {
            Task = e.Name,
            Helper = Text(KeyHelper) ?? "AI",
            ManualMinutes = Num(KeyManual),
            AssistedMinutes = Num(KeyAssisted),
            TimesPerMonth = Num(KeyPerMonth),
            Successful = e.Outcome != UsageOutcomes.Failed,
            Category = Text(KeyCategory),
            Note = Text(KeyNote),
        };
    }
}

/// <summary>
/// %LOCALAPPDATA%\Nexus\usage-settings.json. Usage tracking is on and stays on this computer unless a team folder is
/// set; it can be turned off, and document names can be replaced by a hash.
/// </summary>
public sealed class UsageSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>Record document titles. Off: a short hash of the title instead (still groups by document).</summary>
    public bool IncludeDocumentNames { get; set; } = true;
    /// <summary>
    /// A shared folder (\\server\share\NexusUsage) the hub copies this person's journal to, so a team's usage can be
    /// reported together. Empty: nothing leaves this computer.
    /// </summary>
    public string? ShareFolder { get; set; }
    /// <summary>Journal files older than this are deleted from this computer (not from the team folder).</summary>
    public int RetentionDays { get; set; } = 400;
    /// <summary>
    /// Revit: record every built-in Revit command (Wall, Align, Copy…) as it starts. Off by default: it needs a command
    /// binding per command, and only one add-in can bind a command, so another add-in that binds the same commands
    /// (Guardian, pyRevit hooks…) could fail to. Transactions, undos and warnings are recorded either way.
    /// </summary>
    public bool TrackRevitCommands { get; set; }
    /// <summary>A gap longer than this between two events ends a stretch of active time.</summary>
    public int IdleMinutes { get; set; } = 5;

    public static string FilePath => Path.Combine(NexusPaths.Root, "usage-settings.json");

    public static UsageSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<UsageSettings>(File.ReadAllText(FilePath), Json.Options) ?? new UsageSettings();
        }
        catch { /* a broken file means the defaults */ }
        return new UsageSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(NexusPaths.Root);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json.Indented));
    }
}

/// <summary>
/// Appends <see cref="UsageEvent"/>s to this program's journal: one JSON line per event, one file per program
/// session per day, under %LOCALAPPDATA%\Nexus\usage\. <see cref="Record"/> only queues the event: the file is
/// written on a background thread every couple of seconds, so a program's own thread never waits for the disk.
/// Never throws.
/// </summary>
public sealed class UsageJournal : IDisposable
{
    private readonly ConcurrentQueue<UsageEvent> _queue = new();
    private readonly Timer? _timer;
    private readonly object _flushGate = new();
    private readonly string _dir;
    private readonly UsageSettings _settings;
    private bool _disposed;

    public UsageJournal(string source, string? product = null, string? version = null, UsageSettings? settings = null,
        string? directory = null, TimeSpan? flushEvery = null)
    {
        Source = source;
        Product = product;
        Version = version;
        _settings = settings ?? UsageSettings.Load();
        _dir = directory ?? UsageFiles.Directory;
        SessionId = System.Diagnostics.Process.GetCurrentProcess().Id;
        if (!_settings.Enabled) return;
        var every = flushEvery ?? TimeSpan.FromSeconds(2);
        if (every > TimeSpan.Zero) _timer = new Timer(_ => Flush(), null, every, every);
    }

    public string Source { get; }
    public string? Product { get; set; }
    public string? Version { get; set; }
    public int SessionId { get; }
    public bool Enabled => _settings.Enabled && !_disposed;
    public UsageSettings Settings => _settings;

    /// <summary>Queue an event. Fills in time, user, machine, program and session; hides the document title if asked.</summary>
    public void Record(UsageEvent e)
    {
        if (!Enabled) return;
        try
        {
            if (e.Utc == default) e.Utc = DateTime.UtcNow;
            if (string.IsNullOrEmpty(e.User)) e.User = Environment.UserName;
            if (string.IsNullOrEmpty(e.Machine)) e.Machine = Environment.MachineName;
            if (string.IsNullOrEmpty(e.Source)) e.Source = Source;
            e.Product ??= Product;
            e.Version ??= Version;
            if (e.Session == 0) e.Session = SessionId;
            if (e.Document is { Length: > 0 } doc && !_settings.IncludeDocumentNames) e.Document = UsageFiles.HashName(doc);
            if (e.Error is { Length: > 300 } err) e.Error = err.Substring(0, 300);
            _queue.Enqueue(e);
        }
        catch { /* never into the program */ }
    }

    /// <summary>Shorthand for the common case.</summary>
    public void Record(string kind, string name, string origin = UsageOrigins.User, string outcome = UsageOutcomes.Ok,
        string? document = null, long? durationMs = null, int? items = null, int? failed = null, string? error = null,
        Dictionary<string, string>? data = null) =>
        Record(new UsageEvent
        {
            Kind = kind, Name = name, Origin = origin, Outcome = outcome, Document = document, DurationMs = durationMs,
            Items = items, Failed = failed, Error = error, Data = data,
        });

    /// <summary>Write what is queued. Called by the timer; call it yourself before the program exits.</summary>
    public void Flush()
    {
        if (_queue.IsEmpty) return;
        lock (_flushGate)
        {
            try
            {
                var byFile = new Dictionary<string, StringBuilder>();
                while (_queue.TryDequeue(out var e))
                {
                    string file = UsageFiles.FileFor(_dir, e.Utc.ToLocalTime(), Source, SessionId);
                    if (!byFile.TryGetValue(file, out var sb)) byFile[file] = sb = new StringBuilder();
                    sb.Append(JsonSerializer.Serialize(e, Json.Options)).Append('\n');
                }
                foreach (var kv in byFile)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(kv.Key)!);
                    File.AppendAllText(kv.Key, kv.Value.ToString(), new UTF8Encoding(false));
                }
            }
            catch { /* a full disk or a locked file: the events are lost, the program is not */ }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        try { _timer?.Dispose(); } catch { /* ignored */ }
        Flush();
        _disposed = true;
    }
}

/// <summary>Where journals live, and reading them back.</summary>
public static class UsageFiles
{
    public static string Directory => Path.Combine(NexusPaths.Root, "usage");

    /// <summary>usage\2026-12\2026-12-07.revit-1234.jsonl</summary>
    public static string FileFor(string dir, DateTime local, string source, int session) =>
        Path.Combine(dir, local.ToString("yyyy-MM"), $"{local:yyyy-MM-dd}.{source}-{session}.jsonl");

    /// <summary>A short, stable stand-in for a name that must not be recorded.</summary>
    public static string HashName(string name)
    {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(name.Trim().ToLowerInvariant()));
        var sb = new StringBuilder("doc-");
        for (int i = 0; i < 4; i++) sb.Append(bytes[i].ToString("x2"));
        return sb.ToString();
    }

    /// <summary>Every journal file under a folder (this computer's, or a team folder with one subfolder per person).</summary>
    public static IEnumerable<string> JournalFiles(string root, DateTime? fromLocal = null, DateTime? toLocal = null)
    {
        if (!System.IO.Directory.Exists(root)) yield break;
        foreach (var file in System.IO.Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(file);
            if (name.Length >= 10 && DateTime.TryParseExact(name.Substring(0, 10), "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day))
            {
                if (fromLocal is { } f && day < f.Date) continue;
                if (toLocal is { } t && day > t.Date) continue;
            }
            yield return file;
        }
    }

    /// <summary>The events in journal files; lines that do not parse (a half-written last line) are skipped.</summary>
    public static IEnumerable<UsageEvent> Read(IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            string[] lines;
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                lines = reader.ReadToEnd().Split('\n');
            }
            catch { continue; }
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                UsageEvent? e = null;
                try { e = JsonSerializer.Deserialize<UsageEvent>(line, Json.Options); }
                catch { /* skipped */ }
                if (e is not null) yield return e;
            }
        }
    }

    /// <summary>Delete this computer's journal files older than <paramref name="days"/> days.</summary>
    public static int Prune(string dir, int days)
    {
        if (days <= 0) return 0;
        int deleted = 0;
        var cutoff = DateTime.Now.Date.AddDays(-days);
        foreach (var file in JournalFiles(dir, toLocal: cutoff.AddDays(-1)).ToList())
        {
            // Only files named by date (a file without one is not a journal file).
            var name = Path.GetFileName(file);
            if (name.Length < 10 || !DateTime.TryParseExact(name.Substring(0, 10), "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _)) continue;
            try { File.Delete(file); deleted++; } catch { /* in use: next time */ }
        }
        return deleted;
    }
}

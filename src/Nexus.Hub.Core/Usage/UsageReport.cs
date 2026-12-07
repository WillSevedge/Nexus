using Nexus.Contracts;

namespace Nexus.Hub.Core.Usage;

/// <summary>What to report on.</summary>
public sealed class UsageReportOptions
{
    public DateTime? FromLocal { get; set; }
    public DateTime? ToLocal { get; set; }
    /// <summary>Only these people (Windows user names); empty: everyone in the journals.</summary>
    public HashSet<string> Users { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A gap longer than this between two events ends a stretch of active time.</summary>
    public TimeSpan Idle { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>A person counts as a repeat AI user with AI tool calls on at least this many different days.</summary>
    public int RepeatAiDays { get; set; } = 3;
    /// <summary>How many rows the "top" lists keep.</summary>
    public int Top { get; set; } = 15;
    /// <summary>
    /// How many people could use these tools (for the adoption percentage). 0: unknown, and no percentage is shown,
    /// because the journals only know the people who used Nexus.
    /// </summary>
    public int EligibleUsers { get; set; }
}

public sealed class CountRow
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
    public int Failed { get; set; }
    public int Users { get; set; }
    public long Items { get; set; }
    /// <summary>Median duration in milliseconds, when durations were recorded.</summary>
    public long? MedianMs { get; set; }
    public double FailureRate => Count == 0 ? 0 : (double)Failed / Count;
}

public sealed class PersonRow
{
    public string User { get; set; } = "";
    public int ActiveDays { get; set; }
    public double ActiveHours { get; set; }
    public double AiHours { get; set; }
    public int AiToolCalls { get; set; }
    public int AiDays { get; set; }
    public int Operations { get; set; }
    public int Changes { get; set; }
    public int Undos { get; set; }
    public int Warnings { get; set; }
    public List<string> Products { get; set; } = new();
    public double UndoRate => Changes == 0 ? 0 : (double)Undos / Changes;
}

public sealed class MonthRow
{
    public string Month { get; set; } = "";
    public int ActiveUsers { get; set; }
    public int AiUsers { get; set; }
    public int AiToolCalls { get; set; }
    public double ActiveHours { get; set; }
    public int Undos { get; set; }
    public int Changes { get; set; }
}

public sealed class FeedbackRow
{
    public string User { get; set; } = "";
    public DateTime Local { get; set; }
    public UsageFeedback Feedback { get; set; } = new();
    /// <summary>Hours a month the person says this saves (0 when it did not work or is not faster).</summary>
    public double HoursSavedPerMonth { get; set; }
}

public sealed class CategoryRow
{
    public string Category { get; set; } = "";
    public int Tasks { get; set; }
    public int People { get; set; }
    public int Unsuccessful { get; set; }
    public double HoursSavedPerMonth { get; set; }
}

/// <summary>
/// The usage journals summed up the way the question is asked: adoption first (who uses what, how often), then
/// quality signals (undo, warnings, failed operations and AI tool calls), then the time people themselves say they
/// save. Measured numbers and reported numbers are kept apart and labelled, so nothing estimated reads as measured.
/// </summary>
public sealed class UsageReport
{
    public DateTime FromLocal { get; set; }
    public DateTime ToLocal { get; set; }
    public DateTime GeneratedLocal { get; set; } = DateTime.Now;
    public int Events { get; set; }

    // Adoption
    /// <summary>Everyone in the journals (feedback included).</summary>
    public int Users { get; set; }
    /// <summary>People who worked in Revit/AutoCAD (not only the hub, the CLI or feedback).</summary>
    public int ProgramUsers { get; set; }
    public int AiUsers { get; set; }
    public int RepeatAiUsers { get; set; }
    public int EligibleUsers { get; set; }
    public double? AdoptionRate => EligibleUsers > 0 ? (double)AiUsers / EligibleUsers : null;
    public int AiSessions { get; set; }
    public int AiToolCalls { get; set; }
    public int AiToolFailures { get; set; }
    public double AiToolFailureRate => AiToolCalls == 0 ? 0 : (double)AiToolFailures / AiToolCalls;
    public List<MonthRow> Months { get; set; } = new();
    public List<PersonRow> People { get; set; } = new();
    public List<CountRow> Products { get; set; } = new();
    public List<CountRow> AiClients { get; set; } = new();

    // Time
    public double ActiveHours { get; set; }
    public double AiHours { get; set; }

    // Work
    public List<CountRow> TopCommands { get; set; } = new();
    public List<CountRow> TopChanges { get; set; } = new();
    public List<CountRow> AiTools { get; set; } = new();
    public List<CountRow> Operations { get; set; } = new();
    public List<CountRow> OperationsByOrigin { get; set; } = new();
    public List<CountRow> NexusButtons { get; set; } = new();

    // Quality
    public int Changes { get; set; }
    public int Undos { get; set; }
    public double UndoRate => Changes == 0 ? 0 : (double)Undos / Changes;
    public int Warnings { get; set; }
    public int Errors { get; set; }
    public int CancelledCommands { get; set; }
    public int FailedCommands { get; set; }
    public List<CountRow> TopUndone { get; set; } = new();
    public List<CountRow> TopWarnings { get; set; } = new();
    public List<CountRow> TopErrors { get; set; } = new();
    public List<CountRow> FailingAiTools { get; set; } = new();
    public List<CountRow> SlowestDocumentTasks { get; set; } = new();

    // Reported by people
    public List<FeedbackRow> Feedback { get; set; } = new();
    public List<CategoryRow> FeedbackByCategory { get; set; } = new();
    public double ReportedHoursSavedPerMonth { get; set; }
    public int FeedbackPeople { get; set; }

    /// <summary>Statements the data supports, and what it does not, in plain words.</summary>
    public List<string> CanSay { get; set; } = new();
    public List<string> CannotSay { get; set; } = new();

    public static UsageReport Build(IEnumerable<UsageEvent> all, UsageReportOptions? options = null)
    {
        options ??= new UsageReportOptions();
        var events = all
            .Where(e => options.FromLocal is not { } f || e.Utc.ToLocalTime().Date >= f.Date)
            .Where(e => options.ToLocal is not { } t || e.Utc.ToLocalTime().Date <= t.Date)
            .Where(e => options.Users.Count == 0 || options.Users.Contains(e.User))
            .OrderBy(e => e.Utc)
            .ToList();

        var r = new UsageReport
        {
            Events = events.Count,
            EligibleUsers = options.EligibleUsers,
            FromLocal = options.FromLocal?.Date ?? (events.Count > 0 ? events[0].Utc.ToLocalTime().Date : DateTime.Today),
            ToLocal = options.ToLocal?.Date ?? (events.Count > 0 ? events[^1].Utc.ToLocalTime().Date : DateTime.Today),
        };

        static bool IsAi(UsageEvent e) => e.Kind == UsageKinds.AiTool;
        static bool IsChange(UsageEvent e) => e.Kind == UsageKinds.Transaction ||
            (e.Kind == UsageKinds.Command && e.Source == "autocad" && e.Outcome == UsageOutcomes.Ok);
        static string Day(UsageEvent e) => e.Utc.ToLocalTime().ToString("yyyy-MM-dd");
        static string Month(UsageEvent e) => e.Utc.ToLocalTime().ToString("yyyy-MM");

        // ---------------- time: stretches of activity per program session
        var stretches = ActiveTime(events, options.Idle);

        // ---------------- adoption
        var users = events.Select(e => e.User).Where(u => u.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        r.Users = users.Count;
        r.ProgramUsers = DistinctUsers(events.Where(e => e.Source is "revit" or "autocad"));
        var ai = events.Where(IsAi).ToList();
        r.AiToolCalls = ai.Count;
        r.AiToolFailures = ai.Count(e => e.Outcome == UsageOutcomes.Failed);
        r.AiUsers = ai.Select(e => e.User).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        r.RepeatAiUsers = ai.GroupBy(e => e.User, StringComparer.OrdinalIgnoreCase)
            .Count(g => g.Select(Day).Distinct().Count() >= options.RepeatAiDays);
        r.AiSessions = events.Count(e => e.Source == "mcp" && e.Kind == UsageKinds.Session && e.Name == "start");
        r.AiClients = events.Where(e => e.Source == "mcp" && e.Kind == UsageKinds.Session && e.Name == "start")
            .GroupBy(e => e.Data is not null && e.Data.TryGetValue("client", out var c) && c.Length > 0 ? c : "unknown")
            .Select(g => new CountRow { Name = g.Key, Count = g.Count(), Users = DistinctUsers(g) })
            .OrderByDescending(x => x.Count).ToList();

        r.Products = stretches.GroupBy(s => s.Product)
            .Select(g => new CountRow
            {
                Name = g.Key,
                Count = g.Select(s => s.Session).Distinct().Count(),
                Users = g.Select(s => s.User).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                Items = (long)g.Sum(s => s.Duration.TotalMinutes),
            })
            .OrderByDescending(x => x.Items).ToList();

        r.ActiveHours = stretches.Where(s => s.Source != "mcp").Sum(s => s.Duration.TotalHours);
        r.AiHours = stretches.Where(s => s.Source == "mcp").Sum(s => s.Duration.TotalHours);

        r.Months = events.GroupBy(Month).OrderBy(g => g.Key).Select(g => new MonthRow
        {
            Month = g.Key,
            ActiveUsers = DistinctUsers(g),
            AiUsers = DistinctUsers(g.Where(IsAi)),
            AiToolCalls = g.Count(IsAi),
            ActiveHours = stretches.Where(s => s.Source != "mcp" && s.Start.ToString("yyyy-MM") == g.Key).Sum(s => s.Duration.TotalHours),
            Undos = g.Count(e => e.Kind == UsageKinds.Undo),
            Changes = g.Count(IsChange),
        }).ToList();

        r.People = events.Where(e => e.User.Length > 0).GroupBy(e => e.User, StringComparer.OrdinalIgnoreCase).Select(g => new PersonRow
        {
            User = g.Key,
            ActiveDays = g.Select(Day).Distinct().Count(),
            ActiveHours = stretches.Where(s => s.Source != "mcp" && string.Equals(s.User, g.Key, StringComparison.OrdinalIgnoreCase)).Sum(s => s.Duration.TotalHours),
            AiHours = stretches.Where(s => s.Source == "mcp" && string.Equals(s.User, g.Key, StringComparison.OrdinalIgnoreCase)).Sum(s => s.Duration.TotalHours),
            AiToolCalls = g.Count(IsAi),
            AiDays = g.Where(IsAi).Select(Day).Distinct().Count(),
            Operations = g.Count(e => e.Kind == UsageKinds.Operation),
            Changes = g.Count(IsChange),
            Undos = g.Count(e => e.Kind == UsageKinds.Undo),
            Warnings = g.Count(e => e.Kind == UsageKinds.Warning),
            Products = g.Where(e => e.Source != "mcp" && e.Source != "cli" && e.Source != "hub" && !string.IsNullOrEmpty(e.Product))
                .Select(e => e.Product!).Distinct().OrderBy(p => p).ToList(),
        }).OrderByDescending(p => p.ActiveHours).ToList();

        // ---------------- work
        r.TopCommands = Rows(events.Where(e => e.Kind == UsageKinds.Command && !e.Name.StartsWith("Nexus: ", StringComparison.Ordinal) && e.Name != "View"),
            e => e.Product is { Length: > 0 } p ? $"{e.Name} ({p})" : e.Name, options.Top);
        r.TopChanges = Rows(events.Where(e => e.Kind == UsageKinds.Transaction && e.Origin == UsageOrigins.User), e => e.Name, options.Top);
        r.NexusButtons = Rows(events.Where(e => e.Kind == UsageKinds.Command && (e.Name.StartsWith("Nexus: ", StringComparison.Ordinal) || e.Source == "hub")),
            e => e.Name, options.Top);
        r.AiTools = Rows(ai, e => e.Name, options.Top);
        r.FailingAiTools = Rows(ai.Where(e => e.Outcome == UsageOutcomes.Failed), e => e.Name, options.Top);
        var operations = events.Where(e => e.Kind == UsageKinds.Operation).ToList();
        r.Operations = Rows(operations, e => e.Name.StartsWith("tool:", StringComparison.Ordinal) ? "AI/CLI tool: " + e.Name.Substring(5) : OperationLabel(e.Name), options.Top);
        r.OperationsByOrigin = Rows(operations, e => OriginLabel(e.Origin), 10);

        // ---------------- quality
        r.Changes = events.Count(IsChange);
        r.Undos = events.Count(e => e.Kind == UsageKinds.Undo);
        r.Warnings = events.Count(e => e.Kind == UsageKinds.Warning);
        r.Errors = events.Count(e => e.Kind == UsageKinds.Error);
        r.CancelledCommands = events.Count(e => e.Kind == UsageKinds.Command && e.Outcome == UsageOutcomes.Cancelled);
        r.FailedCommands = events.Count(e => e.Kind == UsageKinds.Command && e.Outcome == UsageOutcomes.Failed);
        r.TopUndone = Rows(events.Where(e => e.Kind == UsageKinds.Undo), e => e.Name, options.Top);
        r.TopWarnings = Rows(events.Where(e => e.Kind == UsageKinds.Warning), e => e.Name, options.Top);
        r.TopErrors = Rows(events.Where(e => e.Kind == UsageKinds.Error), e => e.Error is { Length: > 0 } x && e.Name == "Unknown command" ? $"Unknown command: {x}" : e.Name, options.Top);
        r.SlowestDocumentTasks = Rows(events.Where(e => e.Kind == UsageKinds.Document && e.DurationMs > 0 && (e.Name == "open" || e.Name == "sync")),
            e => e.Name == "open" ? "Open model" : "Synchronize with central", 5);

        // ---------------- reported by people
        r.Feedback = events.Where(e => e.Kind == UsageKinds.Feedback)
            .Select(e => (e, f: UsageFeedback.FromEvent(e)))
            .Where(x => x.f is not null)
            .Select(x => new FeedbackRow
            {
                User = x.e.User,
                Local = x.e.Utc.ToLocalTime(),
                Feedback = x.f!,
                HoursSavedPerMonth = HoursSaved(x.f!),
            })
            .OrderByDescending(f => f.Local).ToList();
        r.FeedbackPeople = r.Feedback.Select(f => f.User).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        r.ReportedHoursSavedPerMonth = r.Feedback.Sum(f => f.HoursSavedPerMonth);
        r.FeedbackByCategory = r.Feedback
            .GroupBy(f => string.IsNullOrWhiteSpace(f.Feedback.Category) ? "Uncategorized" : f.Feedback.Category!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new CategoryRow
            {
                Category = g.Key,
                Tasks = g.Count(),
                People = g.Select(f => f.User).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                Unsuccessful = g.Count(f => !f.Feedback.Successful),
                HoursSavedPerMonth = g.Sum(f => f.HoursSavedPerMonth),
            })
            .OrderByDescending(c => c.HoursSavedPerMonth).ToList();

        WriteConclusions(r);
        return r;
    }

    /// <summary>
    /// Hours a month a feedback entry says it saves: (usual − with help) × times a month. A task that did not work, or
    /// was not faster, saves nothing (it is not counted as negative either: it shows in the unsuccessful count).
    /// </summary>
    public static double HoursSaved(UsageFeedback f) =>
        !f.Successful || f.AssistedMinutes >= f.ManualMinutes ? 0 : (f.ManualMinutes - f.AssistedMinutes) * Math.Max(0, f.TimesPerMonth) / 60.0;

    public sealed record Stretch(string User, string Source, string Product, int Session, DateTime Start, TimeSpan Duration);

    /// <summary>
    /// Active time: within one program session, consecutive events closer than <paramref name="idle"/> are one
    /// stretch of work; its length is first to last event plus one minute (the work that led to the first event).
    /// Time a program sits open with nothing happening is not counted.
    /// </summary>
    public static List<Stretch> ActiveTime(IEnumerable<UsageEvent> events, TimeSpan idle)
    {
        var result = new List<Stretch>();
        foreach (var g in events.Where(e => e.Kind != UsageKinds.Feedback && e.Source != "cli")
                     .GroupBy(e => (e.User.ToLowerInvariant(), e.Machine.ToLowerInvariant(), e.Source, e.Session)))
        {
            var list = g.OrderBy(e => e.Utc).ToList();
            string product = ProductLabel(list);
            DateTime start = list[0].Utc, last = list[0].Utc;
            for (int i = 1; i <= list.Count; i++)
            {
                if (i < list.Count && list[i].Utc - last <= idle)
                {
                    last = list[i].Utc;
                    continue;
                }
                result.Add(new Stretch(list[0].User, g.Key.Source, product, g.Key.Session, start.ToLocalTime(), last - start + TimeSpan.FromMinutes(1)));
                if (i < list.Count) start = last = list[i].Utc;
            }
        }
        return result;
    }

    private static string ProductLabel(List<UsageEvent> session)
    {
        var source = session[0].Source;
        if (source == "mcp") return "AI assistant (Nexus tools)";
        if (source == "hub") return "Nexus hub";
        // AutoCAD sessions become "Civil 3D" once its module loads: the last name wins.
        return session.LastOrDefault(e => !string.IsNullOrEmpty(e.Product))?.Product ?? source;
    }

    private static int DistinctUsers(IEnumerable<UsageEvent> events) =>
        events.Select(e => e.User).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    private static List<CountRow> Rows(IEnumerable<UsageEvent> events, Func<UsageEvent, string> key, int top) =>
        events.GroupBy(key).Select(g =>
        {
            var durations = g.Where(e => e.DurationMs is > 0).Select(e => e.DurationMs!.Value).OrderBy(d => d).ToList();
            return new CountRow
            {
                Name = g.Key,
                Count = g.Count(),
                Failed = g.Count(e => e.Outcome is UsageOutcomes.Failed or UsageOutcomes.Partial or UsageOutcomes.Cancelled),
                Users = DistinctUsers(g),
                Items = g.Sum(e => (long)(e.Items ?? 0)),
                MedianMs = durations.Count == 0 ? null : durations[durations.Count / 2],
            };
        }).OrderByDescending(x => x.Count).ThenBy(x => x.Name, StringComparer.Ordinal).Take(top).ToList();

    public static string OriginLabel(string origin) => origin switch
    {
        UsageOrigins.Hub => "Person, through the Nexus hub",
        UsageOrigins.Ai => "AI assistant",
        UsageOrigins.Cli => "Script (nexus CLI)",
        UsageOrigins.User => "Person, in the program",
        _ => "Unknown",
    };

    private static string OperationLabel(string name) => name switch
    {
        "write" => "Write changes to the model",
        "exportPdf" => "PDFs of sheets",
        "createSheets" => "Create or update sheets",
        "select" => "Show in model",
        _ when name.StartsWith("read:", StringComparison.Ordinal) => "Read " + name.Substring(5),
        _ => name,
    };

    private static void WriteConclusions(UsageReport r)
    {
        static string Pct(double x) => x.ToString("P0", System.Globalization.CultureInfo.InvariantCulture);
        static string People(int n) => n == 1 ? "1 person" : $"{n} people";
        if (r.Events == 0)
        {
            r.CannotSay.Add("No usage was recorded in this period.");
            return;
        }
        r.CanSay.Add($"{People(r.ProgramUsers)} used Revit/AutoCAD with Nexus between {r.FromLocal:d MMM yyyy} and {r.ToLocal:d MMM yyyy}, for {r.ActiveHours:0.#} hours of measured active time.");
        if (r.AiToolCalls > 0)
            r.CanSay.Add($"{People(r.AiUsers)} had an AI assistant work in a model or drawing ({r.AiToolCalls:N0} tool calls, {Pct(1 - r.AiToolFailureRate)} succeeded); {r.RepeatAiUsers} did so on several different days.");
        else
            r.CanSay.Add("No AI assistant used the Nexus tools in this period.");
        if (r.Changes > 0)
            r.CanSay.Add($"{r.Undos:N0} undos against {r.Changes:N0} changes ({r.UndoRate.ToString("P1", System.Globalization.CultureInfo.InvariantCulture)}), and {r.Warnings:N0} warnings: a baseline for rework to compare later periods against.");
        if (r.Feedback.Count > 0)
            r.CanSay.Add($"{People(r.FeedbackPeople)} reported {r.Feedback.Count} task{(r.Feedback.Count == 1 ? "" : "s")}; by their own estimates these save about {r.ReportedHoursSavedPerMonth:0.#} hours a month. This is reported, not measured.");

        if (r.EligibleUsers == 0)
            r.CannotSay.Add("Adoption as a percentage: the journals only know people who used Nexus. Give the number of eligible people to get one.");
        if (r.Feedback.Count == 0)
            r.CannotSay.Add("Time saved: nobody has reported a task with its usual and assisted time yet (Nexus hub › ⋯ › Report time saved, or nexus usage feedback).");
        else if (r.FeedbackPeople < Math.Max(3, r.Users / 5))
            r.CannotSay.Add($"Time saved for the whole group: only {r.FeedbackPeople} of {r.Users} people reported tasks, too few to scale up.");
        r.CannotSay.Add("That more activity means more productivity: counts show use, not outcome. Compare the same task's time and rework before and after instead.");
        r.CannotSay.Add("AI use outside Revit/AutoCAD (chat, Excel, PDFs): it is not seen here unless people report it as feedback.");
    }
}

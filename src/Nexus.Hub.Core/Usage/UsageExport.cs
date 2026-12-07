using System.Globalization;
using System.Net;
using System.Text;
using Nexus.Contracts;

namespace Nexus.Hub.Core.Usage;

/// <summary>The report as one self-contained HTML page (no scripts, no web fonts: it opens anywhere, prints, mails).</summary>
public static class UsageReportHtml
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Render(UsageReport r, string? title = null)
    {
        var h = new StringBuilder();
        title ??= "Nexus usage and productivity";
        h.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
         .Append("<title>").Append(E(title)).Append("</title><style>").Append(Css).Append("</style></head><body><main class=\"viz-root\">");
        h.Append("<h1>").Append(E(title)).Append("</h1>");
        h.Append("<p class=\"sub\">").Append(E($"{r.FromLocal:d MMM yyyy} – {r.ToLocal:d MMM yyyy} · {r.Users} people · {r.Events:N0} events · generated {r.GeneratedLocal:d MMM yyyy HH:mm}")).Append("</p>");

        // What can and cannot be said: first, because that is the question.
        h.Append("<section class=\"cols\"><div><h2>What the data supports</h2><ul>");
        foreach (var s in r.CanSay) h.Append("<li>").Append(E(s)).Append("</li>");
        h.Append("</ul></div><div><h2>What it does not (yet)</h2><ul>");
        foreach (var s in r.CannotSay) h.Append("<li>").Append(E(s)).Append("</li>");
        h.Append("</ul></div></section>");

        // ---------------- Adoption
        h.Append("<h2>Adoption <span class=\"tag\">measured</span></h2><div class=\"tiles\">");
        Tile(h, r.ProgramUsers.ToString(Inv), "people working with Nexus");
        Tile(h, r.AiUsers.ToString(Inv), r.AdoptionRate is { } a ? $"used AI in a model ({a.ToString("P0", Inv)} of {r.EligibleUsers})" : "used AI in a model or drawing");
        Tile(h, r.RepeatAiUsers.ToString(Inv), "repeat AI users (several days)");
        Tile(h, r.AiToolCalls.ToString("N0", Inv), "AI tool calls");
        Tile(h, (1 - r.AiToolFailureRate).ToString("P0", Inv), "AI tool calls that worked");
        Tile(h, r.ActiveHours.ToString("0.#", Inv), "active hours in Revit/AutoCAD");
        h.Append("</div>");

        if (r.Months.Count > 0)
        {
            h.Append("<h3>By month</h3>");
            Bars(h, r.Months.Select(m => (m.Month, (double)m.AiToolCalls, $"{m.AiToolCalls:N0} AI tool calls · {m.AiUsers} AI users · {m.ActiveUsers} active users")).ToList(), "AI tool calls a month");
            Table(h, new[] { "Month", "Active people", "AI users", "AI tool calls", "Active hours", "Changes", "Undos" },
                r.Months.Select(m => new[] { m.Month, N(m.ActiveUsers), N(m.AiUsers), N(m.AiToolCalls), m.ActiveHours.ToString("0.#", Inv), N(m.Changes), N(m.Undos) }));
        }
        if (r.Products.Count > 0)
        {
            h.Append("<h3>Programs</h3>");
            Table(h, new[] { "Program", "People", "Sessions", "Active hours" },
                r.Products.Select(p => new[] { p.Name, N(p.Users), N(p.Count), (p.Items / 60.0).ToString("0.#", Inv) }));
        }
        if (r.AiClients.Count > 0)
        {
            h.Append("<h3>AI assistants connected</h3>");
            Table(h, new[] { "Assistant", "People", "Sessions" }, r.AiClients.Select(c => new[] { c.Name, N(c.Users), N(c.Count) }));
        }

        // ---------------- Work
        h.Append("<h2>What the work was <span class=\"tag\">measured</span></h2>");
        if (r.AiTools.Count > 0)
        {
            h.Append("<h3>AI tool calls by tool</h3>");
            Bars(h, r.AiTools.Select(t => (t.Name, (double)t.Count, $"{t.Count:N0} calls · {t.FailureRate.ToString("P0", Inv)} failed · median {Ms(t.MedianMs)}")).ToList(), "calls");
        }
        if (r.OperationsByOrigin.Count > 0)
        {
            h.Append("<h3>Nexus operations in the programs, by who asked</h3>");
            Table(h, new[] { "Asked by", "Operations", "Items touched", "Failed, partial or cancelled" },
                r.OperationsByOrigin.Select(o => new[] { o.Name, N(o.Count), o.Items.ToString("N0", Inv), N(o.Failed) }));
        }
        if (r.Operations.Count > 0)
        {
            h.Append("<h3>Nexus operations</h3>");
            Table(h, new[] { "Operation", "Times", "People", "Items touched", "Failed or partial", "Median time" },
                r.Operations.Select(o => new[] { o.Name, N(o.Count), N(o.Users), o.Items.ToString("N0", Inv), N(o.Failed), Ms(o.MedianMs) }));
        }
        if (r.TopCommands.Count > 0)
        {
            h.Append("<h3>Most used commands</h3>");
            Table(h, new[] { "Command", "Times", "People", "Cancelled or failed", "Median time" },
                r.TopCommands.Select(c => new[] { c.Name, N(c.Count), N(c.Users), N(c.Failed), Ms(c.MedianMs) }));
        }
        if (r.TopChanges.Count > 0)
        {
            h.Append("<h3>Most frequent model changes (Revit)</h3>");
            Table(h, new[] { "Change", "Times", "People", "Elements touched" },
                r.TopChanges.Select(c => new[] { c.Name, N(c.Count), N(c.Users), c.Items.ToString("N0", Inv) }));
        }
        if (r.NexusButtons.Count > 0)
        {
            h.Append("<h3>Nexus buttons and menus</h3>");
            Table(h, new[] { "Button", "Clicks", "People" }, r.NexusButtons.Select(c => new[] { c.Name, N(c.Count), N(c.Users) }));
        }

        // ---------------- Quality
        h.Append("<h2>Rework and errors <span class=\"tag\">measured</span></h2><div class=\"tiles\">");
        Tile(h, r.UndoRate.ToString("P1", Inv), $"undo rate ({r.Undos:N0} of {r.Changes:N0})");
        Tile(h, r.Warnings.ToString("N0", Inv), "warnings");
        Tile(h, r.Errors.ToString("N0", Inv), "errors");
        Tile(h, r.CancelledCommands.ToString("N0", Inv), "cancelled commands");
        Tile(h, r.FailedCommands.ToString("N0", Inv), "failed commands");
        h.Append("</div>");
        if (r.TopUndone.Count > 0)
        {
            h.Append("<h3>Most undone</h3>");
            Table(h, new[] { "What was undone", "Times", "People" }, r.TopUndone.Select(c => new[] { c.Name, N(c.Count), N(c.Users) }));
        }
        if (r.TopWarnings.Count > 0)
        {
            h.Append("<h3>Most frequent warnings</h3>");
            Table(h, new[] { "Warning", "Times", "People", "Elements" }, r.TopWarnings.Select(c => new[] { c.Name, N(c.Count), N(c.Users), c.Items.ToString("N0", Inv) }));
        }
        if (r.TopErrors.Count > 0)
        {
            h.Append("<h3>Errors</h3>");
            Table(h, new[] { "Error", "Times", "People" }, r.TopErrors.Select(c => new[] { c.Name, N(c.Count), N(c.Users) }));
        }
        if (r.FailingAiTools.Count > 0)
        {
            h.Append("<h3>AI tool calls that failed</h3>");
            Table(h, new[] { "Tool", "Failures", "People" }, r.FailingAiTools.Select(c => new[] { c.Name, N(c.Count), N(c.Users) }));
        }
        if (r.SlowestDocumentTasks.Count > 0)
        {
            h.Append("<h3>Waiting on the model</h3>");
            Table(h, new[] { "Task", "Times", "Median time" }, r.SlowestDocumentTasks.Select(c => new[] { c.Name, N(c.Count), Ms(c.MedianMs) }));
        }

        // ---------------- Reported
        h.Append("<h2>Time saved <span class=\"tag rep\">reported by people</span></h2>");
        if (r.Feedback.Count == 0)
            h.Append("<p class=\"note\">Nobody has reported a task yet. In the Nexus hub: ⋯ › Report time saved…; or <code>nexus usage feedback</code>.</p>");
        else
        {
            h.Append("<div class=\"tiles\">");
            Tile(h, r.ReportedHoursSavedPerMonth.ToString("0.#", Inv), "hours a month, by people's own estimates");
            Tile(h, r.Feedback.Count.ToString(Inv), "tasks reported");
            Tile(h, r.FeedbackPeople.ToString(Inv), "people reporting");
            Tile(h, r.Feedback.Count(f => !f.Feedback.Successful).ToString(Inv), "tasks where it did not work");
            h.Append("</div><p class=\"note\">Each entry: (usual minutes − minutes with help, checking included) × times a month. Tasks that did not work, or were not faster, count as zero.</p>");
            Table(h, new[] { "Category", "Tasks", "People", "Did not work", "Hours a month" },
                r.FeedbackByCategory.Select(c => new[] { c.Category, N(c.Tasks), N(c.People), N(c.Unsuccessful), c.HoursSavedPerMonth.ToString("0.#", Inv) }));
            Table(h, new[] { "Date", "Person", "Task", "Helper", "Usual (min)", "With help (min)", "Times a month", "Worked", "Hours a month", "Note" },
                r.Feedback.Select(f => new[]
                {
                    f.Local.ToString("yyyy-MM-dd", Inv), f.User, f.Feedback.Task, f.Feedback.Helper,
                    f.Feedback.ManualMinutes.ToString("0.#", Inv), f.Feedback.AssistedMinutes.ToString("0.#", Inv),
                    f.Feedback.TimesPerMonth.ToString("0.#", Inv), f.Feedback.Successful ? "Yes" : "No",
                    f.HoursSavedPerMonth.ToString("0.#", Inv), f.Feedback.Note ?? "",
                }));
        }

        if (r.People.Count > 0)
        {
            h.Append("<h2>People <span class=\"tag\">measured</span></h2>");
            Table(h, new[] { "Person", "Programs", "Active days", "Active hours", "AI tool calls", "AI days", "Nexus operations", "Changes", "Undo rate", "Warnings" },
                r.People.Select(p => new[]
                {
                    p.User, string.Join(", ", p.Products), N(p.ActiveDays), p.ActiveHours.ToString("0.#", Inv), N(p.AiToolCalls), N(p.AiDays),
                    N(p.Operations), N(p.Changes), p.UndoRate.ToString("P1", Inv), N(p.Warnings),
                }));
        }

        h.Append("<footer>Active time: events in one program session less than the idle gap apart are one stretch of work, plus one minute each; ")
         .Append("time a program sits open unused is not counted. Undo rate: undos ÷ changes (Revit transactions, completed AutoCAD commands). ")
         .Append("Nothing in the model (values, geometry, file contents) is recorded.</footer>");
        h.Append("</main></body></html>");
        return h.ToString();
    }

    private static void Tile(StringBuilder h, string value, string label) =>
        h.Append("<div class=\"tile\"><div class=\"v\">").Append(E(value)).Append("</div><div class=\"l\">").Append(E(label)).Append("</div></div>");

    /// <summary>Horizontal bars, one hue (one measure): label, bar, value; the tooltip has the detail.</summary>
    private static void Bars(StringBuilder h, List<(string Label, double Value, string Tip)> rows, string measure)
    {
        double max = rows.Count == 0 ? 0 : rows.Max(r => r.Value);
        h.Append("<div class=\"bars\" role=\"list\" aria-label=\"").Append(E(measure)).Append("\">");
        foreach (var (label, value, tip) in rows)
        {
            double pct = max <= 0 ? 0 : value / max * 100;
            h.Append("<div class=\"bar\" role=\"listitem\" title=\"").Append(E(tip)).Append("\"><span class=\"bl\">").Append(E(label))
             .Append("</span><span class=\"track\"><span class=\"fill\" style=\"width:").Append(pct.ToString("0.#", Inv)).Append(pct > 0 ? "%;min-width:2px" : "%")
             .Append("\"></span></span><span class=\"bv\">")
             .Append(E(value.ToString("N0", Inv))).Append("</span></div>");
        }
        h.Append("</div>");
    }

    private static void Table(StringBuilder h, string[] headers, IEnumerable<string[]> rows)
    {
        h.Append("<table><thead><tr>");
        foreach (var c in headers) h.Append("<th>").Append(E(c)).Append("</th>");
        h.Append("</tr></thead><tbody>");
        foreach (var row in rows)
        {
            h.Append("<tr>");
            foreach (var c in row) h.Append("<td>").Append(E(c)).Append("</td>");
            h.Append("</tr>");
        }
        h.Append("</tbody></table>");
    }

    private static string N(int n) => n.ToString("N0", Inv);
    private static string Ms(long? ms) => ms is not { } m ? "" : m < 1000 ? $"{m} ms" : m < 60_000 ? $"{m / 1000.0:0.#} s" : $"{m / 60_000.0:0.#} min";
    private static string E(string s) => WebUtility.HtmlEncode(s);

    private const string Css = """
        .viz-root{color-scheme:light;--surface-1:#fff;--surface-2:#f5f5f4;--text-primary:#191919;--text-secondary:#666;--grid:#e3e3e3;--series-1:#257de0;--accent-rep:#8a5a00;
          font:14px/1.45 "Segoe UI",system-ui,sans-serif;color:var(--text-primary);background:var(--surface-1);max-width:1100px;margin:0 auto;padding:24px}
        @media (prefers-color-scheme:dark){.viz-root{color-scheme:dark;--surface-1:#191919;--surface-2:#242424;--text-primary:#efefef;--text-secondary:#9c9c9c;--grid:#333;--series-1:#338ced;--accent-rep:#e0b25a}
          body{background:#191919}}
        h1{font-size:24px;margin:0 0 4px}h2{font-size:18px;margin:32px 0 8px;border-bottom:1px solid var(--grid);padding-bottom:4px}h3{font-size:14px;margin:20px 0 6px}
        .sub,.note,footer{color:var(--text-secondary)}footer{margin-top:32px;font-size:12px}
        .tag{font-size:11px;font-weight:600;text-transform:uppercase;letter-spacing:.04em;color:var(--text-secondary);border:1px solid var(--grid);border-radius:4px;padding:1px 6px;vertical-align:middle}
        .tag.rep{color:var(--accent-rep);border-color:var(--accent-rep)}
        .cols{display:grid;grid-template-columns:1fr 1fr;gap:24px}.cols ul{padding-left:18px;margin:0}.cols li{margin:4px 0}
        @media (max-width:760px){.cols{grid-template-columns:1fr}}
        .tiles{display:flex;flex-wrap:wrap;gap:12px}.tile{background:var(--surface-2);border-radius:8px;padding:12px 16px;min-width:140px}
        .tile .v{font-size:26px;font-weight:600}.tile .l{color:var(--text-secondary);font-size:12px}
        table{border-collapse:collapse;width:100%;margin:6px 0 12px;font-size:13px}th,td{text-align:left;padding:5px 8px;border-bottom:1px solid var(--grid);vertical-align:top}
        th{color:var(--text-secondary);font-weight:600}tbody tr:hover{background:var(--surface-2)}
        .bars{margin:6px 0 12px}.bar{display:grid;grid-template-columns:minmax(120px,240px) 1fr 70px;gap:8px;align-items:center;padding:3px 0}
        .bar:hover{background:var(--surface-2)}.bl{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.bv{text-align:right;font-variant-numeric:tabular-nums}
        .track{height:12px}.fill{display:block;height:12px;background:var(--series-1);border-radius:0 4px 4px 0}
        code{background:var(--surface-2);padding:1px 4px;border-radius:3px}
        @media print{.viz-root{max-width:none}}
        """;
}

/// <summary>The raw events as CSV (one row per event), for Excel or Power BI.</summary>
public static class UsageCsv
{
    public static readonly string[] Columns =
    {
        "LocalTime", "Date", "User", "Machine", "Source", "Product", "Version", "Session", "Kind", "Name", "Origin", "Outcome",
        "Document", "DurationMs", "Items", "Failed", "Error", "Data",
    };

    public static void Write(IEnumerable<UsageEvent> events, string path)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(true));
        w.WriteLine(string.Join(",", Columns));
        foreach (var e in events.OrderBy(e => e.Utc))
        {
            var local = e.Utc.ToLocalTime();
            var cells = new[]
            {
                local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                e.User, e.Machine, e.Source, e.Product ?? "", e.Version ?? "", e.Session.ToString(CultureInfo.InvariantCulture),
                e.Kind, e.Name, e.Origin, e.Outcome, e.Document ?? "",
                e.DurationMs?.ToString(CultureInfo.InvariantCulture) ?? "", e.Items?.ToString(CultureInfo.InvariantCulture) ?? "",
                e.Failed?.ToString(CultureInfo.InvariantCulture) ?? "", e.Error ?? "",
                e.Data is null ? "" : string.Join("; ", e.Data.Where(kv => kv.Value.Length > 0).Select(kv => kv.Key + "=" + kv.Value)),
            };
            w.WriteLine(string.Join(",", cells.Select(Quote)));
        }
    }

    private static string Quote(string s)
    {
        // A leading = + - @ would be read as a formula by Excel.
        if (s.Length > 0 && "=+-@".IndexOf(s[0]) >= 0) s = "'" + s;
        return s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }
}

/// <summary>
/// Copies this person's journal files to the team folder (<see cref="UsageSettings.ShareFolder"/>), into a subfolder
/// per person and computer, so a team's usage can be reported together. Only files that are new or have grown are
/// copied; nothing is ever deleted there.
/// </summary>
public static class UsageShare
{
    public static string PersonFolder(string shareFolder) =>
        Path.Combine(shareFolder, Sanitize($"{Environment.UserName}@{Environment.MachineName}"));

    public static int Sync(string localDir, string shareFolder)
    {
        if (string.IsNullOrWhiteSpace(shareFolder)) return 0;
        string target = PersonFolder(shareFolder);
        int copied = 0;
        foreach (var file in UsageFiles.JournalFiles(localDir))
        {
            string relative = Path.GetRelativePath(localDir, file);
            string dest = Path.Combine(target, relative);
            var src = new FileInfo(file);
            var dst = new FileInfo(dest);
            if (dst.Exists && dst.Length >= src.Length) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            // Read shared: the program may be appending to today's file.
            using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var output = new FileStream(dest + ".part", FileMode.Create, FileAccess.Write))
                input.CopyTo(output);
            File.Move(dest + ".part", dest, overwrite: true);
            copied++;
        }
        return copied;
    }

    private static string Sanitize(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
}

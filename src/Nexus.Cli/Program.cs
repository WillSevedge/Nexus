using System.Text.Json;
using Nexus.Contracts;
using Nexus.Hub.Core;
using Nexus.Hub.Core.Usage;

const string Usage = """
    nexus agents
        List running agents (hosts).
    nexus docs <pid>
        List open documents in the host with that process id.
    nexus readers <pid>
        List the readers an agent offers.
    nexus read <pid> <readerId> [--doc <documentId>|active] [--opt name=value]... [--json out.json] [--csv out.csv] [--long out.csv]
        Run a reader and print a summary (or write the results to files).

    Usage and productivity tracking (see README):
    nexus usage report [--from yyyy-mm-dd] [--to yyyy-mm-dd] [--team | --folder <dir>] [--user <name>]...
                       [--eligible <people>] [--html out.html] [--csv events.csv]
        Sum up the usage journals (this computer's, or the team folder's) and print the headline numbers.
    nexus usage feedback "<task>" --manual <minutes> --assisted <minutes> --per-month <times>
                       [--helper AI|Nexus] [--category <name>] [--failed] [--note <text>]
        Report one task: how long it takes the usual way and with help (checking included), and how often.
    nexus usage sync
        Copy this computer's journals to the team folder (usage-settings.json › shareFolder).
    nexus usage settings
        Show where the journals and settings are, and what is recorded.
    """;

try
{
    return await RunAsync(args);
}
catch (AgentRequestException ex)
{
    Console.Error.WriteLine($"Agent error {ex.Code}: {ex.Message}");
    if (ex.Error.Detail is not null) Console.Error.WriteLine(ex.Error.Detail);
    return 2;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Error: " + ex.Message);
    return 1;
}

static async Task<int> RunAsync(string[] args)
{
    if (args.Length == 0) { Console.WriteLine(Usage); return 1; }
    AgentClient.ClientName = "cli";

    switch (args[0].ToLowerInvariant())
    {
        case "agents":
            var agents = AgentDiscovery.Discover();
            if (agents.Count == 0) Console.WriteLine("No agents found. Is Revit/AutoCAD running with the Nexus add-in loaded?");
            foreach (var a in agents)
                Console.WriteLine($"{a.Host.ProcessId,7}  {a.Host.Product} {a.Host.Version}  modules=[{string.Join(",", a.Host.Modules)}]  {a.PipeName}");
            return 0;

        case "docs":
        {
            await using var c = await ConnectAsync(args);
            foreach (var d in await c.ListDocumentsAsync())
                Console.WriteLine($"{d.Id}  {(d.IsActive ? "*" : " ")} {d.Title}  {d.Path}  {string.Join(" ", d.Extra.Select(kv => kv.Key + "=" + kv.Value))}");
            return 0;
        }

        case "readers":
        {
            await using var c = await ConnectAsync(args);
            foreach (var r in await c.ListReadersAsync())
            {
                Console.WriteLine($"{r.Id,-22} {r.DisplayName}{(r.IsImplemented ? "" : "  [placeholder]")}");
                foreach (var o in r.Options)
                    Console.WriteLine($"{"",24}--opt {o.Name}=<{o.Type}> (default {o.Default})  {o.DisplayName}");
            }
            return 0;
        }

        case "read":
        {
            if (args.Length < 3) { Console.WriteLine(Usage); return 1; }
            await using var c = await ConnectAsync(args);
            var request = new ReadRequest { ReaderId = args[2], DocumentId = Arg(args, "--doc") ?? "active" };
            for (int i = 3; i < args.Length - 1; i++)
            {
                if (args[i] != "--opt") continue;
                var kv = args[i + 1].Split('=', 2);
                if (kv.Length == 2) request.Options[kv[0]] = kv[1];
            }

            var hello = await c.HelloAsync();
            var result = await c.ReadAsync(request);
            var source = new ResultSource { Host = hello.Host, DocumentTitle = result.DocumentTitle, Result = result };
            var table = ResultTable.Build(new[] { source });

            Console.WriteLine($"{result.ReaderId} on '{result.DocumentTitle}': {result.Items.Count} top-level items, {table.Rows.Count} rows, {table.Columns.Count} columns, {result.ElapsedMs} ms{(result.Truncated ? " (truncated)" : "")}");
            foreach (var w in result.Warnings) Console.WriteLine("  warning: " + w);
            foreach (var row in table.Rows.Take(25))
                Console.WriteLine($"  {new string(' ', row.Depth * 2)}{row.ItemType}: {row.Item}  ({row.Values.Count} properties)");
            if (table.Rows.Count > 25) Console.WriteLine($"  ... {table.Rows.Count - 25} more");

            if (Arg(args, "--json") is { } json) { Exporters.WriteJson(new[] { source }, json); Console.WriteLine("Wrote " + json); }
            if (Arg(args, "--csv") is { } csv) { Exporters.WriteWideCsv(table, null, csv); Console.WriteLine("Wrote " + csv); }
            if (Arg(args, "--long") is { } lng) { Exporters.WriteLongCsv(table, null, lng); Console.WriteLine("Wrote " + lng); }
            return 0;
        }

        case "usage":
            return UsageCommand(args);

        default:
            Console.WriteLine(Usage);
            return 1;
    }
}

static int UsageCommand(string[] args)
{
    var settings = UsageSettings.Load();
    string sub = args.Length > 1 ? args[1].ToLowerInvariant() : "report";
    switch (sub)
    {
        case "report":
        {
            string folder = Arg(args, "--folder")
                ?? (args.Contains("--team") ? settings.ShareFolder ?? throw new ArgumentException("No team folder: set shareFolder in " + UsageSettings.FilePath) : UsageFiles.Directory);
            var options = new UsageReportOptions
            {
                FromLocal = Date(Arg(args, "--from")),
                ToLocal = Date(Arg(args, "--to")),
                Idle = TimeSpan.FromMinutes(Math.Max(1, settings.IdleMinutes)),
                EligibleUsers = int.TryParse(Arg(args, "--eligible"), out int eligible) ? eligible : 0,
            };
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == "--user") options.Users.Add(args[i + 1]);
            var events = UsageFiles.Read(UsageFiles.JournalFiles(folder, options.FromLocal, options.ToLocal)).ToList();
            var report = UsageReport.Build(events, options);
            Console.WriteLine($"Usage {report.FromLocal:yyyy-MM-dd} to {report.ToLocal:yyyy-MM-dd} ({folder}): {report.Events:N0} events");
            Console.WriteLine($"  People: {report.Users}   AI users: {report.AiUsers} (repeat: {report.RepeatAiUsers})   AI tool calls: {report.AiToolCalls:N0} ({report.AiToolFailureRate:P0} failed)");
            Console.WriteLine($"  Active hours: {report.ActiveHours:0.#} in programs, {report.AiHours:0.#} with an AI assistant working");
            Console.WriteLine($"  Changes: {report.Changes:N0}   Undos: {report.Undos:N0} ({report.UndoRate:P1})   Warnings: {report.Warnings:N0}   Errors: {report.Errors:N0}");
            Console.WriteLine($"  Reported time saved: {report.ReportedHoursSavedPerMonth:0.#} h/month from {report.Feedback.Count} tasks by {report.FeedbackPeople} people");
            foreach (var line in report.CanSay) Console.WriteLine("  + " + line);
            foreach (var line in report.CannotSay) Console.WriteLine("  - " + line);
            if (Arg(args, "--html") is { } html)
            {
                File.WriteAllText(html, UsageReportHtml.Render(report));
                Console.WriteLine("Wrote " + html);
            }
            if (Arg(args, "--csv") is { } csv)
            {
                UsageCsv.Write(events.Where(e => options.Users.Count == 0 || options.Users.Contains(e.User)), csv);
                Console.WriteLine("Wrote " + csv);
            }
            return 0;
        }

        case "feedback":
        {
            if (args.Length < 3 || args[2].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("Give the task in quotes: nexus usage feedback \"Check instrument list against P&IDs\" --manual 120 --assisted 30 --per-month 4");
            double Num(string name) => double.TryParse(Arg(args, name), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && d >= 0
                ? d : throw new ArgumentException($"{name} needs a number.");
            var feedback = new UsageFeedback
            {
                Task = args[2],
                ManualMinutes = Num("--manual"),
                AssistedMinutes = Num("--assisted"),
                TimesPerMonth = Num("--per-month"),
                Helper = Arg(args, "--helper") ?? "AI",
                Category = Arg(args, "--category"),
                Note = Arg(args, "--note"),
                Successful = !args.Contains("--failed"),
            };
            using (var journal = new UsageJournal("cli", "nexus CLI", settings: settings, flushEvery: TimeSpan.Zero))
            {
                if (!journal.Enabled) { Console.WriteLine("Usage tracking is off (" + UsageSettings.FilePath + ")."); return 1; }
                journal.Record(feedback.ToEvent());
            }
            Console.WriteLine($"Recorded. By your numbers this saves about {UsageReport.HoursSaved(feedback):0.#} hours a month.");
            return 0;
        }

        case "sync":
        {
            if (string.IsNullOrWhiteSpace(settings.ShareFolder)) { Console.WriteLine("No team folder: set shareFolder in " + UsageSettings.FilePath); return 1; }
            int n = UsageShare.Sync(UsageFiles.Directory, settings.ShareFolder!);
            Console.WriteLine($"Copied {n} file(s) to {UsageShare.PersonFolder(settings.ShareFolder!)}");
            return 0;
        }

        case "settings":
            Console.WriteLine($"Settings: {UsageSettings.FilePath}{(File.Exists(UsageSettings.FilePath) ? "" : " (not created: defaults)")}");
            Console.WriteLine($"Journals: {UsageFiles.Directory}");
            Console.WriteLine(JsonSerializer.Serialize(settings, Json.Indented));
            return 0;

        default:
            Console.WriteLine(Usage);
            return 1;
    }
}

static DateTime? Date(string? s) =>
    s is null ? null : DateTime.TryParseExact(s, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)
        ? d : throw new ArgumentException($"'{s}' is not a date (yyyy-mm-dd).");

static async Task<AgentClient> ConnectAsync(string[] args)
{
    if (args.Length < 2 || !int.TryParse(args[1], out int pid))
        throw new ArgumentException("Give the host process id (see 'nexus agents').");
    var reg = AgentDiscovery.Discover().FirstOrDefault(a => a.Host.ProcessId == pid)
              ?? throw new ArgumentException($"No agent with pid {pid}.");
    var client = await AgentClient.ConnectAsync(reg.PipeName);
    var hello = await client.HelloAsync();
    if (hello.ProtocolVersion != Protocol.Version)
        Console.Error.WriteLine($"Warning: agent protocol {hello.ProtocolVersion}, hub protocol {Protocol.Version}.");
    return client;
}

static string? Arg(string[] args, string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

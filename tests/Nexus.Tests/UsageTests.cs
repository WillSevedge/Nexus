using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Nexus.Agent;
using Nexus.Contracts;
using Nexus.Hub.Core;
using Nexus.Hub.Core.Usage;
using Nexus.Mcp;

namespace Nexus.Tests;

public sealed class UsageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-usage-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* ignored */ }
    }

    private UsageJournal Journal(string source = "revit", UsageSettings? settings = null) =>
        new(source, "Revit", "2026", settings ?? new UsageSettings(), _dir, flushEvery: TimeSpan.Zero);

    private List<UsageEvent> ReadAll() => UsageFiles.Read(UsageFiles.JournalFiles(_dir)).ToList();

    private static UsageEvent E(string kind, string name, DateTime utc, string user = "ann", string source = "revit", int session = 1,
        string outcome = UsageOutcomes.Ok, string origin = UsageOrigins.User) =>
        new() { Utc = utc, User = user, Machine = "PC1", Source = source, Session = session, Kind = kind, Name = name, Outcome = outcome, Origin = origin, Product = source == "revit" ? "Revit" : null };

    // ------------------------------------------------------------------ journal

    [Fact]
    public void Journal_writes_one_line_per_event_and_reads_them_back()
    {
        using (var j = Journal())
        {
            j.Record(UsageKinds.Transaction, "Wall", document: "Tower.rvt", items: 3);
            j.Record(UsageKinds.Undo, "Wall", document: "Tower.rvt");
        }
        var events = ReadAll();
        Assert.Equal(2, events.Count);
        Assert.All(events, e =>
        {
            Assert.Equal(Environment.UserName, e.User);
            Assert.Equal("revit", e.Source);
            Assert.Equal("Revit", e.Product);
            Assert.Equal(Environment.ProcessId, e.Session);
            Assert.Equal("Tower.rvt", e.Document);
        });
        var file = Assert.Single(UsageFiles.JournalFiles(_dir));
        Assert.Matches(@"\d{4}-\d{2}-\d{2}\.revit-\d+\.jsonl$", file);
    }

    [Fact]
    public void Document_names_are_hashed_when_asked_and_nothing_is_written_when_off()
    {
        using (var j = Journal(settings: new UsageSettings { IncludeDocumentNames = false }))
            j.Record(UsageKinds.Document, "open", document: "Client Secret Tower.rvt");
        var e = Assert.Single(ReadAll());
        Assert.StartsWith("doc-", e.Document);
        Assert.DoesNotContain("Secret", e.Document);
        Assert.Equal(UsageFiles.HashName("client secret tower.rvt "), e.Document); // stable: groups by document

        Directory.Delete(_dir, true);
        using (var j = Journal(settings: new UsageSettings { Enabled = false }))
        {
            Assert.False(j.Enabled);
            j.Record(UsageKinds.Document, "open");
        }
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public void A_half_written_line_is_skipped()
    {
        using (var j = Journal()) j.Record(UsageKinds.Command, "Align");
        var file = UsageFiles.JournalFiles(_dir).Single();
        File.AppendAllText(file, "{\"kind\":\"comm");
        Assert.Single(ReadAll());
    }

    [Fact]
    public void Feedback_round_trips_through_an_event()
    {
        var f = new UsageFeedback { Task = "Instrument list vs P&IDs", ManualMinutes = 120, AssistedMinutes = 30, TimesPerMonth = 4, Category = "List comparisons", Note = "checked 10%" };
        var back = UsageFeedback.FromEvent(f.ToEvent())!;
        Assert.Equal(f.Task, back.Task);
        Assert.Equal(120, back.ManualMinutes);
        Assert.Equal(30, back.AssistedMinutes);
        Assert.Equal(4, back.TimesPerMonth);
        Assert.Equal("List comparisons", back.Category);
        Assert.True(back.Successful);
        Assert.Equal(6, UsageReport.HoursSaved(back)); // (120 - 30) × 4 / 60

        Assert.Equal(0, UsageReport.HoursSaved(new UsageFeedback { ManualMinutes = 60, AssistedMinutes = 10, TimesPerMonth = 2, Successful = false }));
        Assert.Equal(0, UsageReport.HoursSaved(new UsageFeedback { ManualMinutes = 10, AssistedMinutes = 30, TimesPerMonth = 2 }));
    }

    [Fact]
    public void Old_files_are_pruned_and_other_files_are_left_alone()
    {
        var old = UsageFiles.FileFor(_dir, DateTime.Now.AddDays(-40), "revit", 1);
        var recent = UsageFiles.FileFor(_dir, DateTime.Now, "revit", 1);
        var other = Path.Combine(_dir, "notes.jsonl");
        foreach (var f in new[] { old, recent, other })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f, "");
        }
        Assert.Equal(1, UsageFiles.Prune(_dir, 30));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(other));
    }

    // ------------------------------------------------------------------ report

    [Fact]
    public void Active_time_counts_stretches_and_not_idle_gaps()
    {
        var t = new DateTime(2026, 12, 1, 14, 0, 0, DateTimeKind.Utc);
        var events = new[]
        {
            E(UsageKinds.Transaction, "Wall", t),
            E(UsageKinds.Transaction, "Wall", t.AddMinutes(2)),
            E(UsageKinds.Transaction, "Door", t.AddMinutes(4)),           // stretch 1: 4 min + 1
            E(UsageKinds.Transaction, "Door", t.AddMinutes(60)),          // after an hour away: stretch 2: 0 + 1
            E(UsageKinds.Transaction, "Wall", t.AddMinutes(1), session: 2), // another Revit session: its own stretch
        };
        var stretches = UsageReport.ActiveTime(events, TimeSpan.FromMinutes(5));
        Assert.Equal(3, stretches.Count);
        Assert.Equal(7, stretches.Sum(s => s.Duration.TotalMinutes));
    }

    [Fact]
    public void Report_separates_adoption_quality_and_reported_savings()
    {
        var t = new DateTime(2026, 11, 3, 15, 0, 0, DateTimeKind.Utc);
        var events = new List<UsageEvent>();
        // ann: Revit work with one undo and a warning, AI on three days
        for (int i = 0; i < 9; i++) events.Add(E(UsageKinds.Transaction, "Wall", t.AddMinutes(i)));
        events.Add(E(UsageKinds.Undo, "Wall", t.AddMinutes(10)));
        events.Add(E(UsageKinds.Warning, "Highlighted walls overlap", t.AddMinutes(10)));
        for (int d = 0; d < 3; d++)
            events.Add(E(UsageKinds.AiTool, "autocad_query_entities", t.AddDays(d), source: "mcp", session: 9, origin: UsageOrigins.Ai));
        events.Add(E(UsageKinds.AiTool, "autocad_create_entities", t.AddDays(2).AddMinutes(1), source: "mcp", session: 9, outcome: UsageOutcomes.Failed, origin: UsageOrigins.Ai));
        // bob: AutoCAD commands, one cancelled; an operation from the hub; feedback
        events.Add(E(UsageKinds.Command, "LINE", t, user: "bob", source: "autocad"));
        events.Add(E(UsageKinds.Command, "TRIM", t.AddMinutes(1), user: "bob", source: "autocad", outcome: UsageOutcomes.Cancelled));
        events.Add(new UsageEvent { Utc = t, User = "bob", Machine = "PC2", Source = "autocad", Session = 5, Kind = UsageKinds.Operation, Name = "write", Origin = UsageOrigins.Hub, Items = 40, Failed = 2, Outcome = UsageOutcomes.Partial });
        var fb = new UsageFeedback { Task = "PDF extraction", ManualMinutes = 90, AssistedMinutes = 30, TimesPerMonth = 2, Category = "PDF extraction and documents" }.ToEvent();
        fb.User = "bob";
        fb.Utc = t;
        events.Add(fb);
        events.Add(E(UsageKinds.Transaction, "Wall", t.AddMonths(-3), user: "zed")); // outside the period

        var r = UsageReport.Build(events, new UsageReportOptions { FromLocal = new DateTime(2026, 11, 1), ToLocal = new DateTime(2026, 11, 30), EligibleUsers = 10 });

        Assert.Equal(2, r.Users);
        Assert.Equal(1, r.AiUsers);
        Assert.Equal(1, r.RepeatAiUsers);
        Assert.Equal(0.1, r.AdoptionRate);
        Assert.Equal(4, r.AiToolCalls);
        Assert.Equal(0.25, r.AiToolFailureRate);
        Assert.Equal(10, r.Changes);   // 9 Revit transactions + 1 completed AutoCAD command
        Assert.Equal(1, r.Undos);
        Assert.Equal(1, r.Warnings);
        Assert.Equal(1, r.CancelledCommands);
        Assert.Equal(2, r.ReportedHoursSavedPerMonth);
        Assert.Equal("PDF extraction and documents", Assert.Single(r.FeedbackByCategory).Category);
        var byOrigin = Assert.Single(r.OperationsByOrigin);
        Assert.Equal(40, byOrigin.Items);
        Assert.Equal(1, byOrigin.Failed);
        Assert.Contains(r.CanSay, s => s.Contains("reported, not measured"));
        Assert.Contains(r.CannotSay, s => s.Contains("too few to scale up"));

        string html = UsageReportHtml.Render(r);
        Assert.Contains("reported by people", html);
        Assert.Contains("autocad_query_entities", html);
        Assert.DoesNotContain("<script", html);
    }

    [Fact]
    public void Empty_report_says_nothing_was_recorded()
    {
        var r = UsageReport.Build(Array.Empty<UsageEvent>());
        Assert.Equal(0, r.Users);
        Assert.Contains("No usage was recorded in this period.", r.CannotSay);
        Assert.Contains("<h1>", UsageReportHtml.Render(r));
    }

    [Fact]
    public void Csv_quotes_and_defuses_formulas()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".csv");
        try
        {
            UsageCsv.Write(new[] { E(UsageKinds.Command, "=HYPERLINK(\"x\")", DateTime.UtcNow), E(UsageKinds.Warning, "a, b", DateTime.UtcNow) }, path);
            var lines = File.ReadAllLines(path);
            Assert.Equal(3, lines.Length);
            Assert.Contains("\"'=HYPERLINK(\"\"x\"\")\"", lines[1]);
            Assert.Contains("\"a, b\"", lines[2]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Team_sync_copies_new_and_grown_files_only()
    {
        string share = Path.Combine(_dir, "share"), local = Path.Combine(_dir, "local");
        var file = UsageFiles.FileFor(local, DateTime.Now, "revit", 1);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{}\n");
        Assert.Equal(1, UsageShare.Sync(local, share));
        Assert.Equal(0, UsageShare.Sync(local, share));
        File.AppendAllText(file, "{}\n");
        Assert.Equal(1, UsageShare.Sync(local, share));
        var copied = Assert.Single(UsageFiles.JournalFiles(share));
        Assert.StartsWith(UsageShare.PersonFolder(share), copied);
        Assert.Equal(File.ReadAllText(file), File.ReadAllText(copied));
    }

    // ------------------------------------------------------------------ recording in the agent and the MCP server

    [Fact]
    public async Task Agent_records_operations_with_who_asked_and_skips_housekeeping()
    {
        var log = new AgentLog("test");
        using var host = new FakeHost(log);
        var readers = new ReaderRegistry<FakeDoc>();
        readers.Register(new FakeSheetsReader());
        var info = HostInfoFactory.Create("Fake", "FakeCAD", "2026", "test", log);
        info.HostKind = "Fake" + Guid.NewGuid().ToString("N")[..8];
        using var journal = Journal("fake");
        using var server = new AgentServer<FakeDoc>(info, host.Queue, new FakeDocs(), readers, log,
            new AgentServerOptions { WriteRegistration = false, Usage = journal }, writer: new FakeWriter());
        server.Start();

        // The hub's client says who it is.
        await using (var client = await AgentClient.ConnectAsync(server.PipeName, TimeSpan.FromSeconds(5)))
        {
            await client.HelloAsync();
            await client.ListDocumentsAsync();
            await client.ReadAsync(new ReadRequest { ReaderId = "fake.sheets", DocumentId = "d1" });
            await client.WriteAsync(new WriteRequest
            {
                DocumentId = "d1",
                Changes = { new PropertyChange { OwnerId = "s1", PropertyName = "Number", Value = "A-1" }, new PropertyChange { OwnerId = "s2", PropertyName = "Number", Value = "bad" } },
            });
            await Assert.ThrowsAsync<AgentRequestException>(() => client.ReadAsync(new ReadRequest { ReaderId = "missing" }));
        }

        // An AI assistant (the MCP server) sends "mcp".
        using (var pipe = new NamedPipeClientStream(".", server.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await pipe.ConnectAsync(5000);
            var request = Envelope.Request(MessageTypes.Read, new ReadRequest { ReaderId = "fake.sheets", DocumentId = "d2" });
            request.Client = "mcp";
            await Frames.WriteAsync(pipe, request, CancellationToken.None);
            Assert.Equal(MessageTypes.Result, (await Frames.ReadAsync(pipe, CancellationToken.None))!.Type);
        }
        journal.Flush();

        var events = ReadAll();
        Assert.All(events, e => Assert.Equal(UsageKinds.Operation, e.Kind));
        Assert.Equal(4, events.Count); // hello and listDocuments are not usage
        var write = Assert.Single(events, e => e.Name == "write");
        Assert.Equal(UsageOrigins.Hub, write.Origin);
        Assert.Equal(UsageOutcomes.Partial, write.Outcome);
        Assert.Equal(1, write.Items);
        Assert.Equal(1, write.Failed);
        var failed = Assert.Single(events, e => e.Outcome == UsageOutcomes.Failed);
        Assert.StartsWith(ErrorCodes.ReaderNotFound, failed.Error);
        var ai = Assert.Single(events, e => e.Origin == UsageOrigins.Ai);
        Assert.Equal("read:fake.sheets", ai.Name);
        Assert.True(ai.Items > 0);
        Assert.NotNull(ai.DurationMs);
    }

    [Fact]
    public async Task Mcp_server_records_each_ai_tool_call_and_the_assistant()
    {
        string input = string.Join("\n", new[]
        {
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"clientInfo\":{\"name\":\"claude-ai\",\"version\":\"1\"}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"nexus_status\",\"arguments\":{}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"autocad_query_entities\",\"arguments\":{\"document\":\"Site\"}}}",
        }) + "\n";
        using var journal = Journal("mcp");
        var mcp = new McpServer(new NoAgents(), new MemoryStream(Encoding.UTF8.GetBytes(input)), new MemoryStream(), cacheFile: null) { Usage = journal };
        await mcp.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        journal.Flush();

        var events = ReadAll();
        var start = Assert.Single(events, e => e.Kind == UsageKinds.Session);
        Assert.Equal("claude-ai", start.Data!["client"]);
        var calls = events.Where(e => e.Kind == UsageKinds.AiTool).OrderBy(e => e.Name).ToList();
        Assert.Equal(new[] { "autocad_query_entities", "nexus_status" }, calls.Select(c => c.Name));
        Assert.Equal(UsageOutcomes.Failed, calls[0].Outcome);   // AutoCAD is not running
        Assert.Contains("not running", calls[0].Error);
        Assert.Equal("Site", calls[0].Document);
        Assert.Equal(UsageOutcomes.Ok, calls[1].Outcome);
        Assert.All(calls, c => Assert.Equal(UsageOrigins.Ai, c.Origin));
    }

    private sealed class NoAgents : IAgentSource
    {
        public IReadOnlyList<AgentRegistration> Discover() => Array.Empty<AgentRegistration>();
        public Task<AgentClient> ConnectAsync(AgentRegistration agent, CancellationToken ct) => throw new InvalidOperationException();
    }

    [Fact]
    public void Client_names_map_to_origins()
    {
        Assert.Equal(UsageOrigins.Ai, UsageOrigins.FromClient("mcp"));
        Assert.Equal(UsageOrigins.Hub, UsageOrigins.FromClient("HUB"));
        Assert.Equal(UsageOrigins.Cli, UsageOrigins.FromClient("cli"));
        Assert.Equal(UsageOrigins.Unknown, UsageOrigins.FromClient(null));
    }
}

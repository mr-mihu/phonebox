using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;
using ZstdSharp;

namespace PhoneBox.Agent.Tests;

/// <summary>
/// The DSH session reader: the phone shows a DSH row from the session log, which is a zstd stream of JSON lines (a
/// header, then one event per line). The tests build that file themselves, so nothing depends on a real DSH install.
/// </summary>
public sealed class DshSessionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dsh-sessions-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string WriteSession(string id, string cwd, long createdAt, params string[] events)
    {
        var dir = Path.Combine(_root, "--F-work-demo--", "session-" + id);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "session.v4.jsonl.zstd");
        var header = JsonSerializer.Serialize(new
        {
            type = "session", version = 4, id = "session-" + id, createdAt, cwd, isSeeded = false, agentPreset = "standard",
        });
        var text = string.Join("\n", new[] { header }.Concat(events)) + "\n";
        using var compressor = new Compressor();
        File.WriteAllBytes(path, compressor.Wrap(Encoding.UTF8.GetBytes(text)).ToArray());
        return path;
    }

    private IReadOnlyList<AgentSession> Read(bool titles = false) =>
        new SessionMonitor(NullLogger<SessionMonitor>.Instance).ReadDsh(_root, titles: titles).ToList();

    private static string Event(string type, long seq, long time, string data) =>
        $$"""{"type":"{{type}}","seq":{{seq}},"time":{{time}},"data":{{data}}}""";

    [Fact]
    public void ReadsTheHeaderAndWhatTheTurnSaid()
    {
        WriteSession("a1b2c3d4-0000-0000-0000-000000000001", "/work/demo", 1_700_000_000_000,
            Event("session/title", 1, 1_700_000_001_000, """{"title":"fix the build","messageSeqs":[1],"source":{"kind":"fallback"}}"""),
            Event("request/header", 2, 1_700_000_001_100,
                """{"header":{"config":{"provider":"deepseek-official","model":"deepseek-flash","maxTokens":256000,"reasoningEffort":"high"}}}"""),
            // the context size comes from request/context; maxTokens is only the output cap
            Event("request/context", 3, 1_700_000_001_120, """{"provider":"deepseek-official","model":"deepseek-flash","contextWindow":256000}"""),
            Event("turn/start", 3, 1_700_000_002_000, "{}"),
            Event("tool/call", 4, 1_700_000_003_000, """{"name":"pwsh","callId":"c1","arguments":"{}"}"""),
            Event("assistant/message", 5, 1_700_000_003_500,
                """{"turn":1,"step":1,"message":{"role":"assistant","content":[]},"usage":{"inputTokens":183,"outputTokens":642,"cacheReadTokens":10624,"cacheWriteTokens":0,"totalTokens":11449}}"""),
            Event("assistant/message", 6, 1_700_000_003_600,
                """{"turn":1,"step":2,"message":{"role":"assistant","content":[]},"usage":{"inputTokens":145,"outputTokens":378,"cacheReadTokens":11392,"cacheWriteTokens":0,"totalTokens":11915}}"""),
            Event("turn/end", 7, 1_700_000_004_000, """{"turn":1,"reason":{"kind":"completed"}}"""));

        var row = Assert.Single(Read(titles: true));
        Assert.Equal("dsh", row.Tool);
        Assert.Equal("dsh:session-a1b2c3d4-0000-0000-0000-000000000001", row.Id);
        Assert.Equal("demo", row.Project);
        // the row's name is the project and id, never the prompt the title was drawn from
        Assert.Equal("demo-a1b2", row.Name);
        Assert.Equal("fix the build", row.Title);
        Assert.Equal("deepseek-flash", row.Model); // the request header the log ends with
        Assert.Equal("high", row.Effort);
        Assert.Equal(256_000, row.ContextWindow);
        Assert.Equal("pwsh", row.LastTool);
        Assert.Equal("completed", row.Outcome);
        Assert.Equal("idle", row.Status);
        Assert.Equal(1_700_000_000_000, row.StartedAt);
        Assert.Equal(1_700_000_004_000, row.Since);
        // the usage of every assistant message, added up
        Assert.Equal(23_364, row.TotalTokens);
        Assert.Equal(328, row.InputTokens);
        Assert.Equal(1_020, row.OutputTokens);
        Assert.Equal(22_016, row.CachedInputTokens);
    }

    [Fact]
    public void TheRowFollowsTheModelTheSessionMovedTo()
    {
        // a session started on one model and continued on another: the row must name the one it is using now
        WriteSession("a1b2c3d4-0000-0000-0000-000000000009", "/work/demo", 1_700_000_000_000,
            Event("request/header", 1, 1_700_000_001_000,
                """{"header":{"config":{"model":"agnes-3.0-flash","maxTokens":100000}}}"""),
            Event("request/header", 2, 1_700_000_002_000,
                """{"header":{"config":{"model":"deepseek-flash","maxTokens":256000}}}"""),
            Event("request/context", 3, 1_700_000_002_020, """{"model":"deepseek-flash","contextWindow":256000}"""));

        var row = Assert.Single(Read());
        Assert.Equal("deepseek-flash", row.Model);
        Assert.Equal(256_000, row.ContextWindow);
    }

    /// <summary>
    /// maxTokens in the request header is the output cap, so a log with only that states no context size: the row
    /// leaves it empty instead of showing the cap as the window.
    /// </summary>
    [Fact]
    public void TheOutputCapIsNotTheContextWindow()
    {
        WriteSession("c1c2c3c4-0000-0000-0000-000000000001", "/work/demo", 1_700_000_000_000,
            Event("request/header", 1, 1_700_000_001_000,
                """{"header":{"config":{"model":"deepseek-flash","maxTokens":384000}}}"""));

        var row = Assert.Single(Read());
        Assert.Null(row.ContextWindow);
    }

    /// <summary>
    /// A log whose decoded text exceeds the cap is read from its last frames: the state that matters (here an open
    /// turn) is at the end, and reading only the start would report the session as it was hours ago.
    /// </summary>
    [Fact]
    public void ADecodedLogOverTheCapIsReadFromItsEnd()
    {
        var filler = new string('x', 2000);
        var noisy = Enumerable.Range(0, 3000).Select(i =>
            Event("user/message", i, 1_700_000_000_000 + i,
                "{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"" + filler + "\"}]}"));
        WriteSession("d1d2d3d4-0000-0000-0000-000000000001", "/work/demo", 1_700_000_000_000,
            noisy.Concat(new[] { Event("turn/start", 9001, 1_700_000_100_000, """{"turn":9}""") }).ToArray());

        var row = Assert.Single(Read());
        Assert.Equal("busy", row.Status);
    }

    [Fact]
    public void ATurnThatHasNotEndedIsBusy()
    {
        WriteSession("a1b2c3d4-0000-0000-0000-000000000002", "/work/demo", 1_700_000_000_000,
            Event("turn/start", 1, 1_700_000_002_000, "{}"),
            Event("tool/call", 2, 1_700_000_003_000, """{"name":"read","callId":"c1","arguments":"{}"}"""));

        var row = Assert.Single(Read());
        Assert.Equal("busy", row.Status);
        // the turn began at turn/start; a later tool call does not move it
        Assert.Equal(1_700_000_002_000, row.TurnStartedAt);
        Assert.Null(row.Outcome);
    }

    [Fact]
    public void AnApprovalNobodyAnsweredYetWaits()
    {
        WriteSession("a1b2c3d4-0000-0000-0000-000000000003", "/work/demo", 1_700_000_000_000,
            Event("turn/start", 1, 1_700_000_002_000, "{}"),
            Event("approval/asked", 2, 1_700_000_003_000,
                """{"id":"x","toolName":"pwsh","callId":"c1","reason":"escalate sandbox"}"""));

        var row = Assert.Single(Read());
        Assert.Equal("waiting", row.Status);
        Assert.Equal("approval", row.WaitingFor);
    }

    [Fact]
    public void AnAnsweredApprovalGoesBackToBusy()
    {
        WriteSession("a1b2c3d4-0000-0000-0000-000000000004", "/work/demo", 1_700_000_000_000,
            Event("turn/start", 1, 1_700_000_002_000, "{}"),
            Event("approval/asked", 2, 1_700_000_003_000, """{"id":"x","toolName":"pwsh","callId":"c1"}"""),
            Event("approval/decided", 3, 1_700_000_004_000, """{"id":"x","outcome":"allowed-once"}"""));

        var row = Assert.Single(Read());
        Assert.Equal("busy", row.Status);
        Assert.Null(row.WaitingFor);
    }

    [Fact]
    public void WithoutTheTitleSwitchTheNameIsTheShortId()
    {
        WriteSession("a1b2c3d4-0000-0000-0000-000000000005", "/work/demo", 1_700_000_000_000,
            Event("session/title", 1, 1_700_000_001_000, """{"title":"fix the build","messageSeqs":[1]}"""));

        var row = Assert.Single(Read(titles: false));
        Assert.Equal("demo-a1b2", row.Name);
        Assert.Null(row.Title);
    }

    [Fact]
    public void TheConfiguredHomeWinsOverTheEnvironment()
    {
        // a machine with several DSH homes reads the one the setting names
        Assert.Equal(Path.Combine("/opt/dsh", "sessions"), SessionMonitor.DshSessionsRoot("/opt/dsh"));
        // a value that already names the folder is taken as it is
        Assert.Equal(Path.Combine("/opt/dsh", "sessions"), SessionMonitor.DshSessionsRoot(Path.Combine("/opt/dsh", "sessions")));
        // nothing configured: the environment, else ~/.dsh
        Assert.EndsWith("sessions", SessionMonitor.DshSessionsRoot(null));
        Assert.EndsWith("sessions", SessionMonitor.DshSessionsRoot("  "));
    }

    /// <summary>
    /// The endpoint the phone calls, not just the parser: both switches, the rows the monitor published (that is where
    /// the session and its log path come from) and the projection. An empty running list — the bug this replaces —
    /// would answer with an empty conversation.
    /// </summary>
    [Fact]
    public void TheConversationEndpointAnswersForAPublishedSession()
    {
        WriteSession("e1e2e3e4-0000-0000-0000-000000000001", "/work/demo", 1_700_000_000_000,
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"fix the build"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""),
            Event("assistant/message", 2, 1_700_000_002_000,
                """{"message":{"role":"assistant","content":[{"type":"text","text":"On it."}]},"usage":{"totalTokens":10}}"""));

        var cfgPath = Path.Combine(_root, "config.json");
        File.WriteAllText(cfgPath, """{"dsh":{"sessions":true,"shareConversation":true}}""");
        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        monitor.Sessions = monitor.ReadDsh(_root, titles: true).ToList(); // what the periodic scan publishes

        var json = JsonSerializer.Serialize(DshTranscript.ForEndpoint(new ConfigStore(cfgPath), monitor,
            "dsh:session-e1e2e3e4-0000-0000-0000-000000000001"));
        Assert.Contains("fix the build", json);
        Assert.Contains("On it.", json);
    }

    [Fact]
    public void AMissingFolderYieldsNothing()
    {
        Assert.Empty(Read());
    }
}

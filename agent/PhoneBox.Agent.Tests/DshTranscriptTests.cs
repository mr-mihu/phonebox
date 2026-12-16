using System.Text;
using System.Text.Json;
using PhoneBox.Agent;
using Xunit;
using ZstdSharp;

namespace PhoneBox.Agent.Tests;

/// <summary>
/// The DSH conversation panel: the session log is projected into the same messages and steps the Claude Code panel
/// shows, so the phone renders both the same way.
/// </summary>
public sealed class DshTranscriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dsh-transcript-" + Guid.NewGuid().ToString("N"));

    public DshTranscriptTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static string Event(string type, long seq, long time, string data) =>
        $$"""{"type":"{{type}}","seq":{{seq}},"time":{{time}},"data":{{data}}}""";

    private string WriteLog(params string[] events)
    {
        var header = """{"type":"session","version":4,"id":"session-abc","createdAt":1700000000000,"cwd":"/work/demo"}""";
        var path = Path.Combine(_root, "session.v4.jsonl.zstd");
        var text = string.Join("\n", new[] { header }.Concat(events)) + "\n";
        using var compressor = new Compressor();
        File.WriteAllBytes(path, compressor.Wrap(Encoding.UTF8.GetBytes(text)).ToArray());
        return path;
    }

    [Fact]
    public void PromptsRepliesAndToolCallsBecomeMessagesAndSteps()
    {
        var path = WriteLog(
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"run the tests"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""),
            Event("assistant/message", 2, 1_700_000_002_000,
                """{"turn":1,"step":1,"message":{"role":"assistant","content":[{"type":"reasoning","text":"thinking"},{"type":"text","text":"On it."},{"type":"tool-call","id":"c1","name":"pwsh","arguments":"{\"command\":\"npm test\",\"description\":\"run\"}"}]}}"""),
            // DSH puts the answered call's id on the result message, not on the event data
            Event("tool/result", 3, 1_700_000_003_000,
                """{"turn":1,"step":1,"message":{"role":"tool","toolCallId":"c1"},"content":[{"type":"text","text":"ok"}]}"""));

        var view = DshTranscript.Read(path);
        Assert.Equal(2, view.Messages.Count);
        Assert.Equal(("user", "run the tests"), (view.Messages[0].Role, view.Messages[0].Text));
        Assert.Equal(("assistant", "On it."), (view.Messages[1].Role, view.Messages[1].Text));
        var step = Assert.Single(view.Steps);
        Assert.Equal("pwsh", step.Tool);
        // the step says which program ran, never its arguments: a command line can carry a token
        Assert.Equal("npm", step.Detail);
        Assert.False(step.Running); // the result came back
    }

    /// <summary>
    /// The step detail is a program, a file name or a host, never the command line: a command can carry a token, and the
    /// phone's panel must not receive it.
    /// </summary>
    [Fact]
    public void ACommandLineNeverBecomesTheStepDetail()
    {
        var lines = new[]
        {
            Event("tool/call", 1, 1_700_000_001_000,
                """{"turn":1,"step":1,"callId":"c1","name":"pwsh","arguments":"{\"command\":\"curl -H 'Authorization: Bearer sk-live-123' https://api.example.com\"}"}"""),
        };

        var step = Assert.Single(DshTranscript.Parse(lines).Steps);
        Assert.Equal("curl", step.Detail);
        Assert.DoesNotContain("sk-live", step.Detail);
    }

    [Fact]
    public void ACallLoggedTwiceIsOneStep()
    {
        // DSH writes the call inside the assistant message and again as its own tool/call event
        var path = WriteLog(
            Event("assistant/message", 1, 1_700_000_002_000,
                """{"turn":1,"step":1,"message":{"role":"assistant","content":[{"type":"tool-call","id":"c7","name":"pwsh","arguments":"{\"command\":\"npm test\"}"}]}}"""),
            Event("tool/call", 2, 1_700_000_002_100, """{"turn":1,"step":1,"callId":"c7","name":"pwsh","arguments":"{\"command\":\"npm test\"}"}"""));

        var step = Assert.Single(DshTranscript.Read(path).Steps);
        // the step says which program ran, never its arguments: a command line can carry a token
        Assert.Equal("npm", step.Detail);
    }

    [Fact]
    public void AToolCallWithoutAResultIsStillRunning()
    {
        var path = WriteLog(
            Event("assistant/message", 1, 1_700_000_002_000,
                """{"turn":1,"step":1,"message":{"role":"assistant","content":[{"type":"tool-call","id":"c9","name":"pwsh","arguments":"{\"command\":\"sleep 1\"}"}]}}"""));

        var step = Assert.Single(DshTranscript.Read(path).Steps);
        Assert.True(step.Running);
        Assert.Equal("sleep", step.Detail);
    }

    [Fact]
    public void InjectedContextIsNotAPrompt()
    {
        var path = WriteLog(
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"runtime context"}],"source":{"kind":"system"},"role":"user","id":"u0"}"""),
            Event("user/message", 2, 1_700_000_001_500,
                """{"content":[{"type":"text","text":"real prompt"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""));

        var view = DshTranscript.Read(path);
        var only = Assert.Single(view.Messages);
        Assert.Equal("real prompt", only.Text);
    }

    [Fact]
    public void WithoutTheSwitchNothingIsRead()
    {
        var path = WriteLog(
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"secret"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""));

        var row = new AgentSession("dsh:session-abc", "dsh", "demo", "demo", "idle", null, 0, 0);
        var json = JsonSerializer.Serialize(DshTranscript.ForPhone(false, [row], "dsh:session-abc", path));
        Assert.Equal("""{"enabled":false}""", json);
    }

    [Fact]
    public void ASessionTheMonitorDoesNotSeeIsEmpty()
    {
        var path = WriteLog(
            Event("user/message", 1, 1_700_000_001_000,
                """{"content":[{"type":"text","text":"secret"}],"source":{"kind":"user"},"role":"user","id":"u1"}"""));

        var json = JsonSerializer.Serialize(DshTranscript.ForPhone(true, [], "dsh:session-abc", path));
        Assert.Contains("\"enabled\":true", json);
        Assert.Contains("\"messages\":[]", json);
        Assert.Contains("\"steps\":[]", json);
    }

    [Fact]
    public void ADamagedLogYieldsAnEmptyView()
    {
        var path = Path.Combine(_root, "broken.v4.jsonl.zstd");
        File.WriteAllBytes(path, [1, 2, 3, 4, 5]);
        var view = DshTranscript.Read(path);
        Assert.Empty(view.Messages);
        Assert.Empty(view.Steps);
    }
}

using System.Collections.Concurrent;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// DSH (DeepSeek Harness) sessions, read from the session logs it writes: one directory per session under
/// <c>$DSH_HOME/sessions/&lt;workspace&gt;/session-&lt;id&gt;/session.v4.jsonl.zstd</c>. Each file is a zstd stream of
/// JSON lines: a header, then one event per line. The log holds the prompts and replies, so reading it is opt-in, like
/// the other agents that store a conversation on disk.
/// </summary>
public sealed partial class SessionMonitor
{
    /// <summary>How far back a DSH session still shows on the phone.</summary>
    private static readonly TimeSpan DshWindow = TimeSpan.FromHours(12);

    // The files are tens of kilobytes; these bound one read in case a log is huge or damaged.
    // Read whole files: a zstd stream cut in the middle throws, which would drop the session from the list instead of
    // showing it. DSH's logs are tens of kilobytes; this ceiling only stops a runaway file.
    private const long MaxDshCompressedBytes = 64L * 1024 * 1024;
    // How much of an oversized log is read from its end: the frames DSH appended last, where the current state and the
    // newest events are.
    private const long DshTailWindowBytes = 4L * 1024 * 1024;
    private const int MaxDshChars = 4 * 1024 * 1024;

    private readonly ConcurrentDictionary<string, (DateTime LastWrite, long Length, DshDetails Details)> _dshDetails = new();
    // session id -> its log file, for the phone's conversation panel
    private readonly ConcurrentDictionary<string, string> _dshPaths = new();
    private string? _dshRoot;
    private long _nextDshDiscovery;
    private string[] _dshFiles = [];

    /// <summary>What one DSH session log says, as far as the phone needs it.</summary>
    internal sealed record DshDetails(string Id, string Cwd, long CreatedAt, string? Title, string? Model, string? Effort,
        long? ContextWindow, string Status, string? WaitingFor, long? TurnStartedAt, string? Outcome, string? LastTool,
        long LastActivityAt, long? TotalTokens = null, long? InputTokens = null, long? OutputTokens = null,
        long? CachedInputTokens = null);

    /// <summary>
    /// Where DSH keeps its session logs: the configured home when there is one (so a machine with several DSH homes
    /// reads the one it means), else <c>$DSH_HOME</c>, else <c>~/.dsh</c>. A value that already ends in "sessions" is
    /// taken as the folder itself.
    /// </summary>
    internal static string DshSessionsRoot(string? configuredHome = null)
    {
        var home = configuredHome?.Trim();
        if (string.IsNullOrEmpty(home))
        {
            home = Environment.GetEnvironmentVariable("DSH_HOME")?.Trim();
            if (string.IsNullOrEmpty(home)) home = Path.Combine(Home, ".dsh");
        }
        return home.TrimEnd('\\', '/').EndsWith("sessions", StringComparison.OrdinalIgnoreCase)
            ? home : Path.Combine(home, "sessions");
    }

    internal IEnumerable<AgentSession> ReadDsh(string? sessionsRoot = null, bool titles = false, string? home = null)
    {
        var root = sessionsRoot ?? DshSessionsRoot(home);
        if (!Directory.Exists(root)) yield break;
        var cutoff = DateTime.UtcNow - DshWindow;
        if (_dshRoot != root || Environment.TickCount64 >= _nextDshDiscovery)
        {
            _dshFiles = new DirectoryInfo(root).EnumerateFiles("session.v4.jsonl.zstd", SearchOption.AllDirectories)
                .Where(f => f.LastWriteTimeUtc > cutoff).Select(f => f.FullName).ToArray();
            _dshRoot = root;
            _nextDshDiscovery = Environment.TickCount64 + 30_000;
        }
        var files = _dshFiles.Select(p => new FileInfo(p)).Where(f => f.Exists && f.LastWriteTimeUtc > cutoff).ToArray();
        var active = files.Select(f => f.FullName).ToHashSet();
        foreach (var stale in _dshDetails.Keys.Where(p => !active.Contains(p))) _dshDetails.TryRemove(stale, out _);
        foreach (var stale in _dshPaths.Where(kv => !active.Contains(kv.Value)).Select(kv => kv.Key).ToList()) _dshPaths.TryRemove(stale, out _);

        foreach (var f in files)
        {
            DshDetails d;
            try
            {
                if (_dshDetails.TryGetValue(f.FullName, out var cached) && cached.LastWrite == f.LastWriteTimeUtc
                    && cached.Length == f.Length)
                    d = cached.Details;
                else
                {
                    d = ReadDshDetails(f.FullName);
                    _dshDetails[f.FullName] = (f.LastWriteTimeUtc, f.Length, d);
                }
            }
            catch
            {
                // DSH is writing that frame right now, so the read can throw mid-stream: keep the last details read for
                // this log instead of dropping the row, and leave the cache untouched so the next poll reads it again.
                if (!_dshDetails.TryGetValue(f.FullName, out var last)) continue;
                d = last.Details;
            }
            _dshPaths[d.Id] = f.FullName;
            // A log that stopped growing minutes ago belongs to a DSH that is no longer working on it: an approval it
            // left open is not something the operator can answer any more, and a turn that never ended was interrupted.
            var age = DateTime.UtcNow - f.LastWriteTimeUtc;
            var stale = age > TimeSpan.FromMinutes(3);
            var status = stale ? "idle" : d.Status;
            var project = d.Cwd.Length > 0 ? Path.GetFileName(d.Cwd.TrimEnd('\\', '/')) : "dsh";
            if (project.Length == 0) project = "dsh";
            var shortId = d.Id.StartsWith("session-", StringComparison.Ordinal) ? d.Id["session-".Length..] : d.Id;
            var tail = shortId.Length >= 4 ? shortId[..4] : shortId;
            // The name is the project and the id: the title DSH draws is the user's first prompt, so it travels only as
            // the title and only while that switch is on (the row must not carry the prompt in its name).
            var name = $"{project.ToLowerInvariant()}-{tail}";
            yield return new AgentSession("dsh:" + d.Id, "dsh", name, project, status,
                stale ? null : d.WaitingFor, d.LastActivityAt, d.CreatedAt, Model: d.Model, Effort: d.Effort,
                ContextWindow: d.ContextWindow, TurnStartedAt: stale ? null : d.TurnStartedAt, Outcome: d.Outcome,
                LastTool: d.LastTool, Title: titles ? d.Title : null, UntitledName: name, TotalTokens: d.TotalTokens,
                InputTokens: d.InputTokens, OutputTokens: d.OutputTokens, CachedInputTokens: d.CachedInputTokens);
        }
    }

    private static DshDetails ReadDshDetails(string path)
    {
        using var file = SharedFile.OpenRead(path);
        // A log that fits is read whole. A larger one keeps its header in the first frame and its current state in the
        // last ones, so both ends are read and the newest events are what decides the row.
        var head = DshZstd.Read(file, 0, MaxDshChars);
        string text;
        // The start alone is not enough when the decoded text hits the cap: the newest events are at the end, and a
        // whole-file read that stopped there would keep reporting the session as it was hours ago. The tail is read
        // whenever the decoded size hits the cap, and whenever the compressed file is too large to read whole.
        if (file.Length <= MaxDshCompressedBytes && head.Length < MaxDshChars) text = head;
        else if (file.Length <= MaxDshCompressedBytes) text = DshZstd.ReadLast(file, 0, MaxDshChars);
        else
        {
            var from = DshZstd.FrameStartAtOrAfter(file, file.Length - DshTailWindowBytes);
            text = from > 0 ? DshZstd.ReadLast(file, from, MaxDshChars) : "";
        }

        // the header names the session; it is in the first frame, which the tail does not carry
        var id = ""; var cwd = ""; long createdAt = 0;
        try
        {
            using var doc = JsonDocument.Parse(head.Split('\n')[0]);
            var h = doc.RootElement;
            if (JStr(h, "type") == "session")
            {
                id = JStr(h, "id") ?? "";
                cwd = JStr(h, "cwd") ?? "";
                if (h.TryGetProperty("createdAt", out var ca) && ca.TryGetInt64(out var c)) createdAt = c;
            }
        }
        catch (JsonException) { /* the first line is still being written */ }
        string? title = null, model = null, effort = null, outcome = null, lastTool = null;
        long? contextWindow = null, turnStartedAt = null;
        var openTurn = false;
        var pendingApprovals = 0;
        long lastActivity = 0;

        // DSH reports the usage of each assistant message, so the session's totals are their sum.
        long totalTokens = 0, inputTokens = 0, outputTokens = 0, cachedTokens = 0;
        var sawUsage = false;

        foreach (var line in text.Split('\n'))
        {
            if (line.Length == 0) continue;
            JsonElement e;
            try { e = JsonDocument.Parse(line).RootElement; } catch { continue; }
            if (e.ValueKind != JsonValueKind.Object) continue;
            var type = JStr(e, "type");
            if (type is null) continue;
            if (type == "session") continue; // the header, read above from the first frame
            if (e.TryGetProperty("time", out var tm) && tm.TryGetInt64(out var t)) lastActivity = Math.Max(lastActivity, t);
            var data = e.TryGetProperty("data", out var d) ? d : default;
            switch (type)
            {
                case "session/title":
                    title = JStr(data, "title") ?? title;
                    break;
                case "request/header":
                    // The header names the model each request was sent with; the last one is what the session is using now
                    // (a session started on one model and continued on another must not keep showing the first).
                    if (data.ValueKind == JsonValueKind.Object
                        && data.TryGetProperty("header", out var header) && header.ValueKind == JsonValueKind.Object
                        && header.TryGetProperty("config", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
                    {
                        model = JStr(cfg, "model");
                        effort = JStr(cfg, "reasoningEffort");
                        // maxTokens in the header is the request's output cap, not the context size.
                    }
                    break;
                case "request/context":
                    // DSH states the context size it sent the request with here; the last one is the current one.
                    if (data.ValueKind == JsonValueKind.Object
                        && data.TryGetProperty("contextWindow", out var cw) && cw.TryGetInt64(out var cws))
                        contextWindow = cws;
                    break;
                case "turn/start":
                    openTurn = true;
                    // the previous turn's outcome is not this one's: a turn that starts and never ends is not "completed"
                    outcome = null;
                    turnStartedAt = lastActivity > 0 ? lastActivity : null;
                    break;
                case "turn/end":
                    openTurn = false;
                    turnStartedAt = null;
                    outcome = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("reason", out var reason)
                        ? JStr(reason, "kind") : null;
                    break;
                case "approval/asked":
                    pendingApprovals++;
                    break;
                case "approval/decided":
                    if (pendingApprovals > 0) pendingApprovals--;
                    break;
                case "tool/call":
                    lastTool = JStr(data, "name") ?? lastTool;
                    break;
                case "assistant/message":
                    if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("usage", out var usage)
                        && usage.ValueKind == JsonValueKind.Object)
                    {
                        totalTokens += JLong(usage, "totalTokens") ?? 0;
                        inputTokens += JLong(usage, "inputTokens") ?? 0;
                        outputTokens += JLong(usage, "outputTokens") ?? 0;
                        cachedTokens += JLong(usage, "cacheReadTokens") ?? 0;
                        sawUsage = true;
                    }
                    break;
            }
        }

        // An approval nobody answered yet is the one state the operator has to act on, so it outranks a running turn.
        var status = pendingApprovals > 0 ? "waiting" : openTurn ? "busy" : "idle";
        return new DshDetails(id, cwd, createdAt, title, model, effort, contextWindow, status,
            pendingApprovals > 0 ? "approval" : null, turnStartedAt, outcome, lastTool, lastActivity,
            sawUsage ? totalTokens : null, sawUsage ? inputTokens : null, sawUsage ? outputTokens : null,
            sawUsage ? cachedTokens : null);
    }

    /// <summary>The log of one DSH session the monitor currently sees, for its conversation panel.</summary>
    public string? DshLogPath(string sessionId)
    {
        var key = sessionId.StartsWith("dsh:", StringComparison.Ordinal) ? sessionId["dsh:".Length..] : sessionId;
        return _dshPaths.TryGetValue(key, out var path) ? path : null;
    }

    /// <summary>Forget everything read from the DSH folder, for when the switch is turned off.</summary>
    internal void ClearDshCache()
    {
        _dshDetails.Clear();
        _dshPaths.Clear();
        _dshFiles = [];
        _dshRoot = null;
        _nextDshDiscovery = 0;
    }

    private static string? JStr(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static long? JLong(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : null;
}

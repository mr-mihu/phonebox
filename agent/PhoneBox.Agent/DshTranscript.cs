using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// The recent messages and steps of one DSH session, for the phone's session details. The session log holds them: a
/// <c>user/message</c> per prompt, an <c>assistant/message</c> per reply (its content also carries the tool calls), and a
/// <c>tool/result</c> when a call comes back. Off until the user turns on Settings › DeepSeek Harness › "Show the
/// conversation on the phone"; only a session the monitor currently sees is read.
/// </summary>
public static partial class DshTranscript
{
    private const int MaxMessages = 30;
    private const int MaxSteps = 30;
    private const int MaxTextChars = 4_000;
    private const int MaxDetailChars = 600;
    private const long MaxCompressedBytes = 64L * 1024 * 1024; // whole files: a cut zstd stream throws
    // How much of an oversized log is read from its end, where the newest turns are.
    private const long TailWindowBytes = 4L * 1024 * 1024;
    private const int MaxChars = 8 * 1024 * 1024;

    private static readonly ConversationView Empty = new([], []);

    public static object ForPhone(bool enabled, IReadOnlyList<AgentSession> running, string id, string? logPath)
    {
        if (!enabled) return new { enabled = false };
        var live = running.FirstOrDefault(s => s.Id == id && s.Tool == "dsh");
        if (live is null || logPath is null || !File.Exists(logPath))
            return new { enabled = true, messages = Empty.Messages, steps = Empty.Steps };
        var view = Read(logPath);
        return new { enabled = true, messages = view.Messages, steps = view.Steps };
    }

    public static ConversationView Read(string path)
    {
        try
        {
            using var file = SharedFile.OpenRead(path);
            // A log that fits is read whole; a larger one is read from its last frames, where the newest turns are, so
            // the panel shows the current conversation instead of the beginning of a long one.
            var text = file.Length <= MaxCompressedBytes
                ? DshZstd.Read(file, 0, MaxChars)
                : DshZstd.Read(file, Math.Max(0, DshZstd.FrameStartAtOrAfter(file, file.Length - TailWindowBytes)), MaxChars);
            return Parse(text.Split('\n'));
        }
        catch
        {
            return Empty;
        }
    }

    internal static ConversationView Parse(IEnumerable<string> lines)
    {
        var messages = new List<ConversationMessage>();
        var steps = new List<(string Id, string Tool, string? Detail, long At)>();
        var pending = new HashSet<string>(); // tool calls that have not come back yet
        var seen = new HashSet<string>(); // DSH logs a call twice: inside the assistant message and as its own event

        foreach (var line in lines)
        {
            if (line.Length == 0) continue;
            if (!line.Contains("\"user/message\"", StringComparison.Ordinal)
                && !line.Contains("\"assistant/message\"", StringComparison.Ordinal)
                && !line.Contains("\"tool/call\"", StringComparison.Ordinal)
                && !line.Contains("\"tool/result\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var rec = doc.RootElement;
                var type = JStr(rec, "type");
                var at = rec.TryGetProperty("time", out var tm) && tm.TryGetInt64(out var t) ? t : 0;
                if (!rec.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) continue;
                switch (type)
                {
                    case "user/message":
                        // a prompt typed by the user; injected context and subagent traffic carry another source kind
                        if (data.TryGetProperty("source", out var source) && JStr(source, "kind") is { } kind && kind != "user") break;
                        Add("user", data.TryGetProperty("content", out var uc) ? Text(uc) : null, at);
                        break;
                    case "assistant/message":
                        if (!data.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) break;
                        if (!msg.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) break;
                        foreach (var block in content.EnumerateArray())
                        {
                            switch (JStr(block, "type"))
                            {
                                case "text":
                                    Add("assistant", JStr(block, "text"), at);
                                    break;
                                case "tool-call":
                                    AddStep(JStr(block, "id"), JStr(block, "name"), JStr(block, "arguments"), at);
                                    break;
                            }
                        }
                        break;
                    case "tool/call":
                        AddStep(JStr(data, "callId"), JStr(data, "name"), JStr(data, "arguments"), at);
                        break;
                    case "tool/result":
                        // the id of the call this answers sits on the result's own message, not on the event data
                        var done = data.TryGetProperty("message", out var resultMsg) ? JStr(resultMsg, "toolCallId") : null;
                        done ??= JStr(data, "toolCallId");
                        if (done is not null) pending.Remove(done);
                        break;
                }
            }
            catch (JsonException) { /* a line still being written */ }
        }

        return new ConversationView(
            messages.Skip(Math.Max(0, messages.Count - MaxMessages)).ToList(),
            steps.Skip(Math.Max(0, steps.Count - MaxSteps))
                .Select(s => new ConversationStep(s.Tool, s.Detail, s.At, pending.Contains(s.Id))).ToList());

        void AddStep(string? id, string? name, string? arguments, long at)
        {
            id ??= Guid.NewGuid().ToString("N");
            if (!seen.Add(id)) return;
            steps.Add((id, name is { Length: > 0 } ? name : "tool", Detail(arguments), at));
            pending.Add(id);
        }

        void Add(string role, string? text, long at)
        {
            text = Clean(text);
            if (text is null) return;
            messages.Add(new ConversationMessage(role, text, at));
            if (role == "user") pending.Clear(); // a new prompt means the turn before it is over
        }
    }

    private static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        return t.Length > MaxTextChars ? t[..MaxTextChars] + "…" : t;
    }

    /// <summary>The text blocks of one content array, joined.</summary>
    private static string? Text(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return content.GetString();
        if (content.ValueKind != JsonValueKind.Array) return null;
        var parts = new List<string>();
        foreach (var block in content.EnumerateArray())
            if (JStr(block, "type") == "text" && JStr(block, "text") is { Length: > 0 } text) parts.Add(text);
        return parts.Count == 0 ? null : string.Join("\n\n", parts);
    }

    /// <summary>
    /// One line describing what a tool call does: DSH passes its arguments as a JSON string, and the field that names
    /// the work differs per tool, so the common ones are read by name and anything else is shown as compact JSON.
    /// </summary>
    /// <summary>
    /// What `/api/work/conversation` answers for a DSH session: both switches, the rows the monitor is showing (which
    /// is where a session's state comes from) and the log path it recorded.
    /// </summary>
    public static object ForEndpoint(ConfigStore cfg, SessionMonitor sessions, string id)
    {
        var dsh = cfg.Get().Dsh;
        return ForPhone(dsh.Sessions && dsh.ShareConversation, sessions.Snapshot(), id, sessions.DshLogPath(id));
    }

    /// <summary>
    /// The one thing a step says about itself, following <see cref="ConversationStep"/>: a file name, the program a
    /// command starts with, or a web host — never a command line (it can carry a token) and never an argument.
    /// </summary>
    private static string? Detail(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return null;
        JsonElement input;
        try
        {
            using var doc = JsonDocument.Parse(arguments);
            input = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
        if (input.ValueKind != JsonValueKind.Object) return null;
        var file = JStr(input, "file_path") ?? JStr(input, "path") ?? JStr(input, "notebook_path");
        if (file is { Length: > 0 })
        {
            var name = Path.GetFileName(file.TrimEnd('\\', '/'));
            return name.Length > 0 ? name : null;
        }
        if (JStr(input, "url") is { Length: > 0 } url)
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null;
        if (JStr(input, "command") is { Length: > 0 } command)
            return ClaudeTranscript.Program(command);
        return null;
    }

    private static string? JStr(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}

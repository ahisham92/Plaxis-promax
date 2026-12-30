using System.Text.Json;
using System.Text.Json.Nodes;
using PlaxisProMax.Modeller;
using PlaxisProMax.Plaxis;

namespace PlaxisProMax.Tools;

/// <summary>
/// Undo all: takes back everything one request changed, in Plaxis and in the Modeller. The first change of a request
/// marks where it started. In Plaxis the way back is Plaxis's own undo, as many steps as were sent since, checked
/// against what the project held; in the Modeller the model as it was is put back. Undo runs backwards, so only the
/// newest request can be taken back, then the one before it. Files that were written stay.
/// </summary>
internal sealed class UndoAll(Func<StudioSession?> modeller)
{
    /// <summary>One request that changed something. <see cref="Plaxis"/> and <see cref="Model"/> are null for what it did not touch.</summary>
    internal sealed class Job(string chat, string name, string asked)
    {
        public string Chat { get; } = chat;
        public string ChatName { get; } = name;
        public string Asked { get; } = asked;
        public JsonObject? Plaxis { get; set; }
        public bool PlaxisUnknown { get; set; }
        public StudioSession.Snapshot? Model { get; set; }
        public int PlaxisChanges { get; set; }
        public int ModelChanges { get; set; }
        public int Changes => PlaxisChanges + ModelChanges;
    }

    private const int Keep = 12;
    private readonly object _gate = new();
    private readonly List<Job> _jobs = [];
    private readonly Dictionary<string, (string Name, string Asked, bool New)> _asked = new(StringComparer.Ordinal);

    /// <summary>The tools that change the model in the Modeller.</summary>
    internal static bool IsModeller(string tool) => tool is "modeller_edit" or "ready_model" or "import_to_modeller" or "modeller_copy" or "open_modeller";

    /// <summary>The user asked for something new in this chat: what follows is a job of its own.</summary>
    public void NewTask(string chat, string name, string asked)
    {
        lock (_gate) _asked[chat] = (name, asked, true);
    }

    /// <summary>Before a change: marks where the chat's present job started, once for Plaxis and once for the Modeller.</summary>
    public async Task BeforeAsync(PlaxisLink link, string chat, string tool, CancellationToken ct)
    {
        Job job;
        var model = IsModeller(tool);
        lock (_gate)
        {
            var (name, asked, fresh) = _asked.TryGetValue(chat, out var a) ? a : ("", "", true);
            // Another chat's job since then ends this one's: undo could not reach past it.
            if (fresh || _jobs.Count == 0 || _jobs[^1].Chat != chat) _jobs.Add(new Job(chat, name, asked));
            _asked[chat] = (name, asked, false);
            if (_jobs.Count > Keep) _jobs.RemoveRange(0, _jobs.Count - Keep);
            job = _jobs[^1];
        }
        if (model) job.Model ??= modeller()?.Get();
        else if (job.Plaxis is null && !job.PlaxisUnknown)
        {
            var answer = await link.CallAsync("undo_mark", new JsonObject(), 120000, ct).ConfigureAwait(false);
            if (answer.Ok && answer.Result is JsonObject mark) job.Plaxis = mark;
            else job.PlaxisUnknown = true;
        }
    }

    /// <summary>After a change. One that failed counts too: part of it may have reached Plaxis.</summary>
    public void Changed(string chat, string tool)
    {
        lock (_gate)
            if (_jobs.Count > 0 && _jobs[^1].Chat == chat)
            {
                if (IsModeller(tool)) _jobs[^1].ModelChanges++;
                else _jobs[^1].PlaxisChanges++;
            }
    }

    /// <summary>The job that Undo all would take back for this chat, or null (nothing changed, or another chat changed something since).</summary>
    public Job? Offer(string chat)
    {
        lock (_gate)
        {
            _jobs.RemoveAll(j => j.Changes == 0 && !ReferenceEquals(j, _jobs[^1]));
            return _jobs.Count > 0 && _jobs[^1] is { Changes: > 0 } last && last.Chat == chat ? last : null;
        }
    }

    /// <summary>Takes the chat's newest job back. The text says what was done and what is still different.</summary>
    public async Task<ToolResult> RunAsync(PlaxisLink link, string chat, CancellationToken ct)
    {
        if (Offer(chat) is not { } job)
        {
            string? other;
            lock (_gate) other = _jobs.Count > 0 && _jobs[^1].Chat != chat && _jobs[^1].Changes > 0 ? _jobs[^1].ChatName : null;
            return ToolResult.Error(other is null
                ? "Nothing this chat changed is left to take back."
                : $"The chat \"{other}\" changed the project after this one, and undo only runs backwards. Undo that chat's work first, there.");
        }
        var said = new List<string>();
        var whole = true;
        if (job.PlaxisChanges > 0)
        {
            if (job.Plaxis is null)
                return ToolResult.Error("Plaxis could not be read when this work started, so there is no mark to go back to. Use Plaxis's own undo.");
            var answer = await link.CallAsync("undo_to", new JsonObject { ["mark"] = job.Plaxis.DeepClone() }, 30 * 60000, ct).ConfigureAwait(false);
            if (!answer.Ok)
            {
                // Another project is open: these steps are gone for good, so they are not offered again.
                if (answer.Error.Contains("Another project")) lock (_gate) _jobs.Remove(job);
                return ToolResult.Error(answer.Error);
            }
            var n = (int?)answer.Result?["undone"] ?? 0;
            var steps = n == 1 ? "1 step" : n + " steps";
            if ((bool?)answer.Result?["same_objects"] == true)
                said.Add($"Plaxis took back {steps}, and the project has the same objects as before this work. Values changed by hand in between may be taken back too, so look it over before you save.");
            else
            {
                whole = false;
                var left = (answer.Result?["different"] as JsonArray)?.Select(d => d?.ToString()).Take(6) ?? [];
                said.Add($"Plaxis took back {steps}, but the project is not as it was: {string.Join("; ", left)}." +
                         (answer.Result?["stopped"] is { } why ? $" Plaxis stopped with: {why}." : "") + " Finish it with Plaxis's own undo, or open the last saved file.");
            }
        }
        if (job.Model is { } was && job.ModelChanges > 0 && modeller() is { } session)
        {
            session.Restore(was);
            said.Add(was.Model is null ? "The Modeller is empty again, as it was." : "The Modeller has the model from before this work; it is not saved yet.");
        }
        lock (_gate) _jobs.Remove(job);
        said.Add("Files that were written stay where they are.");
        return whole ? new ToolResult(string.Join(" ", said)) : ToolResult.Error(string.Join(" ", said));
    }
}

/// <summary>undo: the last steps in Plaxis, or with all the whole of the latest request (answered by the MCP server, which knows the chat).</summary>
internal sealed class UndoTool : IPlaxisTool
{
    public const string ToolName = "undo";
    public string Name => ToolName;
    public string Description => "Undoes the last Plaxis steps (Plaxis's own undo). all=true takes back everything your latest request in this chat changed, in Plaxis and in the Modeller, " +
        "and says whether the project holds the same objects as before; call it again for the request before that. Use all only when the user asks for it.";
    public string PropertiesJson => """{"steps":{"type":"integer"},"all":{"type":"boolean","description":"The whole of the latest request that changed something."}}""";
    public string[] Required => [];
    public bool ModifiesModel => true;

    internal static bool All(IReadOnlyDictionary<string, JsonElement> args) => args.TryGetValue("all", out var a) && a.ValueKind == JsonValueKind.True;

    public async Task<ToolResult> ExecuteAsync(ToolContext context, ToolArgs args, CancellationToken ct)
    {
        var answer = await context.Link.CallAsync("undo", new JsonObject { ["steps"] = args.OptLong("steps") ?? 1 }, 60000, ct).ConfigureAwait(false);
        return answer.Ok ? new ToolResult(answer.Result?.ToJsonString() ?? "{}") : ToolResult.Error(answer.Error);
    }
}

/// <summary>
/// Several chats at once: they all read at the same time, and one at a time changes the project, for as long as its
/// answer (or its jobs) lasts. Two chats changing one model side by side would undo each other's work.
/// </summary>
internal sealed class ChangeTurns(Func<string, bool> hasOpenJobs)
{
    /// <summary>How many chat windows can be open at once.</summary>
    public const int MaxChats = 4;

    private readonly object _gate = new();
    private readonly HashSet<string> _busy = new(StringComparer.Ordinal);
    private string? _writer;

    /// <summary>The chat's answer started or ended.</summary>
    public void Busy(string chat, bool busy)
    {
        lock (_gate)
        {
            if (busy) _busy.Add(chat);
            else _busy.Remove(chat);
        }
    }

    /// <summary>Takes the turn to change the project. Null when this chat has it now, else the chat that does.</summary>
    public string? Take(string chat)
    {
        lock (_gate)
        {
            if (_writer is { } w && w != chat && (_busy.Contains(w) || hasOpenJobs(w))) return w;
            _writer = chat;
            return null;
        }
    }
}

using System.Text.Json;

namespace Skyreach.Core.Chat;

/// <summary>What the agent of Skyreach's chat did to tasks during one reply, for the reply after it when that one was cut off.</summary>
public sealed partial class AgentTasks
{
    private const int MostCalls = 12;
    private const string Uncertain = "It is not certain whether it took effect.";

    /// <summary>A call that can send or change something. Use it inside the lock.</summary>
    private sealed class TaskCall(string tool, string id, string message)
    {
        public readonly string Tool = tool, Id = id, Message = message;
        /// <summary>For send_task. It names the task as soon as there is one, also when the call is cut short after that.</summary>
        public Grouping? Group;
        /// <summary>Null while it runs, and when it was cut short.</summary>
        public ToolResult? Result;
        public bool Over;
    }

    private List<TaskCall> _calls = [];

    // Under _gate. What the user said themselves, which the agent can quote but not make up.
    private int _userTurn;
    private string _userWords = "";
    private int UserTurn { get { lock (_gate) return _userTurn; } }
    private string UserWords { get { lock (_gate) return _userWords; } }

    /// <summary>A message of the user began the reply or joined it. Never for reports, schedules or what Skyreach sends itself.</summary>
    public void UserSaid(string text)
    {
        lock (_gate) (_userTurn, _userWords) = (_userTurn + 1, _userWords + "\n" + text);
    }

    /// <summary>A new reply begins. The calls from now on belong to it, until the next one begins.</summary>
    /// <returns>Tells what they did, one line for each. A task is described as it is at that moment.</returns>
    public Func<IReadOnlyList<string>> BeginTurn()
    {
        ShowUndecided();
        List<TaskCall> calls = [];
        lock (_gate) (_calls, _userWords) = (calls, "");
        return () =>
        {
            lock (_gate)
            {
                var lines = calls.TakeLast(MostCalls).Select(Describe).ToList();
                if (calls.Count > MostCalls) lines.Insert(0, $"- {calls.Count - MostCalls} earlier calls are not listed. Check task_status.");
                return lines;
            }
        };
    }

    private static bool Changes(string tool) => tool is AgentTools.Send or AgentTools.Steer or AgentTools.Order or AgentTools.Stop or AgentTools.Integrate or AgentTools.Create
        or AgentTools.Grant or AgentTools.Settle or ScheduleTools.Save or ScheduleTools.Delete or ScheduleTools.Run;

    public async Task<ToolResult> CallAsync(string tool, JsonElement args, bool maySend, CancellationToken token)
    {
        if (!Changes(tool)) return await CallAsync(tool, args, maySend, null, token);
        var call = new TaskCall(tool, args.Str("id").Trim(), args.Str("message").Trim());
        // Listed before it runs, so nothing is missing when the reply is cut off meanwhile.
        lock (_gate) _calls.Add(call);
        try
        {
            var result = await CallAsync(tool, args, maySend, call, token);
            lock (_gate) call.Result = result;
            return result;
        }
        finally { lock (_gate) call.Over = true; }
    }

    private Grouping Track(TaskCall? call, Grouping group)
    {
        if (call != null) lock (_gate) call.Group = group;
        return group;
    }

    // Call these inside _gate.

    private string Describe(TaskCall call)
    {
        var name = $"- {call.Tool}: ";
        if (call.Group?.Sent is { } sent) return name + Shown(sent);
        if (call is { Group: not null, Result: null })
            return name + (call.Over ? "it was cut short before there was a task. Nothing was sent." : $"it still runs, and there is no task yet. {Uncertain}") + Meant(call);
        var task = call.Id.Length == 0 ? null : Holder(call.Id) ?? _tasks.FirstOrDefault(t => t.Id == call.Id);
        var about = task == null ? call.Id.Length > 0 ? $" It named \"{call.Id}\"." : "" : " " + Shown(task);
        if (call.Tool == AgentTools.Steer && call.Message.Length > 0 && task?.Added.LastOrDefault(a => a.Text == call.Message) is { } added)
            return $"{name}a message to a running task. The message: {Arrival(added.State)}{about}";
        if (call.Result is not { } result) return $"{name}{(call.Over ? "it was cut short." : "it still runs.")} {Uncertain}{about}";
        return $"{name}{(result.Error ? "it reported a problem: " : "")}{Outcome(result.Text)}{about}{(call.Tool == AgentTools.Send ? Meant(call) : "")}";
    }

    private static string Meant(TaskCall call) => call.Message.Length == 0 ? "" : $" Its message began: {InterruptionNote.Quote(ClaudeSessions.Preview(call.Message))}";

    private string Shown(AgentTask task)
    {
        var part = "";
        if (task.JoinedTo.Length > 0 && Holder(task.Id) is { } holder) (part, task) = ($"request {task.Id} is now a part of ", holder);
        return $"{part}task {task.Id} {InterruptionNote.Quote(task.Label)} for {AppName(task.App)}, {(task.Chat.Length > 0 ? $"chat {task.Chat}" : "new chat")}, project {task.Folder}: {Fate(task)}";
    }

    private static string Fate(AgentTask task) => task switch
    {
        { Ended: null, IsDraft: true, Countdown: null } => "a draft that waits for the user's confirmation. Nothing was sent.",
        { Ended: null, IsDraft: true } => "a draft in its countdown. Nothing was sent yet, and Skyreach sends it by itself.",
        { Ended: "stopped", Delivery: Delivery.NotSent } => "cancelled before it was sent. Nothing arrived.",
        { Delivery: Delivery.NotSent } => "not_sent. Nothing arrived." + (task.Problem is { Length: > 0 } problem ? " " + Outcome(problem) : ""),
        _ => $"{Arrival(task.Delivery)} State: {task.State}."
    };

    private static string Arrival(Delivery state) => Name(state) + state switch
    {
        Delivery.Active or Delivery.NewTurn => ". It arrived.",
        Delivery.Queued => ". It is accepted and waits.",
        Delivery.NotSent => ". Nothing arrived.",
        Delivery.Sending => ". It is on its way, and nothing confirms it yet.",
        _ => ". It may or may not have arrived."
    };

    /// <summary>The first line of an answer. What follows is for the reply that made the call.</summary>
    private static string Outcome(string text)
    {
        if (text.StartsWith('{'))
        {
            try
            {
                using var json = JsonDocument.Parse(text);
                if (json.RootElement.Str("reason") is { Length: > 0 } reason) text = reason;
            }
            catch (JsonException) { }
            if (text.StartsWith('{')) text = "Done.";
        }
        return Short(text.ReplaceLineEndings("\n").Split('\n')[0]);
    }
}

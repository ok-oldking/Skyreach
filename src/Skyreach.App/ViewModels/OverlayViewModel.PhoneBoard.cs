using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Skyreach.Core.Chat;
using Skyreach.Core.Phone;

namespace Skyreach.App.ViewModels;

public sealed partial class OverlayViewModel
{
    /// <summary>The queues and drafts of the task list on a phone. The same commands and checks as on this PC decide what happens.</summary>
    internal sealed partial class PhoneDesk
    {
        // A project is a folder here and an account can carry a name. The phone gets values that mean nothing elsewhere, and hands them back.
        private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
        private string Opaque(string kind, string value) => Convert.ToHexStringLower(HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(kind + "\n" + value)))[..24];
        private string ProjectId(string key) => Opaque("project", key.ToUpperInvariant());
        private string AccountId(string app) => Opaque("account", app);

        /// <summary>The number is always complete. Only the names have a limit.</summary>
        private const int MostAffected = 50;

        private JsonArray Projects() => new(_vm.QueueProjects.Select(p => (JsonNode)new JsonObject
        {
            ["key"] = ProjectId(p.Key), ["name"] = QueueName(p), ["paused"] = p.Held, ["canPause"] = p.CanPause
        }).ToArray());

        private void AddBoard(JsonObject json, AgentTaskView task, TaskItem item)
        {
            json["projectKey"] = ProjectId(item.ProjectKey);
            json["hasBegun"] = item.HasBegun;
            json["topReport"] = item.Unread;
            if (task.LookingUp) json["lookup"] = true;
            if (item.HoldsOthers) json["pausesProject"] = true;
            if (item.ContinueAfterTimeout) json["approvalTimedOut"] = true;
            var pending = new JsonArray();
            void Add(string type, string key) => pending.Add(new JsonObject
            {
                ["type"] = type, ["id"] = Opaque(type, task.Id + "\n" + key)
            });
            foreach (var action in task.PendingActions) Add(action.Type, action.Id);
            foreach (var merge in task.MergeActions) Add("merge", merge.Id);
            if (item.CanSend) Add("draft", task.Id);
            if (item.OffersSwitch) Add("quota", task.ResumeAt?.Ticks.ToString() ?? "");
            if (pending.Count == 0 && item.NeedsUser) Add("attention", StageOf(task));
            json["pendingActions"] = pending;
            json["tab"] = item.Tab switch { TaskTab.Running => "running", TaskTab.NeedsYou => "needsUser", TaskTab.Queue => "queue", TaskTab.Completed => "completed", _ => "none" };
            if (item.Movable) json["movable"] = true;
            if (task.Blocker is { } blocker) json["blocker"] = new JsonObject
            {
                ["state"] = item.BlockerHandled ? "recovering" : "needsAttention", ["reason"] = item.CardReason, ["count"] = blocker.Affected.Count, ["canVerify"] = item.CanVerify,
                ["tasks"] = new JsonArray(blocker.Affected.Take(MostAffected).Select(a => (JsonNode)new JsonObject { ["id"] = a.Id, ["title"] = a.Summary, ["direct"] = a.Direct }).ToArray())
            };
            // The state of a draft counts seconds, which the phone does itself.
            // Command review text includes local decision codes. Only the opaque request goes to the phone.
            if (item.HasLocalReview) json["detail"] = "";
            else if (!item.IsDraft && !item.IsPendingDispatch && item.CardReason.Length > 0) json["reason"] = item.CardReason;
            // Since when, and not for how long: that would be another message every minute, and wrong after a break.
            if (task is { Ended: null, Stage: AgentTaskStage.Working, Step: { } step } && step.Stalled(DateTime.UtcNow) != null) json["stalledSince"] = PhoneTime.Text(step.Progress);
            if (task.CountdownLeft is { } left) (json["countdownLeft"], json["countdownPaused"]) = (Math.Max(1, (int)Math.Ceiling(left.TotalSeconds)), task.CountdownPaused);
            if (item.CanSend) json["assignment"] = Assignment(task, item);
            if (task.CanSwitchAtLimit)
            {
                var choices = new JsonArray();
                foreach (var option in TaskItem.HandoffChoices(_host.Agents, task))
                    choices.Add(new JsonObject
                    {
                        ["id"] = HandoffId(task, option), ["agentId"] = Family(option.Account.Value),
                        ["name"] = option.Account.Label, ["quota"] = option.Quota,
                        ["level"] = option.Level.ToString().ToLowerInvariant()
                    });
                if (choices.Count > 0) json["handoffChoices"] = choices;
            }
        }

        // Account IDs from drafts, other tasks and earlier waits are not valid handoff choices.
        private string HandoffId(AgentTaskView task, AgentOption option) =>
            Opaque("handoff", $"{task.Id}\n{task.App}\n{task.ChatId}\n{task.ResumeAt?.Ticks}\n{option.Account.Value}");

        public string? HandOffTask(string id, string choice)
        {
            if (Current(id) is not { } item) return "not_found";
            if (item.Editable is not { CanSwitchAtLimit: true } task) return "conflict";
            var target = TaskItem.HandoffChoices(_host.Agents, task).FirstOrDefault(o => HandoffId(task, o) == choice);
            if (target == null) return "conflict";
            // SaveAssignment claims the same single continuation as Edit, under the scheduler lock.
            return Changed(_host.Agents.SaveAssignment(task, target.Account.Value, new(), picked: true) == null);
        }

        // A card reads its models again after each choice. The phone keeps showing the list of that account for this moment.
        private readonly Dictionary<string, IReadOnlyList<(string Id, string Name, IReadOnlyList<string> Efforts)>> _offered = [];

        /// <summary>The agent of an account: "claude" for "claude@work".</summary>
        private static string Family(string app) => app.Split('@')[0];

        // A card on this PC leaves the model to the settings. A phone can still choose the one of a draft.
        private readonly Dictionary<string, ((string App, ModelChoice Overrides, ModelChoice Effective) For, AgentModelPicker Picker)> _pickers = [];
        internal bool ReadsModels => _pickers.Values.Any(p => p.Picker.Busy);

        private AgentModelPicker Picker(AgentTaskView task)
        {
            var wanted = (task.App, task.Overrides, task.Effective);
            if (_pickers.TryGetValue(task.Id, out var known) && known.For == wanted) return known.Picker;
            foreach (var gone in _pickers.Keys.Where(id => !_vm.Tasks.Any(t => t.Id == id && t.CanSend)).ToArray()) _pickers.Remove(gone);
            var current = task.Effective;
            var picker = new AgentModelPicker(task.App, task.AppName, _host.Agents, () => current, choice =>
            {
                if (!_pickers.TryGetValue(task.Id, out var now) || now.For != wanted) return;
                static string Patch(string before, string after) => before == after ? "" : after.Length == 0 ? "default" : after;
                var patch = new ModelChoice(Patch(current.Model, choice.Model), Patch(current.Effort, choice.Effort));
                if (_host.Agents.ChangeDraftModel(task.Id, task.App, patch)) current = choice;
                else _vm.ShowError("Skyreach could not save this.");
            }, draft: true) { ShowRefresh = false };
            _pickers[task.Id] = (wanted, picker);
            _ = picker.LoadAsync();
            return picker;
        }

        private JsonObject Assignment(AgentTaskView task, TaskItem item)
        {
            var picker = Picker(task);
            var family = Family(task.App);
            var apps = item.AgentChoices.Select(c => c.Account).ToList();
            if (!picker.Busy) _offered[task.App] = picker.Offered;
            var models = (_offered.GetValueOrDefault(task.App) ?? []).Select(m => (m.Id, m.Name, Efforts: m.Efforts.Count > 1 ? m.Efforts : [])).ToList();
            // What was chosen stays visible, also when the agent no longer offers it or its list is still being read.
            if (models.All(m => m.Id != task.Effective.Model)) models.Insert(0, (task.Effective.Model, picker.Model?.Label ?? task.Effective.Model, []));
            return new()
            {
                ["agentId"] = family, ["accountId"] = AccountId(task.App), ["modelId"] = task.Effective.Model, ["effort"] = task.Effective.Effort,
                ["agents"] = new JsonArray(apps.Select(a => Family(a.Value)).Append(family).Distinct().Select(f => (JsonNode)new JsonObject
                {
                    ["id"] = f, ["name"] = ChatProviders.All.FirstOrDefault(p => p.App == f)?.Name ?? apps.FirstOrDefault(a => Family(a.Value) == f)?.Label ?? task.AppName,
                    ["models"] = f != family ? new JsonArray() : new JsonArray(models.Select(m => (JsonNode)new JsonObject
                    {
                        ["id"] = m.Id, ["name"] = m.Name, ["efforts"] = new JsonArray(m.Efforts.Select(e => (JsonNode)JsonValue.Create(e)).ToArray())
                    }).ToArray())
                }).ToArray()),
                ["accounts"] = new JsonArray(apps.Where(a => Family(a.Value) == family).Select(a => (JsonNode)new JsonObject { ["id"] = AccountId(a.Value), ["name"] = a.Label }).ToArray()),
                ["locked"] = !item.CanChooseAgent, ["note"] = item.AgentNotice, ["loading"] = picker.Busy && !_offered.ContainsKey(task.App)
            };
        }

        /// <summary>What a phone asks for is checked against what is so now, and not against what the list showed a moment ago.</summary>
        private TaskItem? Current(string id)
        {
            _vm.RefreshTasks();
            _tasksChanged = true;
            return _vm.Tasks.FirstOrDefault(t => t.Id == id);
        }

        private string? Changed(bool done)
        {
            _vm.RefreshTasks();
            _tasksChanged = true;
            return done ? null : "conflict";
        }

        public string? PauseQueue(string project, bool paused)
        {
            _vm.RefreshTasks();
            if (_vm.QueueProjects.FirstOrDefault(p => ProjectId(p.Key) == project) is not { } queue) return "not_found";
            if (queue.Held == paused) return null;
            return Changed(queue.CanPause && _host.Agents.SetQueuePaused(queue.Key, paused));
        }

        public string? MoveTask(string project, string id, string neighbor, bool after)
        {
            if (Current(id) is not { } task || _vm.Tasks.All(t => t.Id != neighbor)) return "not_found";
            var line = _vm.Tasks.Where(t => t.Tab == TaskTab.Queue && ProjectId(t.ProjectKey) == project).ToList();
            var at = line.IndexOf(task);
            // Not where the phone has seen it: the order has changed, or one of the two has started.
            if (at < 0 || line.ElementAtOrDefault(after ? at + 1 : at - 1) is not { Movable: true } beside || beside.Id != neighbor || !task.Movable) return "conflict";
            return Changed(_host.Agents.MoveTask(id, neighbor, after));
        }

        public string? SelectDraft(string id, string field, string value)
        {
            if (Current(id) is not { } draft) return "not_found";
            if (!draft.CanSend) return "conflict";
            if (field is "agentId" or "accountId")
            {
                string IdOf(string candidate) => field == "agentId" ? Family(candidate) : AccountId(candidate);
                if (IdOf(draft.App) == value) return Hold();
                if (!draft.CanChooseAgent) return "conflict";
                if (draft.AgentChoices.FirstOrDefault(c => IdOf(c.Account.Value) == value) is not { } other) return "not_found";
                return Changed(_host.Agents.SelectDraftAgent(id, other.Account.Value) == null);
            }
            if (field == "hold") return value.Length == 0 ? Hold() : "bad_message";
            if (_host.Agents.Snapshot().FirstOrDefault(t => t.Id == id) is not { } task || Picker(task) is not { Busy: false } picker) return "busy";
            var model = field == "modelId";
            var offered = _offered[task.App] = picker.Offered;
            var now = Chosen();
            if (model ? offered.All(m => m.Id != value) : offered.FirstOrDefault(m => m.Id == now.Model).Efforts?.Contains(value) != true) return "not_found";
            if (Hold() is { } problem) return problem;
            if (value == (model ? now.Model : now.Effort)) return null;
            picker.Show();
            if (model) picker.Model = picker.Models.First(m => m.Value == value);
            else picker.Effort = picker.Efforts.FirstOrDefault(e => e.Value == value);
            now = Chosen();
            return Changed((model ? now.Model : now.Effort) == value);

            ModelChoice Chosen() => _host.Agents.Snapshot().FirstOrDefault(t => t.Id == id)?.Effective ?? new();
            // Somebody who chooses wants to confirm it. The countdown must not send the draft meanwhile.
            string? Hold()
            {
                _host.Agents.ReviewDraft(id);
                return Changed(_host.Agents.Snapshot().FirstOrDefault(t => t.Id == id) is { CanSend: true, DispatchAt: null, CountdownLeft: null });
            }
        }
    }
}

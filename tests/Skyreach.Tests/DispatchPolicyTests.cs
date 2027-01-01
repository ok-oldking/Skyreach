using System.Text.Json;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

/// <summary>When a task is sent in Smart mode: the decision by itself, and every way that a task can take to an agent.</summary>
public sealed class DispatchPolicyTests : QueuedAgents
{
    private static readonly string[] Needs = ["complete", "details_help", "essentials_missing"];

    private static object Facts(string risk = "safe", string intent = "clear", string requirements = "complete", bool very = false, string words = "") =>
        new { risk, intent, requirements, very_clear = very, target_words = words };

    /// <summary>A new message of the user, which the agent then answers.</summary>
    private static void Say(AgentTasks tasks, string text)
    {
        tasks.BeginTurn();
        tasks.UserSaid(text);
    }

    private static Task<ToolResult> Raw(AgentTasks tasks, string tool, object args) => tasks.CallAsync(tool, Json(args), true, default);

    private async Task<string> Send(AgentTasks tasks, string message, object? facts, string app = "claude", string dispatch = "", string workload = "", string after = "", string continues = "", string chat = "")
    {
        var result = await Raw(tasks, AgentTools.Send, chat.Length > 0
            ? new { chat, app, message, when = "now", summary = message, dispatch, workload, assessment = facts }
            : new { project = _project, app, message, when = "now", summary = message, dispatch, workload, after, continues, assessment = facts });
        Assert.False(result.Error, result.Text);
        return JsonSerializer.Deserialize<JsonElement>(result.Text[(result.Text.LastIndexOf('\n') + 1)..]).Str("id");
    }

    private void Pass(AgentTasks tasks, int seconds)
    {
        for (; seconds > 0; seconds--)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            tasks.CheckPendingDispatches();
        }
    }

    private void Counts(AgentTasks tasks, string id, int seconds) =>
        Assert.Equal((AgentTaskStage.PendingDispatch, _clock.Utc.AddSeconds(seconds)), (View(tasks, id).Stage, View(tasks, id).DispatchAt));

    private static void Waits(AgentTasks tasks, string id) => Assert.Equal((AgentTaskStage.Draft, null), (View(tasks, id).Stage, View(tasks, id).DispatchAt));

    // The decision

    [Fact]
    public void EachCombinationOfFactsHasOneTier()
    {
        foreach (var risky in new[] { false, true })
        foreach (var unclear in new[] { false, true })
        foreach (var needs in Needs)
        foreach (var very in new[] { false, true })
        foreach (var named in new[] { false, true })
        foreach (var held in new[] { false, true })
        foreach (var proposal in new[] { false, true })
        foreach (var revised in new[] { false, true })
        {
            var tier = DispatchPolicy.Decide(new(new(risky, unclear, needs, very, "x"), named, false, held, proposal, revised)).Tier;
            var expected = risky || unclear || needs == "essentials_missing" || held || proposal ? DispatchTier.Manual
                : needs == "details_help" ? DispatchTier.Extended
                : very && named && !revised ? DispatchTier.Immediate
                : DispatchTier.Standard;
            Assert.Equal(expected, tier);
        }
    }

    [Fact]
    public void WithoutAnAssessmentOnlyTheUserSendsAndOnlyASafeLookupStartsAtOnce()
    {
        Assert.Equal(DispatchTier.Manual, DispatchPolicy.Decide(new(null, TargetNamed: true)).Tier);
        Assert.Equal(DispatchTier.Immediate, DispatchPolicy.Decide(new(null, Lookup: true)).Tier);
        Assert.Equal(DispatchTier.Manual, DispatchPolicy.Decide(new(new(true, false, "complete", true, ""), Lookup: true)).Tier);
        Assert.Equal(DispatchTier.Manual, DispatchPolicy.Decide(new(null, Lookup: true, Held: true)).Tier);
    }

    [Theory]
    [InlineData("""{"intent":"clear","requirements":"complete"}""")]
    [InlineData("""{"risk":"low","intent":"clear","requirements":"complete"}""")]
    [InlineData("""{"risk":"safe","intent":"clear"}""")]
    [InlineData("""{"risk":"safe","intent":"clear","requirements":"most"}""")]
    [InlineData("\"safe\"")]
    [InlineData("null")]
    public void AnIncompleteAssessmentIsNone(string json) => Assert.Null(DispatchAssessment.Parse(JsonSerializer.Deserialize<JsonElement>(json)));

    [Theory]
    [InlineData(30, 30, 120)]
    [InlineData(5, 30, 120)] // An automatic choice always leaves at least 30 seconds.
    [InlineData(45, 45, 120)]
    [InlineData(300, 300, 300)]
    public void TheSettingMakesACountdownOnlyLonger(int usual, int standard, int extended)
    {
        Assert.Equal(TimeSpan.FromSeconds(standard), DispatchPolicy.Countdown(DispatchTier.Standard, usual));
        Assert.Equal(TimeSpan.FromSeconds(extended), DispatchPolicy.Countdown(DispatchTier.Extended, usual));
        Assert.Null(DispatchPolicy.Countdown(DispatchTier.Manual, usual));
        Assert.Null(DispatchPolicy.Countdown(DispatchTier.Immediate, usual));
    }

    [Theory]
    [InlineData("claude", "Claude Code", "用 Claude Code", "用 Claude Code 修一下", true)]
    [InlineData("claude", "Claude Code", "claude", "Let CLAUDE fix it", true)]
    [InlineData("codex", "Codex", "Claude", "Let Claude fix it", false)] // Someone else.
    [InlineData("claude", "Claude Code", "Claude", "Fix it", false)] // The user never said that.
    [InlineData("claude", "Claude Code", "", "Let Claude fix it", false)]
    [InlineData(Work, "Claude Code (work)", "Claude", "Let Claude fix it", false)] // This account was picked for them.
    [InlineData(Work, "Claude Code (work)", "Claude work", "Let Claude work do it", true)]
    public void OnlyTheUsersOwnWordsNameAnAgent(string app, string name, string quote, string said, bool named) => Assert.Equal(named, DispatchPolicy.NamesAgent(app, name, quote, said));

    [Theory]
    [InlineData("the login page chat", "Tell the login page chat to go on", true)]
    [InlineData("login", "Fix the login", false)] // A word of the title is not the chat.
    [InlineData("Login page redesign", "Fix it", false)]
    [InlineData("login page redesign", "In Login page redesign, fix it", true)]
    public void OnlyTheUsersOwnWordsNameAChat(string quote, string said, bool named) =>
        Assert.Equal(named, DispatchPolicy.NamesChat("c-123", quote.StartsWith("the") ? "Login page" : "Login page redesign", quote, said));

    // New tasks

    [Fact]
    public async Task AVeryClearTaskForANamedAgentStartsAtOnce()
    {
        await using var tasks = Tasks(Account("claude"));
        Say(tasks, "Let Claude Code rename the button to Save");
        var id = await Send(tasks, "Rename", Facts(very: true, words: "Claude Code"));
        (await RunAsync(1)).Finish();
        Assert.False(View(tasks, id).CanSend);
    }

    [Theory]
    [InlineData("safe", "clear", "complete", 30)]
    [InlineData("safe", "clear", "details_help", 120)]
    [InlineData("risky", "clear", "complete", 0)]
    [InlineData("safe", "unclear", "complete", 0)]
    [InlineData("safe", "clear", "essentials_missing", 0)]
    public async Task ATaskCountsDownOrWaitsForTheUserWhateverItsSize(string risk, string intent, string requirements, int seconds)
    {
        foreach (var workload in new[] { "small", "large" })
        {
            await using var tasks = Tasks(Account("claude"));
            var before = _runs.Count;
            Say(tasks, "Please do it");
            // The agent's wish to start at once has no say.
            var id = await Send(tasks, "Work " + workload, Facts(risk, intent, requirements, very: true), workload: workload, dispatch: "immediate");
            if (seconds == 0)
            {
                Waits(tasks, id);
                Pass(tasks, 400);
                Waits(tasks, id);
                Assert.Equal(before, _runs.Count);
                Assert.True(await tasks.SendDraftAsync(id));
            }
            else
            {
                Counts(tasks, id, seconds);
                Pass(tasks, seconds - 1);
                Assert.Equal(before, _runs.Count);
                Pass(tasks, 1);
            }
            (await RunAsync(before + 1)).Finish();
            await UntilAsync(() => View(tasks, id).Ended != null);
            Pass(tasks, 200);
            Assert.Equal(before + 1, _runs.Count);
        }
    }

    [Fact]
    public async Task WithoutAnAssessmentATaskWaitsForTheUser()
    {
        await using var tasks = Tasks(Account("claude"));
        Say(tasks, "Let Claude do it");
        var id = await Send(tasks, "Work", null, dispatch: "immediate");
        Waits(tasks, id);
        Pass(tasks, 200);
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task WhatTheUserDidNotNameAlwaysCountsDown()
    {
        Left("claude", 80);
        Left(Work, 60);
        await using var tasks = Tasks(Account("claude"), Account(Work));
        // Nobody chose an agent, whatever the quote says.
        Say(tasks, "Fix the typo, Claude would like that");
        Counts(tasks, await Send(tasks, "Automatic", Facts(very: true, words: "Claude"), app: ""), 30);
        // The agent took one by itself.
        Say(tasks, "Fix the typo");
        Counts(tasks, await Send(tasks, "Inferred", Facts(very: true, words: "Claude")), 30);
        Counts(tasks, await Send(tasks, "Unnamed", Facts(very: true)), 30);
        // It was named earlier, for something else.
        Say(tasks, "Let Claude look");
        Say(tasks, "And fix the other typo");
        Counts(tasks, await Send(tasks, "Earlier", Facts(very: true, words: "Claude")), 30);
        // Named, but not this account.
        Say(tasks, "Let Claude fix it");
        Counts(tasks, await Send(tasks, "Other account", Facts(very: true, words: "Claude"), app: Work), 30);
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task AFollowUpStartsAtOnceOnlyInAChatTheUserNamed()
    {
        await using var tasks = Tasks(Account("claude"));
        Say(tasks, "Go on with it");
        var id = await Send(tasks, "Guess", Facts(very: true, words: "Older"), chat: "claude-0");
        Counts(tasks, id, 30);
        Assert.False((await Raw(tasks, AgentTools.Stop, new { id })).Error);
        Say(tasks, "Tell the chat Older to go on");
        await Send(tasks, "Named", Facts(very: true, words: "Older"), chat: "claude-0");
        var run = await RunAsync(1);
        Assert.False(run.New);
        run.Finish();
    }

    [Fact]
    public async Task HoldingATaskForTheUserBeatsEverythingElse()
    {
        await using var tasks = Tasks(Account("claude"));
        Say(tasks, "Prepare something for Claude, I will look at it first");
        var id = await Send(tasks, "Held", Facts(very: true, words: "Claude"), dispatch: "confirm");
        Waits(tasks, id);
        // Neither an edit nor the agent's own change of mind takes that back.
        Assert.False((await Raw(tasks, AgentTools.Steer, new { id, message = "Held, edited", dispatch = "buffered", assessment = Facts() })).Error);
        Waits(tasks, id);
        Say(tasks, "Fine, it can go after the usual time");
        Assert.False((await Raw(tasks, AgentTools.Steer, new { id, dispatch = "buffered", assessment = Facts() })).Error);
        Counts(tasks, id, 30);
    }

    // The queue

    [Fact]
    public async Task ABusyProjectGetsATaskOnlyAfterItsCountdownAndTheQueueHasNone()
    {
        await using var tasks = Tasks(Account("claude"));
        Say(tasks, "Let Claude do the first one");
        await Send(tasks, "First", Facts(very: true, words: "Claude"));
        var first = await RunAsync(1);
        Say(tasks, "And the second one");
        var id = await Send(tasks, "Second", Facts());
        Counts(tasks, id, 30);
        Pass(tasks, 29);
        Counts(tasks, id, 1);
        Pass(tasks, 1);
        Assert.Equal((AgentTaskStage.Queued, null, true), (View(tasks, id).Stage, View(tasks, id).DispatchAt, View(tasks, id).CanEditQueue));
        // What is sent can still be changed, and that starts no countdown.
        Say(tasks, "Make it blue");
        Assert.False((await Raw(tasks, AgentTools.Steer, new { id, message = "Second in blue" })).Error);
        Assert.Equal((AgentTaskStage.Queued, null), (View(tasks, id).Stage, View(tasks, id).DispatchAt));
        Assert.Single(_runs);
        first.Finish();
        Assert.Contains("Second in blue", (await RunAsync(2)).Message);
        _runs.Last().Finish();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkThatFollowsOtherWorkKeepsItsCountdown(bool endsFirst)
    {
        await using var tasks = Tasks(Account("claude"));
        Say(tasks, "Let Claude do the first one, and then the next");
        var first = await Send(tasks, "First", Facts(very: true, words: "Claude"));
        var id = await Send(tasks, "Next", Facts(), after: first);
        Counts(tasks, id, 30);
        if (endsFirst)
        {
            (await RunAsync(1)).Finish("OK\nSKYREACH: done | First complete.");
            await UntilAsync(() => View(tasks, first).Ended != null);
            Counts(tasks, id, 30);
            Assert.Single(_runs);
            Pass(tasks, 30);
        }
        else
        {
            Pass(tasks, 30);
            Assert.Null(View(tasks, id).DispatchAt);
            Assert.Single(_runs);
            (await RunAsync(1)).Finish("OK\nSKYREACH: done | First complete.");
        }
        var next = await RunAsync(2);
        Assert.Contains("Next", next.Message);
        next.Finish();
    }

    [Fact]
    public async Task RiskyWorkDoesNotFollowOtherWorkByItself()
    {
        await using var tasks = Tasks(Account("claude"));
        Say(tasks, "Let Claude build it, and then publish it");
        var first = await Send(tasks, "First", Facts(very: true, words: "Claude"));
        var id = await Send(tasks, "Publish", Facts(risk: "risky"), after: first);
        (await RunAsync(1)).Finish("OK\nSKYREACH: done | First complete.");
        await UntilAsync(() => View(tasks, first).Ended != null);
        Pass(tasks, 200);
        Waits(tasks, id);
        Assert.Single(_runs);
        Assert.True(await tasks.SendDraftAsync(id));
        (await RunAsync(2)).Finish();
    }

    [Fact]
    public async Task ADraftCannotSlipIntoWorkThatWasAlreadySent()
    {
        await using var tasks = Tasks(Account("claude"));
        Say(tasks, "Let Claude do the first one");
        await Send(tasks, "First", Facts(very: true, words: "Claude"));
        await RunAsync(1);
        Say(tasks, "And Claude does this one too");
        var sent = await Send(tasks, "Sent", Facts(very: true, words: "Claude"));
        await UntilAsync(() => View(tasks, sent).Stage == AgentTaskStage.Queued);
        Say(tasks, "And some more");
        var counting = await Send(tasks, "Counting", Facts());
        var risky = await Send(tasks, "Risky", Facts(risk: "risky"));
        foreach (var id in new[] { counting, risky })
            Assert.True((await Raw(tasks, AgentTools.Steer, new { id, group_into = sent, reason = "Same file", dispatch = "immediate" })).Error);
        Counts(tasks, counting, 30);
        Waits(tasks, risky);
        // What only the user sends does not get a countdown from another one either.
        Assert.True((await Raw(tasks, AgentTools.Steer, new { id = risky, group_into = counting, reason = "Same file" })).Error);
        // Together on one card, the more careful request counts.
        var detailed = await Send(tasks, "Detailed", Facts(requirements: "details_help"));
        Assert.False((await Raw(tasks, AgentTools.Steer, new { id = detailed, group_into = counting, reason = "Same file" })).Error);
        Counts(tasks, counting, 120);
        Assert.False((await Raw(tasks, AgentTools.Steer, new { id = counting, group_into = risky, reason = "Same file" })).Error);
        Pass(tasks, 200);
        Waits(tasks, risky);
        Assert.Single(_runs);
    }

    // Changes before it is sent

    [Fact]
    public async Task TheAgentCannotSendOrLoosenADraftUntilTheUserSpeaksAgain()
    {
        await using var tasks = Tasks(Account("claude"));
        Say(tasks, "Delete the old backups");
        var id = await Send(tasks, "Delete", Facts(risk: "risky"));
        Assert.True((await Raw(tasks, AgentTools.Steer, new { id, dispatch = "immediate" })).Error);
        Assert.False((await Raw(tasks, AgentTools.Steer, new { id, message = "Delete them", assessment = Facts() })).Error);
        Waits(tasks, id);
        Say(tasks, "Only list them, delete nothing");
        Assert.False((await Raw(tasks, AgentTools.Steer, new { id, message = "List them", assessment = Facts() })).Error);
        Counts(tasks, id, 30);
        Say(tasks, "Send it");
        Assert.False((await Raw(tasks, AgentTools.Steer, new { id, dispatch = "immediate" })).Error);
        Assert.Contains("List them", (await RunAsync(1)).Message);
        _runs.Last().Finish();
        Pass(tasks, 200);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task AnEditIsJudgedAnew()
    {
        await using var tasks = Tasks(Account("claude"));
        Say(tasks, "Improve the page");
        var id = await Send(tasks, "Improve", Facts(requirements: "details_help"));
        Counts(tasks, id, 120);
        Pass(tasks, 50);
        // With the details it is clear, but a changed draft never starts at once, not even for a named agent.
        Say(tasks, "Claude should make the title blue");
        Assert.False((await Raw(tasks, AgentTools.Steer, new { id, message = "Blue title", assessment = Facts(very: true, words: "Claude") })).Error);
        Counts(tasks, id, 30);
        Pass(tasks, 10);
        // Another summary changes nothing about the work, so only the time starts again.
        Say(tasks, "Call it Title");
        Assert.False((await Raw(tasks, AgentTools.Steer, new { id, summary = "Title" })).Error);
        Counts(tasks, id, 30);
        Say(tasks, "And publish it");
        Assert.False((await Raw(tasks, AgentTools.Steer, new { id, message = "Blue title, and publish it" })).Error);
        Waits(tasks, id);
        Assert.False((await Raw(tasks, AgentTools.Steer, new { id, assessment = Facts(risk: "risky") })).Error);
        Pass(tasks, 200);
        Waits(tasks, id);
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task TheLongCountdownPausesForSpeechAndStartsAfterTheReply()
    {
        await using var tasks = Tasks(Account("claude"));
        Say(tasks, "Improve the page");
        tasks.HoldCountdowns(CountdownHold.Reply);
        var id = await Send(tasks, "Improve", Facts(requirements: "details_help"));
        Pass(tasks, 300);
        Assert.Equal((null, TimeSpan.FromSeconds(120), false), (View(tasks, id).DispatchAt, View(tasks, id).CountdownLeft, View(tasks, id).CountdownPaused));
        tasks.HoldCountdowns(CountdownHold.None);
        Pass(tasks, 50);
        tasks.HoldCountdowns(CountdownHold.Speech);
        Pass(tasks, 300);
        Assert.Equal((TimeSpan.FromSeconds(70), true), (View(tasks, id).CountdownLeft, View(tasks, id).CountdownPaused));
        tasks.HoldCountdowns(CountdownHold.None);
        Pass(tasks, 69);
        Assert.Empty(_runs);
        Pass(tasks, 1);
        (await RunAsync(1)).Finish();
    }

    [Fact]
    public async Task ACancelledCountdownAndASentOneNeverSendAgain()
    {
        await using var tasks = Tasks(Account("claude"));
        Say(tasks, "Do both");
        var (cancelled, sent) = (await Send(tasks, "Cancelled", Facts()), await Send(tasks, "Sent", Facts()));
        Assert.False((await Raw(tasks, AgentTools.Stop, new { id = cancelled })).Error);
        Assert.True(await tasks.SendDraftAsync(sent));
        Assert.False(await tasks.SendDraftAsync(sent));
        Assert.False(await tasks.SendDraftAsync(cancelled));
        (await RunAsync(1)).Finish();
        Pass(tasks, 200);
        Assert.Contains("Sent", Assert.Single(_runs).Message);
    }

    [Fact]
    public async Task AfterARestartOnlyTheUserSendsWhatWasNotSentYet()
    {
        string id;
        await using (var tasks = Tasks(Account("claude")))
        {
            Say(tasks, "Do it");
            id = await Send(tasks, "Work", Facts());
            Pass(tasks, 25);
        }
        await using var later = Tasks(Account("claude"));
        later.Start();
        Pass(later, 300);
        Waits(later, id);
        // The agent still needs the user for it.
        Assert.True((await Raw(later, AgentTools.Steer, new { id, dispatch = "immediate" })).Error);
        Assert.Empty(_runs);
        Assert.True(await later.SendDraftAsync(id));
        (await RunAsync(1)).Finish();
    }

    // The other settings

    [Fact]
    public async Task TheOtherSettingsDoNotAskForFacts()
    {
        await using var tasks = Tasks(Account("claude"));
        tasks.ConfirmationMode = TaskConfirmation.Always;
        Say(tasks, "Let Claude do it");
        var id = await Send(tasks, "Always", Facts(very: true, words: "Claude"));
        Waits(tasks, id);
        Assert.False((await Raw(tasks, AgentTools.Stop, new { id })).Error);
        tasks.ConfirmationMode = TaskConfirmation.Immediate;
        await Send(tasks, "Immediate", null);
        (await RunAsync(1)).Finish();
    }
}

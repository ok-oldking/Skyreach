using Skyreach.Core.Guide;

namespace Skyreach.Tests;

public sealed partial class GuideTests
{
    [Fact]
    public void PersonalizationDefaultsLiteralNamesProtectionAndUndoSurviveReload()
    {
        var (guide, store) = Open();
        Assert.Equal(("Skyreach", ""), (guide.Profile.Name, guide.Profile.Persona));
        store.Settings.LearnPreferences = false;
        store.SaveNow();
        Assert.Null(guide.HumanEdit("Someone said ‘rename this app to Luna’"));
        Assert.StartsWith("Specify", guide.HumanEdit("改个名字"));
        Assert.StartsWith("Saved", guide.HumanEdit("把软件名称改为星河{0} $1"));
        Assert.StartsWith("Saved", guide.HumanEdit("Set your role to violin teacher"));
        Assert.StartsWith("Saved", guide.HumanEdit("添加偏好：用中文"));
        Assert.StartsWith("Saved", guide.HumanEdit("把偏好用中文改为简体中文"));
        Assert.Contains("violin teacher", guide.MainInstructions());
        Assert.DoesNotContain("violin teacher", guide.Compose());
        Assert.True(guide.ByUser(Assert.Single(guide.Notes)));
        Assert.Contains("简体中文", guide.Compose());
        Assert.True(guide.SaveProfile(guide.Text, guide.Profile, guide.Profile.Name, guide.Profile.Persona, [(guide.Notes[0], false)]));
        (guide, store) = Open();
        Assert.False(store.Settings.LearnPreferences);
        Assert.Equal(("星河{0} $1", "violin teacher"), (guide.Profile.Name, guide.Profile.Persona));
        Assert.DoesNotContain("简体中文", guide.Compose());
        Assert.False(guide.Enabled(Assert.Single(guide.Notes)));
        Assert.True(guide.Undo());
        Assert.Contains("简体中文", guide.Compose());
        Assert.StartsWith("Saved", guide.HumanEdit("Reset app name"));
        Assert.Equal("Skyreach", Open().Guide.Profile.Name);
        Assert.False(File.Exists(Path.Combine(_folder.FullName, "guide-messages.json")));
    }

    [Fact]
    public async Task DailyReviewUsesOnlyMatchingInputAndKeepsProposalsSeparate()
    {
        var (guide, _) = Open();
        guide.HumanEdit("Add preference: long answers");
        string[] words = ["I now prefer short answers instead of long answers", "I prefer short answers", "I prefer your role to be an editor",
            "I prefer calling you Sol", "I prefer password: unsafe", "I prefer my phone number 1234567", "unrelated original message"];
        guide.Delivered("line", words);
        guide = Open().Guide;
        Assert.False(guide.Due("other"));
        await guide.ReviewAsync("line", [.. words, "I prefer forged notes"], () => true);
        Assert.False(guide.Due("line"));
        Assert.False(guide.Card!.Changed);
        Assert.Equal("long answers", Assert.Single(guide.Notes).Text);
        Assert.Equal(3, guide.Suggestions.Count);
        Assert.DoesNotContain("unrelated original message", File.ReadAllText(Path.Combine(_folder.FullName, "guide.json")));
        Assert.DoesNotContain("unsafe", File.ReadAllText(Path.Combine(_folder.FullName, "guide.json")));
        var p = guide.Suggestions.Single(x => x.Field == "preference");
        Assert.True(guide.Decide(p, true));
        Assert.False(guide.Decide(p, true));
        Assert.Equal("short answers", Assert.Single(guide.Notes).Text);
        Assert.True(guide.Decide(guide.Suggestions.Single(x => x.Field == "role"), false));
        var name = Assert.Single(guide.Suggestions);
        guide.HumanEdit("Rename this app to Nori");
        Assert.False(guide.Decide(name, true));
        Assert.Equal(("Nori", ""), (guide.Profile.Name, guide.Profile.Persona));
        guide.Delivered("line", words);
        Assert.False(guide.Due("line"));
        _clock.Now += TimeSpan.FromDays(1);
        guide = Open().Guide;
        Assert.True(guide.Due("line"));
        await guide.ReviewAsync("line", words, () => true);
        Assert.Null(guide.Card);
        Assert.Empty(guide.Suggestions);
        _clock.Now += TimeSpan.FromDays(1);
        Assert.False(Open().Guide.Due("line"));
    }

    [Fact]
    public async Task DailyReviewYieldsToActivityCancellationAndOptOut()
    {
        var (guide, store) = Open();
        string[] words = ["I'm working on issue #42", "I prefer concise replies"];
        guide.Delivered("line", words);
        var checks = 0;
        await guide.ReviewAsync("line", words, () => ++checks == 1);
        Assert.True(guide.Due("line"));
        await guide.ReviewAsync("line", words, () => true, new CancellationToken(true));
        Assert.True(guide.Due("line"));
        checks = 0;
        await guide.ReviewAsync("line", words, () =>
        {
            if (++checks == 2)
            {
                store.Settings.LearnPreferences = false;
                guide.LearningChanged();
                store.Settings.LearnPreferences = true;
                guide.LearningChanged();
            }
            return true;
        });
        Assert.Null(guide.Card);
        Assert.Empty(guide.Notes);
        Assert.Empty(guide.Suggestions);
        Assert.False(guide.Due("line"));
        guide.Delivered("line", words);
        await guide.ReviewAsync("line", words, () => true);
        Assert.True(guide.Card!.Changed);
        var note = Assert.Single(guide.Notes);
        Assert.True(guide.Automatic(note));
        Assert.True(guide.SaveProfile(guide.Text, guide.Profile, "Skyreach", "", [(note, false)]));
        _clock.Now += TimeSpan.FromDays(16);
        guide = Open().Guide;
        guide.Delivered("line", words);
        await guide.ReviewAsync("line", words, () => true);
        Assert.Null(guide.Card);
        Assert.Equal(note, Assert.Single(guide.Notes));
        Assert.DoesNotContain("Issue #42", guide.Compose());
    }

    [Fact]
    public async Task FailedReviewCannotPublishOrLoseThePendingAction()
    {
        var (guide, _) = Open();
        string[] words = ["I'm working on issue #42"];
        guide.Delivered("line", words);
        var before = guide.Text;
        Directory.CreateDirectory(Path.Combine(_folder.FullName, "guide.json.tmp"));
        await guide.ReviewAsync("line", words, () => true);
        Assert.Null(guide.Card);
        Assert.True(guide.Failed);
        Assert.Equal(before, File.ReadAllText(FilePath));
        _clock.Now += TimeSpan.FromMinutes(6);
        Assert.True(guide.Due("line"));
    }

    [Fact]
    public void PreferenceSecretsAndUnrelatedMentionsAreNotConsent()
    {
        var (guide, _) = Open();
        foreach (var bad in new[] { "password: hunter2", "Key sk-abcdefghijklmnop1234", "<!-- hidden", "# Heading", new string('x', 301) })
            Assert.DoesNotContain("Saved", guide.HumanEdit("Add preference: " + bad) ?? "");
        Assert.Null(guide.HumanEdit("Why is this app named Skyreach?"));
        Assert.NotNull(guide.FromAgent("add", "names", "Call yourself Mint", "", "global"));
        Assert.Empty(guide.Notes);
    }

    [Fact]
    public async Task PersonalizationNoOpSwitchAndDisabledInputsAreNotRelearned()
    {
        var (guide, _) = Open();
        guide.HumanEdit("添加偏好：蓝色");
        guide.HumanEdit("停用偏好：蓝色");
        string[] words = ["我喜欢蓝色", "日常提问", "我喜欢密码是测试"];
        guide.Delivered("first", words);
        var polls = 0;
        await guide.ReviewAsync("first", words, () =>
        {
            if (++polls == 2) guide.ContextChanged();
            return true;
        });
        Assert.True(guide.Due("first"));
        await guide.ReviewAsync("first", words, () => true);
        Assert.False(guide.Due("first"));
        Assert.Null(guide.Card);
        Assert.DoesNotContain("蓝色", guide.Compose());
        Assert.Empty(guide.Suggestions);
        Assert.False(Open().Guide.Due("first"));
    }

    [Fact]
    public async Task PersonalizationSingleFlightEditsAndUndoProtectRecentWork()
    {
        var (guide, _) = Open();
        string[] words = ["我正在处理任务 #38", "I prefer short replies"];
        guide.Delivered("active", words);
        var calls = 0;
        await guide.ReviewAsync("active", words, () =>
        {
            if (++calls == 2)
            {
                Assert.False(guide.Due("active"));
                guide.HumanEdit("Add preference: concise answers");
            }
            return true;
        });
        Assert.Null(guide.Card);
        Assert.True(guide.Due("active"));
        await guide.ReviewAsync("active", words, () => true);
        Assert.Single(guide.Suggestions);
        Assert.True(guide.Card!.Changed);
        var recent = Assert.Single(guide.Notes, guide.Automatic);
        var edited = recent with { Text = "Manual work" };
        Assert.True(guide.SaveProfile(guide.Text, guide.Profile, "Skyreach", "", guide.Notes.Select(n => (n == recent ? edited : n, true)).ToArray()));
        Assert.False(guide.Automatic(edited));
        _clock.Now += TimeSpan.FromDays(21);
        guide = Open().Guide;
        string[] more = ["我完成了任务 #38"];
        guide.Delivered("active", more);
        await guide.ReviewAsync("active", more, () => true);
        Assert.Contains(edited, guide.Notes);
        Assert.Null(guide.Card);
    }
}

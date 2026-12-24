using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

public class CodexVoicePickerTests
{
    private static readonly CodexSpeaker Maple = new("maple", "Maple", "English (United States)",
        new Uri("https://persistent.oaistatic.com/voice/previews/maple.en.m4a"));
    private static readonly CodexSpeaker Spruce = new("orbit", "Spruce", "English (United States)", null);

    [Theory]
    [InlineData("zh", "maple", "maple,wutong,yulan,faro,vale,orbit")]
    [InlineData("zh", "yulan", "yulan,wutong,faro,vale,maple,orbit")]
    [InlineData("en", "wutong", "wutong,vale,maple,orbit,faro,yulan")]
    [InlineData("en", "missing", "vale,maple,orbit,faro,wutong,yulan")]
    public void SelectedVoicePrecedesInterfaceLanguageAndKeepsAccountOrder(string language, string selected, string expected)
    {
        var list = new CodexVoiceList(selected, [
            new("faro", "Faro", "Spanish (Argentina)", null),
            new("vale", "Vale", "English (United Kingdom)", null),
            new("wutong", "Wutong", "Mandarin Chinese", null),
            Maple, Spruce,
            new("yulan", "Yulan", "Mandarin Chinese", null)
        ]);
        Assert.Equal(expected.Split(','), list.InDisplayOrder(language).Select(v => v.Id));
    }

    [Fact]
    public async Task OpeningAndPreviewingDoNotWriteToTheAccountAndLeavingStopsAudio()
    {
        var requests = new List<string?>();
        var played = new List<Uri>();
        var picker = new CodexVoicePicker((_, select, _) =>
        {
            requests.Add(select);
            return Task.FromResult(new CodexVoiceList(select ?? Maple.Id, [Maple, Spruce]));
        }, (url, cancel) =>
        {
            played.Add(url);
            return Task.Delay(Timeout.Infinite, cancel);
        });
        Assert.Empty(requests);
        picker.SetActive(true);
        Assert.Equal(Maple, picker.Selected);
        Assert.True(picker.CanPreview);
        var preview = picker.PreviewCommand.ExecuteAsync(null);
        Assert.True(picker.Previewing);
        picker.SetActive(false);
        await preview.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(picker.Previewing);
        Assert.Equal(Maple.Preview, Assert.Single(played));
        Assert.Null(Assert.Single(requests));
    }

    [Fact]
    public async Task SelectionWritesOnceAndRefreshReflectsExternalChanges()
    {
        var requests = new List<string?>();
        var picker = new CodexVoicePicker((_, select, _) =>
        {
            requests.Add(select);
            return Task.FromResult(new CodexVoiceList(select ?? Maple.Id, [Maple, Spruce]));
        }, (_, _) => throw new InvalidOperationException());
        picker.SetActive(true);
        picker.Selected = Spruce;
        Assert.Equal(Spruce, picker.Selected);
        Assert.Equal(Spruce, picker.Speakers[0]);
        Assert.False(picker.CanPreview);
        await picker.RefreshAsync();
        Assert.Equal(Maple, picker.Selected);
        Assert.Equal(Maple, picker.Speakers[0]);
        Assert.Equal([null, "orbit", null], requests);
    }

    [Fact]
    public void FailedChangeRestoresConfirmedVoiceWithoutAnotherWrite()
    {
        var writes = 0;
        var picker = new CodexVoicePicker((_, select, _) =>
        {
            if (select == null) return Task.FromResult(new CodexVoiceList("maple", [Maple, Spruce]));
            writes++;
            throw new IOException();
        }, (_, _) => Task.CompletedTask);
        picker.SetActive(true);
        picker.Selected = Spruce;
        Assert.Equal(Maple, picker.Selected);
        Assert.True(picker.Failed);
        Assert.Equal(1, writes);
    }
}

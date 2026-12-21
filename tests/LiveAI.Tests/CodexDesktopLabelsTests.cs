using LiveAI.Core.Voice;

namespace LiveAI.Tests;

public class CodexDesktopLabelsTests
{
    [Theory]
    [InlineData("Read aloud", "Stop reading aloud", "Loading audio…", "You said:", "ChatGPT said:")]
    [InlineData("朗读", "停止朗读", "正在加载音频…", "你说：", "ChatGPT 说：")]
    [InlineData("朗讀", "停止朗讀", "正在載入音訊…", "你說：", "ChatGPT 說：")]
    [InlineData("Lire à voix haute", "Arrêter la lecture à voix haute", "Chargement de l’audio…", "Vous avez dit\u00a0:", "ChatGPT a dit\u202f:")]
    public void EachLabelHasExactlyOneMeaningInEveryLanguage(string play, string stop, string loading, string user, string assistant)
    {
        Func<string?, bool>[] checks = [CodexDesktopLabels.IsPlay, CodexDesktopLabels.IsStop, CodexDesktopLabels.IsLoading,
            CodexDesktopLabels.IsUserHeading, CodexDesktopLabels.IsAssistantHeading];
        string[] names = [play, stop, loading, user, assistant];
        for (var i = 0; i < names.Length; i++)
            Assert.Equal(checks[i], Assert.Single(checks, check => check(names[i])));
        Assert.All(checks, check => { Assert.False(check(null)); Assert.False(check("Copy")); });
    }

    [Fact]
    public void ProjectChatListsUseTheProjectNameInEachLanguage()
    {
        var names = CodexDesktopLabels.ProjectChats("LiveAI");
        Assert.Contains("Chats in LiveAI", names);
        Assert.Contains("LiveAI 中的聊天", names);
        Assert.Contains("LiveAI 中的對話", names);
    }
}

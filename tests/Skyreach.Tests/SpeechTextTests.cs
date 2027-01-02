using Skyreach.Core.Voice;

namespace Skyreach.Tests;

/// <summary>Cases carried over from the Python app's test_app.py and test_audiocpp.py.</summary>
public class SpeechTextTests
{
    [Theory]
    [InlineData("坦克 D P S 和 D P S 的 D P S 对比一下差了多少？嗯， W C L 上。", "坦克 DPS 和 DPS 的 DPS 对比一下差了多少？嗯， WCL 上。")]
    [InlineData("用A I写代码", "用AI写代码")]
    [InlineData("the U S A and G P T 4", "the USA and GPT 4")]
    [InlineData("How much vitamin C I take", "How much vitamin C I take")]
    [InlineData("Plan B I'm sure", "Plan B I'm sure")]
    [InlineData("Is A Big deal, X Ray", "Is A Big deal, X Ray")]
    public void SpelledAbbreviationsAreJoined(string heard, string expected) =>
        Assert.Equal(expected, SpeechText.JoinSpelledLetters(heard));

    [Fact]
    public void WaitsForACompleteSentence()
    {
        const string text = "First sentence. Second sentence is still";
        var (sentences, consumed) = SpeechText.CompletedSentences(text, final: false);
        Assert.Equal(["First sentence."], sentences);
        Assert.Equal("Second sentence is still", text[consumed..]);

        (sentences, consumed) = SpeechText.CompletedSentences("Second sentence is done", final: true);
        Assert.Equal(["Second sentence is done"], sentences);
        Assert.Equal("Second sentence is done".Length, consumed);
    }

    [Fact]
    public void BlankLinesSplitTablesWithoutPunctuation()
    {
        const string text = "传统团本合剂（持续2小时）\n合剂\n\t效果\n\n超级能量合剂\n\t+150法伤\n\n"
                            + "海加尔山还有四种新增合剂，同样持续2小时。\n\n泰坦合剂\n\t+1200生命";
        var (sentences, consumed) = SpeechText.CompletedSentences(text, final: false);
        Assert.Equal(["传统团本合剂（持续2小时）\n合剂\n\t效果", "超级能量合剂\n\t+150法伤", "海加尔山还有四种新增合剂，同样持续2小时。"], sentences);
        Assert.Equal("泰坦合剂\n\t+1200生命", text[consumed..]);

        (sentences, _) = SpeechText.CompletedSentences(text, final: true);
        Assert.Equal(4, sentences.Count);
        Assert.Equal("泰坦合剂\n\t+1200生命", sentences[^1]);
    }

    [Fact]
    public void ChineseSentencesNeedNoSpaceAfterPunctuation()
    {
        const string text = "打开 https://github.com/WowUp/WowUp/releases。下载 2.24.0-beta 的 Setup.exe！“装好了吗？”重新打开";
        var (sentences, consumed) = SpeechText.CompletedSentences(text, final: false);
        Assert.Equal(["打开 https://github.com/WowUp/WowUp/releases。", "下载 2.24.0-beta 的 Setup.exe！", "“装好了吗？”"], sentences);
        Assert.Equal("重新打开", text[consumed..]);
    }

    [Theory]
    [InlineData("It costs 3.5 dollars. Next", new[] { "It costs 3.5 dollars." })]
    [InlineData("It costs 3.", new string[0])]
    public void NumbersAreNotSentenceEnds(string text, string[] expected) =>
        Assert.Equal(expected, SpeechText.CompletedSentences(text, final: false).Sentences);

    [Fact]
    public void KeyIgnoresSpacingAndBullets() =>
        Assert.Equal(SpeechText.Key("- Hello  world."), SpeechText.Key("Hello world."));

    [Theory]
    [InlineData("Black Lotus 黑莲花\n\t8金\n\t★★★★★", "Black Lotus黑莲花，8金。")]
    [InlineData("**注意两张图纸需要单独购买：**瑟银零件在铁炉堡买", "注意两张图纸需要单独购买：瑟银零件在铁炉堡买。")]
    [InlineData("厚重的石头（Dense Stone）×88", "厚重的石头88。")]
    [InlineData("安戈洛环形山三座水晶塔（Northern / Eastern / Western Crystal Pylon）的坐标如下，直接按顺时针清过去最顺路：", "安戈洛环形山三座水晶塔的坐标如下，直接按顺时针清过去最顺路。")]
    [InlineData("北部水晶塔（Northern Crystal Pylon）：马绍尔营地东边高坡上", "北部水晶塔：马绍尔营地东边高坡上。")]
    [InlineData("艾萨拉 (Azshara) 悬崖，去菲拉斯萨兰纳尔（89.6，46.4）交任务（记得组队）", "艾萨拉悬崖，去菲拉斯萨兰纳尔交任务。")]
    [InlineData("Meet (quickly) at the inn (second floor).", "Meet at the inn.")]
    [InlineData("（仅括号内容）", "")]
    [InlineData("30～35级", "30到35级。")]
    [InlineData("225–300 推荐冲级路线", "225到300推荐冲级路线。")]
    [InlineData("你现在 49 级，差 1 级到 50 级找 High Priestess Laurena 即可。", "你现在49级，差1级到50级找 High Priestess Laurena即可。")]
    [InlineData("注意： 拿到奖励后） 推进后续：", "注意：拿到奖励后）推进后续。")]
    [InlineData("戒律10／神圣31／暗影0，劳瑞娜 / High Priestess Laurena，输入 /trade，进度3/3", "戒律10，神圣31，暗影0，劳瑞娜，High Priestess Laurena，输入 /trade，进度3/3。")]
    [InlineData("魔暴龙护手 + 魔暴龙皮护腿，自身全属性 +50，坐骑速度＋3%", "魔暴龙护手加魔暴龙皮护腿，自身全属性加50，坐骑速度加百分之三。")]
    [InlineData("「附魔盾牌－次级格挡」", "「附魔盾牌，次级格挡」。")]
    [InlineData("Flash Heal（快速治疗）：✅\nRenew（恢复）：❌", "Flash Heal：可以，Renew：不行。")]
    [InlineData("✅ Twilight Mementos. 🔥", "Twilight Mementos.")]
    [InlineData("①先清小怪 ②打尾王", "1、先清小怪，2、打尾王。")]
    [InlineData("要求>50且<60，误差±2，10÷2≠6", "要求大于50且小于60，误差正负2，10除以2不等于6。")]
    [InlineData("<|emotion:elation|>你现在49 级", "<|emotion:elation|>你现在49级。")]
    [InlineData("안녕하세요 저는 49 레벨입니다.", "안녕하세요 저는 49 레벨입니다.")]
    [InlineData("Level 35-42", "Level 35 to 42.")]
    [InlineData("好的～", "好的。")]
    [InlineData("～100金", "约100金。")]
    [InlineData("Hi-Explosive Bomb", "Hi-Explosive Bomb.")]
    [InlineData("调试器已连接 — 等待聊天页面", "调试器已连接，等待聊天页面。")]
    [InlineData("加基森 → 藏宝海湾", "加基森到藏宝海湾。")]
    [InlineData("- 40金：黑莲花", "40金：黑莲花。")]
    [InlineData("≥35级", "大于等于35级。")]
    [InlineData("★★★★★", "")]
    [InlineData("Hello.", "Hello.")]
    public void PrepareForTtsMatchesThePythonApp(string input, string expected) =>
        Assert.Equal(expected, SpeechText.PrepareForTts(input));

    [Theory]
    [InlineData("en-US", "我会按你的要求直接处理 OK-WW 的 #1996 和 #2008", "我会按你的要求直接处理 OK WW的一九九六号和二零零八号。")]
    [InlineData("zh-CN", "Fix OK-WW #1996 and #2008.", "Fix OK WW number 1996 and number 2008.")]
    [InlineData("zh", "OK-Script 3.0.39", "OK Script三点零点三九。")]
    [InlineData("en", "OK-Script 3.0.39", "OK Script three point zero point thirty-nine.")]
    [InlineData("en", "已发布 OK-Script v3.00.039，修复 #2008。", "已发布 OK Script三点零零点零三九，修复二零零八号。")]
    [InlineData("zh", "Update My-Tool V10.0.39 and v2.01.00.", "Update My Tool ten point zero point thirty-nine and two point zero one point zero zero.")]
    [InlineData("zh", "版本 v12.10.109.0 和 v3.09", "版本一二点一零点一零九点零和三点零九。")]
    [InlineData("en", "PR #1996已合并，#2008号待处理。", "PR一九九六号已合并，二零零八号待处理。")]
    [InlineData("zh", "OK-WW", "OK WW.")]
    [InlineData("en", "OK-Script", "OK Script.")]
    public void SentenceLanguageOverridesVoiceAndProjectNamesAreNeutral(string language, string input, string expected) =>
        Assert.Equal(expected, SpeechText.PrepareForTts(input, language));

    [Theory]
    [InlineData("zh", "0% / 12.5 % / 100％", "百分之零，百分之十二点五，百分之一百。")]
    [InlineData("en", "0%, 12.5 ％, 100 %", "zero percent, twelve point five percent, one hundred percent.")]
    [InlineData("en", "剩余 88.7%，约 231 分钟后重置", "剩余百分之八十八点七，约231分钟后重置。")]
    [InlineData("zh", "The iPhone is at 12.50%.", "The iPhone is at twelve point five zero percent.")]
    [InlineData("en", "MCP 已完成 0.05％ 和 10%", "MCP已完成百分之零点零五和百分之十。")]
    [InlineData("zh", "进度 110% 和 101%", "进度百分之一百一十和百分之一百零一。")]
    [InlineData("en", "3 小时 45 分钟", "3小时45分钟。")]
    [InlineData("zh", "Codex (pro) · GPT-6 · High · 5 分钟前", "Codex pro，GPT 6，High，5分钟前。")]
    [InlineData("en", "时间 13:32，日期 2027-01-01", "时间13点32分，日期二零二七年1月1日。")]
    [InlineData("zh", "At 13:32 on 2027-01-01", "At thirteen thirty-two on January 1, 2027.")]
    [InlineData("zh", "13:32", "13点32分。")]
    [InlineData("en", "Clock: 13:32", "Clock: thirteen thirty-two.")]
    [InlineData("en", "1 ms or 1 FPS", "1 millisecond or 1 frame per second.")]
    [InlineData("zh", "2–4 人日，3–5 人周", "2到4人日，3到5人周。")]
    [InlineData("en", "2–4 person-days, 3–5 person-weeks", "2 to 4 person-days, 3 to 5 person-weeks.")]
    [InlineData("zh", "1,686 项测试，3/4 通过", "1,686项测试，4项中3项通过。")]
    [InlineData("en", "1,686 tests, 4/4 passed", "1,686 tests, 4 out of 4 passed.")]
    [InlineData("zh", "0 → 80 → 140", "0到80到140。")]
    [InlineData("en", "0 → 80 → 140", "0 to 80 to 140.")]
    [InlineData("en", "分辨率 1920×1080，29.8 FPS 和 450 ms", "分辨率1920乘1080，29.8帧每秒和450毫秒。")]
    [InlineData("zh", "1920×1080, 29.8 FPS and 450 ms", "1920 times 1080, 29.8 frames per second and 450 milliseconds.")]
    public void SpeaksPercentagesAndReportValues(string language, string input, string expected) =>
        Assert.Equal(expected, SpeechText.PrepareForTts(input, language));

    [Theory]
    [InlineData("2 项任务更新", "两项任务更新")]
    [InlineData("2项任务更新", "两项任务更新")]
    [InlineData("2\u3000项待处理，2\t个进行中", "两项待处理，两个进行中")]
    [InlineData("2 个定时任务已错过时间", "两个定时任务已错过时间")]
    [InlineData("还有2个任务、2 条消息，已重试2次", "还有两个任务、两条消息，已重试两次")]
    [InlineData("有2 次手动重置可用，2 分钟后重置", "有两次手动重置可用，两分钟后重置")]
    [InlineData("每2天，2 小时2分钟，2 分 2 秒", "每两天，两小时两分钟，两分 两秒")]
    [InlineData("2行日志，2/2 通过", "两行日志，两项中两项 通过")]
    [InlineData("耗时2 ms，2.2 ms，2毫秒", "耗时两毫秒，2.2毫秒，两毫秒")]
    [InlineData("仅2 FPS，丢了2 帧", "仅两帧每秒，丢了两帧")]
    public void SpeaksChineseQuantitiesInBothReaders(string input, string spoken)
    {
        Assert.Equal(spoken, SpeechText.Pronounce(input, "en"));
        Assert.Equal(spoken.Replace(" ", "") + "。", SpeechText.PrepareForTts(input, "en"));
    }

    [Theory]
    [InlineData("第2项、第 2 项、第2个、第 2 次、第 1/2 次")]
    [InlineData("12项、22项、02项、2月、2号、2.5个、1.2项、2点、2分")]
    [InlineData("任务A2项、task-2项、v2个、编号 2 项、版本：2项、ID 2 条")]
    [InlineData("任务ID: 2 项、版本号 2 个、序号2行、2.5")]
    [InlineData("1～2项、1 – 2 个、1 / 2 次、1×2行")]
    [InlineData("二项式、2项式、二次方、2次方、2次函数、第二项、十二个")]
    [InlineData("2 task updates, 2 minutes, 2 retries.")]
    [InlineData("日本語の2行です。한국어 2초")]
    public void PreservesNonQuantitiesAndOtherLanguages(string text) =>
        Assert.Equal(text, SpeechText.Pronounce(text, "zh"));

    [Fact]
    public void QuantitiesDoNotRewriteProtectedOrGeneratedNumbers() =>
        Assert.Equal("第2项，二号，版本一点二点二，百分之二，2项，两项。",
            SpeechText.PrepareForTts("第 2 项，#2，版本 v1.2.2，2%，`2项`，2 项"));

    [Theory]
    [InlineData("第 2 ms，2 ms，1～2 项", "第2毫秒，两毫秒，1到2项。")]
    [InlineData("2 个任务，2月2号，第 2 个版本，12项，22 项", "两个任务，2月2号，第2个版本，12项，22项。")]
    [InlineData("2 task updates in 2 ms.", "2 task updates in 2 milliseconds.")]
    public void KeepsNumberContextThroughCleanup(string text, string expected) =>
        Assert.Equal(expected, SpeechText.PrepareForTts(text, "zh"));

    [Theory]
    [InlineData("C# C#123 #topic #12abc #2027年 ##1996")]
    [InlineData("IP 192.168.1.1, 127.0.0.1:8080, 10.0.0.0/8")]
    [InlineData("color: #123456, #fff, #1a2b3c")]
    [InlineData("x = 10 % 3, y = 8%2, 5 % n, %PATH%, %20")]
    [InlineData("3.14, 3/4, 3.0, 42, 2027.01.01, 2027-02-30")]
    [InlineData("ratio 10:12, 23:59:59, 25:00, 1:2, 8/12")]
    [InlineData("iPhone AEC MCP TTS UTF-8 well-known read-only")]
    [InlineData("v3.0.39.zip path/3.0.39/file abc3.0.39")]
    [InlineData("const version = \"3.0.39\";")]
    [InlineData("日本語の v3.0.39 は 12%")]
    public void AmbiguousAndUnrelatedTokensStayLiteral(string input) =>
        Assert.Equal(input, SpeechText.Pronounce(input, "en"));

    [Theory]
    [InlineData("## 1996 tests", "1996 tests.")]
    [InlineData("See https://example.org/OK-WW/v3.0.39?q=12%20#1996 for details.", "See for details.")]
    [InlineData("- **Fix** [#1996](https://github.com/demo/demo/issues/1996).", "Fix number 1996.")]
    [InlineData("Keep `#1996 v3.0.39 12% OK-WW` literal.", "Keep #1996 v3.0.39 12% OK-WW literal.")]
    [InlineData("Before ```\n#1996 v3.0.39 12%\n``` after.", "Before after.")]
    public void SkipsMarkdownNoiseAndProtectsCode(string input, string expected) =>
        Assert.Equal(expected, SpeechText.PrepareForTts(input, "en"));
}

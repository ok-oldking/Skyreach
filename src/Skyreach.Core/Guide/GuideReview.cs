using System.Text.RegularExpressions;

namespace Skyreach.Core.Guide;

internal static partial class GuideReview
{
    internal const int MostChanges = 20;

    [GeneratedRegex(@"\b(?:sk|ghp|gho|github_pat|xox[bp]|AKIA)[-_A-Za-z0-9]{12,}|(?=[A-Za-z0-9_+=]*\d)(?=[A-Za-z0-9_+=]*[A-Za-z])[A-Za-z0-9_+=]{32,}|(?:password|passwd|密码|口令|cdk|api[ _-]?key|token|secret|密钥|验证码)\s*(?:is|是|为|[:：=])\s*\S+", RegexOptions.IgnoreCase)]
    internal static partial Regex Secret();

    // Closed grammar for automatic writes. Free text is only ever a proposal.
    internal static GuideProposal? Extract(string words)
    {
        var text = words.Trim().TrimEnd('.', '。');
        if (text.Length is 0 or > 160 || Secret().IsMatch(text) || DispatchRules.In(text) ||
            Regex.IsMatch(text, @"[<>\r\n@/\\?？""]|https?:|password|token|secret|address|phone|passport|social security|credit card|bearer|private key|passcode|verification code|验证码|家庭地址|邮箱|护照|密码|密钥|住址|手机|电话|身份证|银行卡|\d{6}", RegexOptions.IgnoreCase)) return null;
        Match Read(string pattern) => Regex.Match(text, @"\A(?:" + pattern + @")\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (Read(@"(I(?:'m| am) working on |I finished |I completed |I closed |我正在处理|我正在做|我已完成|我完成了|我关闭了)(issue|PR|task|问题|任务|拉取请求)\s*#([1-9][0-9]{0,4})") is { Success: true } work)
        {
            var kind = work.Groups[2].Value.ToLowerInvariant() switch
            {
                "pr" or "拉取请求" => "PR",
                "task" or "任务" => "Task",
                _ => "Issue"
            };
            var finished = Regex.IsMatch(work.Groups[1].Value, "finished|closed|completed|完成|关闭", RegexOptions.IgnoreCase);
            return new("recent", kind + " #" + work.Groups[3].Value, finished ? "done" : "open", "");
        }
        if (Read(@"(?:I prefer calling (?:this app|you) |我更喜欢叫你)(.+)") is { Success: true } name && name.Groups[1].Length <= 64)
            return new("name", "", name.Groups[1].Value, "You mentioned a preferred name.");
        if (Read(@"(?:I prefer your role to be |我更希望你的角色是)(.+)") is { Success: true } role)
            return new("role", "", role.Groups[1].Value, "You described a preferred role.");
        if (Read(@"(?:I now prefer |我现在更喜欢)(.+?)(?: instead of |而不是)(.+)") is { Success: true } updated)
            return new("preference", updated.Groups[2].Value, updated.Groups[1].Value, "You described a change in preference.");
        if (Read(@"(?:I (?:usually |always )?prefer |From now on,? |Please always |My preference is |我(?:通常|一直|更)?(?:偏好|喜欢)|以后请|我习惯|我希望以后|我的偏好是)(.+)") is { Success: true } preference)
            return new("preference", "", preference.Groups[1].Value, "You expressed a preference in this conversation.");
        return null;
    }
}

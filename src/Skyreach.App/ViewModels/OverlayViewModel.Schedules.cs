using System.Globalization;
using Skyreach.Core.Chat;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Localization;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.ViewModels;

/// <summary>Starts scheduled tasks while Skyreach is open. Those for other chats are tasks like any other. Those for this chat are sent here.</summary>
public sealed partial class OverlayViewModel
{
    private const int ScheduleSeconds = 5;
    private static readonly TimeSpan InUse = TimeSpan.FromMinutes(1);
    private int _scheduleTicks;
    // The task of the scheduled run that this chat works on now.
    private string? _scheduledRun;

    /// <summary>Once a second. The clock is compared again and again, so sleep needs no special care.</summary>
    private void TickSchedules()
    {
        if (++_scheduleTicks % ScheduleSeconds == 0 && !InSetup) CheckSchedules();
    }

    internal void CheckSchedules()
    {
        var free = Session != null && IsConnected && IsSettled && _scheduledRun == null;
        if (_host.Agents.CheckSchedules(IdleTime() < InUse, free) is { } due) RunHere(due);
        // Results from before the start are held back for a moment, and questions raise no event.
        else DeliverReport();
    }

    private void RunHere(DueRun due)
    {
        Log.Info($"Scheduled task {due.Schedule.Id} starts in the main chat");
        var id = _host.Agents.BeginHere(due, Session!.Id, ConversationTitle, () => Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (_scheduledRun != null) Stop(); }), () => ReplyText);
        // First, so that a message that fails at once ends the run too.
        _scheduledRun = id;
        RevealRequested?.Invoke();
        StartReply(new ChatRequest(Session.Id, _host.Agents.MessageHere(due, id), []) { Report = true });
    }

    /// <param name="problem">Null when the reply was completed.</param>
    private void EndScheduledRun(string? problem, bool sent = true, bool certain = true)
    {
        if (_scheduledRun is not { } id) return;
        _scheduledRun = null;
        _host.Agents.EndHere(id, problem, ReplyText, sent, certain);
    }

    /// <summary>A time in a few words, such as "today 09:00".</summary>
    internal static string When(DateTimeOffset time, DateTime now)
    {
        var (local, today) = (time.ToLocalTime().DateTime, now.ToLocalTime().Date);
        var clock = local.ToString("t", Culture);
        return (local.Date - today).Days switch
        {
            0 => T("today {0}", clock), 1 => T("tomorrow {0}", clock), -1 => T("yesterday {0}", clock),
            > 1 and < 7 => $"{local.ToString("dddd", Culture)} {clock}", _ => $"{local.ToString("d", Culture)} {clock}"
        };
    }

    private static CultureInfo? _culture;
    /// <summary>Dates as in Windows, unless Skyreach shows another language.</summary>
    internal static CultureInfo Culture
    {
        get
        {
            var language = Localizer.Instance.Language;
            if (CultureInfo.CurrentCulture.TwoLetterISOLanguageName == language) return CultureInfo.CurrentCulture;
            return _culture?.TwoLetterISOLanguageName == language ? _culture : _culture = CultureInfo.GetCultureInfo(language == "zh" ? "zh-CN" : "en-GB");
        }
    }
}

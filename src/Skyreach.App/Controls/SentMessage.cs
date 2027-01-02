using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Skyreach.Core.Chat;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Controls;

/// <summary>Raised, bubbling, when the user clicks an attached file or folder; the window shows where it is.</summary>
public sealed class AttachmentClickedEventArgs(RoutedEvent routedEvent, Attachment attachment) : RoutedEventArgs(routedEvent)
{
    public Attachment Attachment { get; } = attachment;
}

/// <summary>A message of the user: what they pasted, above a bubble with their words. A long text starts folded.</summary>
public sealed class SentMessage : StackPanel
{
    public static readonly StyledProperty<string?> OriginalTextProperty = AvaloniaProperty.Register<SentMessage, string?>(nameof(OriginalText));
    public string? OriginalText { get => GetValue(OriginalTextProperty); set => SetValue(OriginalTextProperty, value); }
    public static readonly StyledProperty<bool> IsVoiceProperty = AvaloniaProperty.Register<SentMessage, bool>(nameof(IsVoice));
    public bool IsVoice { get => GetValue(IsVoiceProperty); set => SetValue(IsVoiceProperty, value); }
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<SentMessage, string?>(nameof(Text));
    public static readonly StyledProperty<IReadOnlyList<Attachment>?> AttachmentsProperty = AvaloniaProperty.Register<SentMessage, IReadOnlyList<Attachment>?>(nameof(Attachments));
    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public IReadOnlyList<Attachment>? Attachments { get => GetValue(AttachmentsProperty); set => SetValue(AttachmentsProperty, value); }

    public static readonly RoutedEvent<AttachmentClickedEventArgs> AttachmentClickedEvent =
        RoutedEvent.Register<SentMessage, AttachmentClickedEventArgs>("AttachmentClicked", RoutingStrategies.Bubble);

    internal const int FoldedLines = 8;
    // Folding should hide more than a line or two.
    private const int LongLines = 12, CharactersPerLine = 62;

    public SentMessage()
    {
        Spacing = 6;
        MaxWidth = 520;
        HorizontalAlignment = HorizontalAlignment.Right;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty || change.Property == AttachmentsProperty || change.Property == OriginalTextProperty || change.Property == IsVoiceProperty) Build();
    }

    private void Build()
    {
        Children.Clear();
        var attachments = Attachments ?? [];
        if (attachments.Count > 0) AddAttachments(attachments);
        if (Text is { Length: > 0 } text) Children.Add(Bubble(text, IsVoice));
        if (OriginalText is { Length: > 0 } original)
        {
            var mark = new Button { Classes = { "more" }, Content = T("Corrected"), HorizontalAlignment = HorizontalAlignment.Right };
            ToolTip.SetTip(mark, T("Show original transcript"));
            var source = Bubble(original, false);
            source.IsVisible = false;
            mark.Click += (_, _) =>
            {
                source.IsVisible = !source.IsVisible;
                mark.Content = T(source.IsVisible ? "Hide original transcript" : "Corrected");
                ToolTip.SetTip(mark, source.IsVisible ? null : T("Show original transcript"));
            };
            Children.Add(mark);
            Children.Add(source);
        }
        this.FindParentTranscript()?.RefreshSelection();
    }

    private void AddAttachments(IReadOnlyList<Attachment> attachments)
    {
        static WrapPanel Row() => new() { ItemsAlignment = WrapPanelItemsAlignment.End, HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 6, LineSpacing = 6 };
        var (images, others) = (Row(), Row());
        var pasted = new Border { Classes = { "pasted" }, IsVisible = false };
        // One picture is probably what the message is about.
        var size = attachments.Count(a => ChatPictures.Thumbnail(a) != null) == 1 ? new Size(240, 150) : new Size(150, 96);
        foreach (var attachment in attachments)
        {
            var chip = new AttachmentChip { PictureSize = size, Source = attachment };
            if (chip.ShowsPicture)
            {
                ChatPictures.OpensViewer(chip, () => new(() => ChatPictures.Decode(attachment), attachment.Path, attachment.Name) { IsOwned = true });
                images.Children.Add(chip);
                continue;
            }
            var button = new Button { Classes = { "attachment" }, Content = chip };
            Avalonia.Automation.AutomationProperties.SetName(button, attachment.Name);
            button.Click += (_, _) =>
            {
                if (attachment.IsText) Toggle(pasted, attachment);
                else RaiseEvent(new AttachmentClickedEventArgs(AttachmentClickedEvent, attachment));
            };
            others.Children.Add(button);
        }
        foreach (var row in new[] { images, others })
            if (row.Children.Count > 0) Children.Add(row);
        Children.Add(pasted);
    }

    /// <summary>Shows a pasted text below its chip, or hides it again.</summary>
    private static void Toggle(Border pasted, Attachment attachment)
    {
        pasted.IsVisible = !pasted.IsVisible || !ReferenceEquals(pasted.Tag, attachment);
        pasted.Tag = attachment;
        pasted.Child = !pasted.IsVisible ? null : new ScrollViewer
        {
            MaxHeight = 220, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new SelectableTextBlock { Text = attachment.Text, FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 12, 0) },
        };
    }

    private static Border Bubble(string text, bool voice)
    {
        var block = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        Control content = block;
        if (Lines(text) > LongLines)
        {
            block.MaxLines = FoldedLines;
            block.TextTrimming = TextTrimming.CharacterEllipsis;
            var more = new Button { Classes = { "more" }, Content = T("Show all") };
            more.Click += (_, _) =>
            {
                var fold = block.MaxLines == 0;
                block.MaxLines = fold ? FoldedLines : 0;
                more.Content = T(fold ? "Show all" : "Show less");
            };
            content = new StackPanel { Spacing = 4, Children = { block, more } };
        }
        if (voice)
        {
            var icon = new PathIcon
            {
                Classes = { "voice" },
                Data = Application.Current?.FindResource("IconMic") as Geometry,
                Width = 12,
                Height = 12,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4.5, 0, 0),
                IsHitTestVisible = false,
                Focusable = false
            };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 6 };
            row.Children.Add(icon);
            Grid.SetColumn(content, 1);
            row.Children.Add(content);
            content = row;
        }
        return new Border { Classes = { "message" }, HorizontalAlignment = HorizontalAlignment.Right, Child = content };
    }

    /// <summary>About how many lines the text takes. Chinese characters are twice as wide as Latin ones.</summary>
    internal static int Lines(string text) => text.Split('\n').Sum(line => 1 + Math.Max(0, line.Sum(c => c >= 0x2E80 ? 2 : 1) - 1) / CharactersPerLine);
}

/// <summary>Skyreach tells that a task ended: how, which one and where, with its result one click on the card away.</summary>
public sealed class TaskReportCard : Border
{
    public static readonly StyledProperty<DateTime> NowProperty = AvaloniaProperty.Register<TaskReportCard, DateTime>(nameof(Now));
    public DateTime Now { get => GetValue(NowProperty); set => SetValue(NowProperty, value); }
    public static readonly StyledProperty<System.Windows.Input.ICommand?> DismissCommandProperty =
        AvaloniaProperty.Register<TaskReportCard, System.Windows.Input.ICommand?>(nameof(DismissCommand));
    public System.Windows.Input.ICommand? DismissCommand { get => GetValue(DismissCommandProperty); set => SetValue(DismissCommandProperty, value); }
    public static readonly StyledProperty<bool> ListedProperty = AvaloniaProperty.Register<TaskReportCard, bool>(nameof(Listed));
    public bool Listed { get => GetValue(ListedProperty); set => SetValue(ListedProperty, value); }
    public static readonly StyledProperty<ViewModels.UsageFacts?> ListedFactsProperty = AvaloniaProperty.Register<TaskReportCard, ViewModels.UsageFacts?>(nameof(ListedFacts));
    public ViewModels.UsageFacts? ListedFacts { get => GetValue(ListedFactsProperty); set => SetValue(ListedFactsProperty, value); }
    public static readonly StyledProperty<string?> HeadingProperty = AvaloniaProperty.Register<TaskReportCard, string?>(nameof(Heading));
    public static readonly StyledProperty<TaskReport?> TaskProperty = AvaloniaProperty.Register<TaskReportCard, TaskReport?>(nameof(Task));
    public static readonly StyledProperty<System.Windows.Input.ICommand?> CommandProperty = AvaloniaProperty.Register<TaskReportCard, System.Windows.Input.ICommand?>(nameof(Command));
    public static readonly StyledProperty<IReadOnlyList<ViewModels.UsageAgent>?> AgentsProperty = AvaloniaProperty.Register<TaskReportCard, IReadOnlyList<ViewModels.UsageAgent>?>(nameof(Agents));
    public static readonly StyledProperty<System.Windows.Input.ICommand?> UsageCommandProperty = AvaloniaProperty.Register<TaskReportCard, System.Windows.Input.ICommand?>(nameof(UsageCommand));
    /// <summary>The agents with rings. The card shows the one that did the task.</summary>
    public IReadOnlyList<ViewModels.UsageAgent>? Agents { get => GetValue(AgentsProperty); set => SetValue(AgentsProperty, value); }
    public System.Windows.Input.ICommand? UsageCommand { get => GetValue(UsageCommandProperty); set => SetValue(UsageCommandProperty, value); }
    public static readonly StyledProperty<Func<TaskReport, ViewModels.UsageFacts?>?> FactsProperty = AvaloniaProperty.Register<TaskReportCard, Func<TaskReport, ViewModels.UsageFacts?>?>(nameof(Facts));
    /// <summary>Tells what a task used, for the tip of the ring.</summary>
    public Func<TaskReport, ViewModels.UsageFacts?>? Facts { get => GetValue(FactsProperty); set => SetValue(FactsProperty, value); }
    public static readonly StyledProperty<IReadOnlyList<string>?> NeedsProperty = AvaloniaProperty.Register<TaskReportCard, IReadOnlyList<string>?>(nameof(Needs));
    /// <summary>The tasks that need the user now. The card stays in the conversation, and must not go on asking once its task does not. Null when nobody knows.</summary>
    public IReadOnlyList<string>? Needs { get => GetValue(NeedsProperty); set => SetValue(NeedsProperty, value); }
    public static readonly StyledProperty<Func<TaskReport, TaskReport>?> ReviewProperty =
        AvaloniaProperty.Register<TaskReportCard, Func<TaskReport, TaskReport>?>(nameof(Review));
    public Func<TaskReport, TaskReport>? Review { get => GetValue(ReviewProperty); set => SetValue(ReviewProperty, value); }
    private bool _isSettled;
    public static readonly StyledProperty<Action<AgentReport, bool>?> DecideProperty = AvaloniaProperty.Register<TaskReportCard, Action<AgentReport, bool>?>(nameof(Decide));
    public Action<AgentReport, bool>? Decide { get => GetValue(DecideProperty); set => SetValue(DecideProperty, value); }
    private bool IsSettled => Task?.CommandPrompt?.ReviewFinished?.IsCompleted ??
        (Task is { IsPrompt: true } task && Needs is { } needs && !needs.Contains(task.Id));
    /// <summary>The whole report in one line, for one whose task is not known.</summary>
    public string? Heading { get => GetValue(HeadingProperty); set => SetValue(HeadingProperty, value); }
    public TaskReport? Task { get => GetValue(TaskProperty); set => SetValue(TaskProperty, value); }
    /// <summary>Opens the result of <see cref="Task"/>.</summary>
    public System.Windows.Input.ICommand? Command { get => GetValue(CommandProperty); set => SetValue(CommandProperty, value); }

    protected override Type StyleKeyOverride => typeof(Border);

    public TaskReportCard()
    {
        Classes.Add("report");
        HorizontalAlignment = HorizontalAlignment.Stretch;
        AttachedToVisualTree += (_, _) =>
        {
            Instance.LanguageChanged += RefreshLabels;
            RefreshLabels();
        };
        DetachedFromVisualTree += (_, _) => Instance.LanguageChanged -= RefreshLabels;
    }

    private void RefreshLabels()
    {
        Avalonia.Automation.AutomationProperties.SetName(this, T("Skyreach task notification"));
        Build();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TaskProperty && Task?.CommandPrompt is { ReviewFinished: { } finished } prompt)
        {
            if (!finished.IsCompleted) _ = RefreshWhenReadyAsync(prompt, finished);
            if (prompt.Check?.Task is { IsCompleted: false } check) _ = RefreshWhenReadyAsync(prompt, check);
        }
        if (change.Property == NowProperty && Task?.Ended != null && _time != FinishTime(Task)) Build();
        if (change.Property == DismissCommandProperty || change.Property == ListedProperty || change.Property == ListedFactsProperty || change.Property == ReviewProperty || change.Property == HeadingProperty || change.Property == TaskProperty || change.Property == CommandProperty
            || change.Property == AgentsProperty || change.Property == UsageCommandProperty || change.Property == FactsProperty || change.Property == DecideProperty
            || change.Property == NeedsProperty && IsSettled != _isSettled) Build();
    }

    private async System.Threading.Tasks.Task RefreshWhenReadyAsync(AgentReport prompt, System.Threading.Tasks.Task ready)
    {
        await ready;
        if (ReferenceEquals(Task?.CommandPrompt, prompt)) Build();
    }

    private Control WithDecisions(Control header)
    {
        if (Task?.CommandPrompt is not { } prompt || Decide is not { } decide) return header;
        var stack = new StackPanel { Children = { header } };
        if (prompt.Check?.Task is { IsCompletedSuccessfully: true } check)
        {
            var (assessment, automatic) = check.GetAwaiter().GetResult();
            var note = automatic ? T("Automatically approved once after both checks.")
                : assessment == null ? T("Main chat assessment unavailable. Manual review required.")
                : T(assessment.Permits ? "Main chat risk: {0}. Manual review required."
                    : "Main chat did not recommend approval ({0}). Manual review required.", T(assessment.Risk switch
                {
                    "low" => "Low risk", "medium" => "Medium risk", "high" => "High risk", _ => "Critical risk"
                }));
            if (automatic || !_isSettled)
                stack.Children.Add(new TextBlock { Classes = { "caption" }, Text = note, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 0, 10, 6) });
        }
        if (_isSettled) return stack;
        var actions = new WrapPanel { Margin = new Thickness(10, 0, 4, 4) };
        void Add(string label, bool allow)
        {
            var button = new Button { Classes = { "chip" }, Content = label, Margin = new Thickness(0, 0, 6, 6) };
            // Capture the report, never the card's current data context or the latest request for this task.
            button.Click += (_, _) => decide(prompt, allow);
            actions.Children.Add(button);
        }
        Add(T("Approve once"), true);
        Add(prompt.DenialStopsTurn ? T("Deny and stop turn") : T("Deny"), false);
        stack.Children.Add(actions);
        return stack;
    }

    private string _time = "";
    private string FinishTime(TaskReport report) => ViewModels.OverlayViewModel.CompletionTime(report.Ended, Now == default ? DateTime.UtcNow : Now);

    private void Build()
    {
        var task = Task is { IsUnresolved: true } original && Review != null ? Review(original) : Task;
        Classes.Set("done", task is { IsDone: true, Disposition: not ("dismissed" or "transferred" or "archived") });
        Classes.Set("failed", task is { HasFailed: true });
        var settled = _isSettled = IsSettled;
        Classes.Set("stopped", settled || task is { IsStopped: true });
        Classes.Set("needsUser", !settled && task is { IsUnresolved: true, IsWaiting: false } && task.Work?.Owner is null or "user");
        var icon = task switch { null => "IconInfo", _ when settled => "IconCheck", { Disposition: "dismissed" or "transferred" or "archived" } => "IconInfo", { IsDone: true } => "IconCheck", { IsStopped: true } => "IconStop", { IsHere: true } => "IconClock", { IsWaiting: true } => "IconInfo", _ => "IconAlert" };
        var title = task is { Title.Length: > 0 } ? task.Title : Core.Localization.ProductName.Assistant(Heading ?? "");
        var state = T(task switch { null => "Skyreach task notification", { IsPrompt: true } => settled ? "No longer waiting for you" : "Needs you", { IsHere: true } => "Scheduled task", { IsScheduled: true, IsDone: true } => "Scheduled task finished",
            { IsScheduled: true, IsStopped: true } => "Scheduled task stopped", { IsScheduled: true, IsUnverified: true } => "Scheduled task ended without a final answer", { IsUnverified: true } => "Task ended without a final answer",
            { IsScheduled: true, IsUnresolved: true } => "Scheduled task ended with something open", { IsUnresolved: true } or { IsIncomplete: true } => "Task ended with something open", { IsScheduled: true } => "Scheduled task failed", { IsDone: true } => "Task finished", { IsStopped: true } => "Task stopped", _ => "Task failed" });
        if (task?.Disposition != null) state = ViewModels.OverlayViewModel.ReviewedLabel(task);
        if (task?.Work != null) state = ViewModels.OverlayViewModel.OwnerLabel(task.Work.Owner);
        var caption = string.Join(" · ", new[] { state, task?.Project ?? "", task?.App ?? "", task?.Model ?? "", ViewModels.AgentModelPicker.Level(task?.Effort ?? "") }.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.CurrentCultureIgnoreCase));
        var finished = task is { IsPrompt: false, IsHere: false };
        if (finished)
        {
            _time = FinishTime(task!);
            caption = string.Join(" · ", new[] { task!.Project, _time, task.IsIncomplete || task.IsUnresolved ? T("Something is still open") : "" }.Where(p => p.Length > 0));
            title = task.Title.ReplaceLineEndings(" ");
        }
        var canOpen = task != null && (Listed || task.Result.Length > 0 || task.Request.Length > 0);
        // On a card that opens something, a press on the words is a click. A selection of the conversation still includes them.
        var words = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = !canOpen };
        void Add(string kind, string text, int lines) => words.Children.Add(new SelectableTextBlock
        {
            Classes = { kind }, Text = text, TextWrapping = TextWrapping.Wrap, MaxLines = lines, TextTrimming = TextTrimming.CharacterEllipsis
        });
        Add("title", title, finished ? 1 : 3);
        Add("where", caption, finished ? 1 : 2);
        if (!finished && task is { ModelNote.Length: > 0 }) Add("where", task.ModelNote, 3);
        if (!finished && task is { Problem.Length: > 0 }) Add("problem", Skyreach.Core.Localization.UserErrors.Explain(task.Problem, task.App), 3);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 10, Margin = new Thickness(10, 8) };
        row.Children.Add(new Border
        {
            Classes = { "state" }, VerticalAlignment = VerticalAlignment.Center,
            Child = new PathIcon { Data = Application.Current?.FindResource(icon) as Geometry, Width = 12, Height = 12 },
        });
        Grid.SetColumn(words, 1);
        row.Children.Add(words);
        // An old report does not name its agent.
        var agent = Agents?.FirstOrDefault(a => a.Name == task?.App);
        if (agent != null || Listed)
        {
            var room = new Border { Width = (agent == null ? 0 : 30) + (Listed ? 34 : 0), Height = 30 };
            Grid.SetColumn(room, 2);
            row.Children.Add(room);
        }
        if (!canOpen)
        {
            Child = WithDecisions(WithRing(row, agent, 10));
            return;
        }
        var chevron = new PathIcon
        {
            Data = Application.Current?.FindResource("IconChevronDown") as Geometry, Width = 10, Height = 10,
            RenderTransform = new RotateTransform(-90), VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(chevron, 3);
        row.Children.Add(chevron);
        var open = new Button { Classes = { "report" }, CommandParameter = task, Command = Command, Content = row };
        ToolTip.SetTip(open, T((task!.IsDone || task.IsIncomplete || task.IsUnresolved) && task.Result.Length > 0 ? "View result" : "Show details"));
        Avalonia.Automation.AutomationProperties.SetName(open, $"{title}, {caption}");
        Child = WithDecisions(WithRing(open, agent, 30));
    }

    /// <summary>The ring is left of the arrow. It lies over the button that opens the result and not in it, so it does not look like a part to click.</summary>
    private Control WithRing(Control card, ViewModels.UsageAgent? agent, double right)
    {
        if (agent == null && !Listed) return card;
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, right, 0)
        };
        if (Listed && DataContext is ViewModels.TaskItem { CanDismiss: true } item)
        {
            var dismiss = new Button
            {
                Classes = { "icon" }, Command = DismissCommand, CommandParameter = item,
                Content = new PathIcon { Data = Application.Current?.FindResource("IconClose") as Geometry, Width = 10, Height = 10 }
            };
            ToolTip.SetTip(dismiss, item.DismissTip);
            Avalonia.Automation.AutomationProperties.SetName(dismiss, T("Remove from the list"));
            actions.Children.Add(dismiss);
        }
        if (agent != null)
            actions.Children.Add(new UsageRing { Agent = agent, Looking = UsageCommand, Facts = ListedFacts ?? (Task is { } task ? Facts?.Invoke(task) : null) });
        return new Panel { Children = { card, actions } };
    }
}

internal static class TranscriptParent
{
    public static ChatTranscript? FindParentTranscript(this Visual visual) => Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<ChatTranscript>(visual);
}

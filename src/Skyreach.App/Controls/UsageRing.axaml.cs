using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;
using Skyreach.Core.Chat;

namespace Skyreach.App.Controls;

/// <summary>
/// What is used of an agent's account, as a ring. Its tip has a bar for each limit. It only shows, and a click does nothing. With <see cref="TakeOver"/>, or with the
/// link of a global reset or the button for a manual one, a popup takes the place of the tip. It stays open while the mouse moves into it, and opens with Enter as well.
/// </summary>
public partial class UsageRing : UserControl
{
    /// <summary>Without one, or while its limits are not known, there is nothing to see.</summary>
    public static readonly StyledProperty<UsageAgent?> AgentProperty = AvaloniaProperty.Register<UsageRing, UsageAgent?>(nameof(Agent));
    public static readonly StyledProperty<IReadOnlyList<UsageAgent>?> AllProperty = AvaloniaProperty.Register<UsageRing, IReadOnlyList<UsageAgent>?>(nameof(All));
    public static readonly StyledProperty<ICommand?> LookingProperty = AvaloniaProperty.Register<UsageRing, ICommand?>(nameof(Looking));
    public static readonly StyledProperty<UsageFacts?> FactsProperty = AvaloniaProperty.Register<UsageRing, UsageFacts?>(nameof(Facts));

    public static readonly StyledProperty<ICommand?> TakeOverProperty = AvaloniaProperty.Register<UsageRing, ICommand?>(nameof(TakeOver));
    public static readonly StyledProperty<string> ProblemProperty = AvaloniaProperty.Register<UsageRing, string>(nameof(Problem), "");

    public UsageAgent? Agent { get => GetValue(AgentProperty); set => SetValue(AgentProperty, value); }
    /// <summary>The tip tells about all of these instead of only the agent of the ring.</summary>
    public IReadOnlyList<UsageAgent>? All { get => GetValue(AllProperty); set => SetValue(AllProperty, value); }
    /// <summary>The tip opens. Gets the agents that it tells about.</summary>
    public ICommand? Looking { get => GetValue(LookingProperty); set => SetValue(LookingProperty, value); }
    /// <summary>What the tip says about the task or the conversation, above the account.</summary>
    public UsageFacts? Facts { get => GetValue(FactsProperty); set => SetValue(FactsProperty, value); }

    /// <summary>Lets the agent of a button run the main chat.</summary>
    public ICommand? TakeOver { get => GetValue(TakeOverProperty); set => SetValue(TakeOverProperty, value); }
    /// <summary>Why the agent was not changed.</summary>
    public string Problem { get => GetValue(ProblemProperty); set => SetValue(ProblemProperty, value); }

    private static readonly StyledProperty<GlobalReset?> GlobalResetProperty = AvaloniaProperty.Register<UsageRing, GlobalReset?>("GlobalReset");
    private static readonly StyledProperty<bool> OffersResetProperty = AvaloniaProperty.Register<UsageRing, bool>("OffersReset");
    private static readonly StyledProperty<double> UsedProperty = AvaloniaProperty.Register<UsageRing, double>("Used", double.NaN);
    /// <summary>Where the mouse is on the screen, also while it is over neither the ring nor the popup. Set on the window for all its rings.</summary>
    internal static readonly AttachedProperty<Func<(int X, int Y)?>?> MouseProperty =
        AvaloniaProperty.RegisterAttached<UsageRing, Control, Func<(int X, int Y)?>?>("Mouse", inherits: true);

    /// <summary>The ring whose popup is open. There is only one mouse, so there is only one.</summary>
    internal static UsageRing? Current { get; private set; }
    /// <summary>The popup with something to click is open.</summary>
    public bool IsOpen => Sheet.IsOpen;
    internal Border Body => SheetBody;
    private bool HasPopup => SheetBody.Child != null;
    /// <summary>How long the popup stays without the mouse over it or on its way to it.</summary>
    private static readonly TimeSpan Linger = TimeSpan.FromMilliseconds(400);
    private readonly DispatcherTimer _opens = new() { Interval = TimeSpan.FromMilliseconds(200) }, _watches = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private DateTime _heldAt;
    private double _nearest;
    private bool _byKeyboard;

    // Only the header lists every account. Keep the shared list in provider order.
    private IReadOnlyList<UsageAgent> Shown => All?.OrderByDescending(a => a == Agent).ToArray()
        ?? (Agent is { } agent ? [agent] : []);

    public UsageRing()
    {
        InitializeComponent();
        Bind(GlobalResetProperty, CompiledBinding.Create((UsageRing r) => r.Agent!.GlobalReset, this));
        Bind(OffersResetProperty, CompiledBinding.Create((UsageRing r) => r.Agent!.OffersReset, this));
        Bind(UsedProperty, CompiledBinding.Create((UsageRing r) => r.Agent!.RingUsed, this));
        ToolTip.AddToolTipOpeningHandler(Ring, (_, _) => Looking?.Execute(Shown));
        // It also closes by itself, when the ring goes away.
        Sheet.Closed += (_, _) =>
        {
            _byKeyboard = SheetBody.Focusable = false;
            if (Current == this) Current = null;
            ShowRing();
        };
        _opens.Tick += (_, _) => { Open(); Watch(); };
        _watches.Tick += (_, _) => CheckMouse();
        Ring.PointerEntered += (_, _) => { if (HasPopup && !IsOpen) _opens.Start(); };
        Ring.PointerExited += (_, _) => { _opens.Stop(); Watch(); };
        SheetBody.PointerEntered += (_, _) => Watch();
        SheetBody.PointerExited += (_, _) => Watch();
        Ring.Focusable = true;
        Ring.GotFocus += (_, e) =>
        {
            if (e.NavigationMethod != NavigationMethod.Tab) return;
            if (HasPopup) { Open(); _byKeyboard = true; }
            else ToolTip.SetIsOpen(Ring, true);
        };
        Ring.LostFocus += (_, _) =>
        {
            if (!HasPopup) ToolTip.SetIsOpen(Ring, false);
            else Dispatcher.UIThread.Post(() => { if (_byKeyboard && !SheetBody.IsKeyboardFocusWithin) Close(); }, DispatcherPriority.Background);
        };
        Ring.KeyDown += (_, e) =>
        {
            if (!HasPopup || e.Source != Ring || e.Key is not (Key.Enter or Key.Space or Key.Down)) return;
            e.Handled = true;
            Open();
            _byKeyboard = true;
            FocusButton();
        };
        // The header under it would take a press for the start of a drag.
        SheetBody.PointerPressed += (_, e) => e.Handled = true;
        SheetBody.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
        // The keyboard went elsewhere. Not when a button only left because its agent took over.
        SheetBody.LostFocus += (_, _) => Dispatcher.UIThread.Post(() => { if (_byKeyboard && !SheetBody.IsKeyboardFocusWithin) Close(); }, DispatcherPriority.Background);
        Accounts.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is Button { DataContext: GlobalReset reset })
            {
                RaiseEvent(new LinkClickedEventArgs(ReplyView.LinkClickedEvent, reset.Url));
                // It would stay in front of the browser.
                Close();
            }
            if (e.Source is not Button { DataContext: UsageAgent agent } button) return;
            if (button.Classes.Contains("takeOver")) TakeOver?.Execute(agent);
            else if (!_byKeyboard) return;
            // The pressed button makes room for the next step. After the last one, a second Enter must not press another button.
            else if (button.Classes.Contains("confirmReset"))
            {
                SheetBody.Focusable = true;
                SheetBody.Focus();
            }
            else FocusButton();
        });
    }

    /// <summary>An empty ring would look like a limit that nobody has used. It comes once something is known or can be done.</summary>
    private void ShowRing() => Ring.IsVisible = Agent != null &&
        (IsOpen || !double.IsNaN(GetValue(UsedProperty)) || GetValue(OffersResetProperty) || GetValue(GlobalResetProperty) != null);

    internal void Open()
    {
        _opens.Stop();
        if (IsOpen || Agent == null || !Ring.IsEffectivelyVisible) return;
        Looking?.Execute(Shown);
        if (!HasPopup) return;
        Current?.Close();
        Current = this;
        Sheet.IsOpen = true;
    }

    public void Close()
    {
        _opens.Stop();
        _watches.Stop();
        if (!IsOpen) return;
        var back = _byKeyboard && SheetBody.IsKeyboardFocusWithin;
        Sheet.IsOpen = false;
        if (back) Ring.Focus();
    }

    private void Watch()
    {
        if (!IsOpen || _watches.IsEnabled) return;
        (_heldAt, _nearest) = (DateTime.UtcNow, double.PositiveInfinity);
        _watches.Start();
    }

    /// <summary>
    /// Close once the mouse has left both. This looks at where it is instead of counting on the order of the events: the popup is a window of
    /// its own that can touch the ring, and Windows can tell that the mouse left the ring after it has entered the popup.
    /// </summary>
    private void CheckMouse()
    {
        if (_byKeyboard || Ring.IsPointerOver || SheetBody.IsPointerOver) (_heldAt, _nearest) = (DateTime.UtcNow, double.PositiveInfinity);
        else if (IsOnTheWay()) _heldAt = DateTime.UtcNow;
        else if (DateTime.UtcNow - _heldAt >= Linger) Close();
    }

    /// <summary>The mouse is in the gap between both, or has come closer to the popup, however slowly.</summary>
    private bool IsOnTheWay()
    {
        if (GetValue(MouseProperty)?.Invoke() is not { } at || TopLevel.GetTopLevel(SheetBody) == null || TopLevel.GetTopLevel(Ring) == null) return false;
        var (ring, sheet) = (OnScreen(Ring), OnScreen(SheetBody));
        // Moving the selected account can detach the button under a stationary pointer.
        if (sheet.Contains(new PixelPoint(at.X, at.Y))) return true;
        if (at.X >= sheet.X && at.X < sheet.Right && at.Y >= Math.Min(ring.Bottom, sheet.Bottom) && at.Y <= Math.Max(ring.Y, sheet.Y)) return true;
        double x = Math.Max(0, Math.Max(sheet.X - at.X, at.X - sheet.Right)), y = Math.Max(0, Math.Max(sheet.Y - at.Y, at.Y - sheet.Bottom));
        var distance = Math.Sqrt(x * x + y * y);
        if (distance >= _nearest) return false;
        // The first look only tells how far it is.
        var closer = !double.IsInfinity(_nearest);
        _nearest = distance;
        return closer;
    }

    private static PixelRect OnScreen(Visual visual) => new(visual.PointToScreen(default), visual.PointToScreen(new Point(visual.Bounds.Width, visual.Bounds.Height)));

    // An agent to change to comes before what uses a reset and before a link. While there is a question about a reset, its harmless answer comes first.
    private void FocusButton() => Dispatcher.UIThread.Post(() =>
        Accounts.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).OrderBy(b => b.Classes.Contains("cancelReset") ? 0 : b.Classes.Contains("takeOver") ? 1 : b.Classes.Contains("link") ? 3 : 2).FirstOrDefault()?.Focus(NavigationMethod.Tab), DispatcherPriority.Loaded);

    /// <summary>Only a popup lets the mouse in, so it takes the place of the tip while there is something to click, also of one that is open.</summary>
    private void ChooseTip()
    {
        var popup = TakeOver != null || GetValue(GlobalResetProperty) != null || GetValue(OffersResetProperty);
        if (popup == HasPopup) return;
        ToolTip.SetIsOpen(Ring, false);
        Close();
        (TipHost.Content, SheetBody.Child) = (null, null);
        if (popup) SheetBody.Child = Tip;
        else TipHost.Content = Tip;
        ToolTip.SetTip(Ring, popup ? null : TipHost);
        Avalonia.Automation.AutomationProperties.SetControlTypeOverride(Ring, popup ? Avalonia.Automation.Peers.AutomationControlType.Button : Avalonia.Automation.Peers.AutomationControlType.Image);
        if (!popup || !Ring.IsPointerOver) return;
        Open();
        Watch();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Close();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FactsProperty)
        {
            Own.DataContext = Facts;
            Own.IsVisible = Facts != null;
            Avalonia.Automation.AutomationProperties.SetHelpText(Ring, Facts?.Text ?? "");
        }
        if (change.Property == ProblemProperty) (ProblemText.Text, ProblemText.IsVisible) = (Problem, Problem.Length > 0);
        // The time of a global reset has more words.
        if (change.Property == AllProperty || change.Property == GlobalResetProperty) Tip.Width = All != null ? 440 : GetValue(GlobalResetProperty) != null ? 350 : 320;
        if (change.Property == TakeOverProperty || change.Property == GlobalResetProperty || change.Property == OffersResetProperty) ChooseTip();
        if (change.Property == UsedProperty || change.Property == GlobalResetProperty || change.Property == OffersResetProperty) ShowRing();
        if (change.Property != AgentProperty && change.Property != AllProperty) return;
        Ring.DataContext = Agent;
        ShowRing();
        Accounts.ItemTemplate = (IDataTemplate)Resources[All == null ? "OneAccount" : "EveryAccount"]!;
        Accounts.ItemsSource = Shown;
        // Reordering replaces the focused button even when the switch came from outside the popup.
        if (_byKeyboard && IsOpen) FocusButton();
    }
}

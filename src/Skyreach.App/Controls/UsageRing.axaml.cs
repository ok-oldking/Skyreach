using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skyreach.App.ViewModels;

namespace Skyreach.App.Controls;

/// <summary>
/// What is used of an agent's account, as a ring. Its tip has a bar for each limit. It only shows, and a click does nothing. With <see cref="TakeOver"/>, a popup
/// with buttons takes the place of the tip. It stays open while the mouse moves into it, and opens with Enter as well.
/// </summary>
public partial class UsageRing : UserControl
{
    /// <summary>Without one, there is nothing to see.</summary>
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

    /// <summary>The popup with the buttons is open.</summary>
    public bool IsOpen => Sheet.IsOpen;
    internal Border Body => SheetBody;
    private readonly DispatcherTimer _opens = new() { Interval = TimeSpan.FromMilliseconds(200) }, _closes = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _byKeyboard;

    private IReadOnlyList<UsageAgent> Shown => All ?? (Agent is { } agent ? [agent] : []);

    public UsageRing()
    {
        InitializeComponent();
        ToolTip.AddToolTipOpeningHandler(Ring, (_, _) => Looking?.Execute(Shown));
        _opens.Tick += (_, _) => Open();
        _closes.Tick += (_, _) => Close();
        Ring.PointerEntered += (_, _) => { _closes.Stop(); if (TakeOver != null && !IsOpen) _opens.Start(); };
        Ring.PointerExited += (_, _) => Leave();
        SheetBody.PointerEntered += (_, _) => _closes.Stop();
        SheetBody.PointerExited += (_, _) => Leave();
        Ring.KeyDown += (_, e) =>
        {
            if (TakeOver == null || e.Source != Ring || e.Key is not (Key.Enter or Key.Space or Key.Down)) return;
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
            if (e.Source is not Button { DataContext: UsageAgent agent } button) return;
            TakeOver?.Execute(agent);
            if (_byKeyboard && !button.IsVisible) FocusButton();
        });
    }

    internal void Open()
    {
        _opens.Stop();
        _closes.Stop();
        if (IsOpen || Agent == null || !Ring.IsEffectivelyVisible) return;
        Looking?.Execute(Shown);
        Sheet.IsOpen = true;
    }

    public void Close()
    {
        _opens.Stop();
        _closes.Stop();
        if (!IsOpen) return;
        var back = _byKeyboard && SheetBody.IsKeyboardFocusWithin;
        _byKeyboard = false;
        Sheet.IsOpen = false;
        if (back) Ring.Focus(NavigationMethod.Tab);
    }

    private void Leave()
    {
        _opens.Stop();
        if (IsOpen && !_byKeyboard) _closes.Start();
    }

    private void FocusButton() => Dispatcher.UIThread.Post(() =>
        Accounts.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsEffectivelyVisible)?.Focus(NavigationMethod.Tab), DispatcherPriority.Loaded);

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
        if (change.Property == TakeOverProperty && TakeOver != null && SheetBody.Child == null)
        {
            TipHost.Content = null;
            SheetBody.Child = Tip;
            ToolTip.SetTip(Ring, null);
            Ring.Focusable = true;
            Avalonia.Automation.AutomationProperties.SetControlTypeOverride(Ring, Avalonia.Automation.Peers.AutomationControlType.Button);
        }
        if (change.Property != AgentProperty && change.Property != AllProperty) return;
        Ring.DataContext = Agent;
        Ring.IsVisible = Agent != null;
        Tip.Width = All == null ? 320 : 440;
        Accounts.ItemTemplate = (IDataTemplate)Resources[All == null ? "OneAccount" : "EveryAccount"]!;
        Accounts.ItemsSource = Shown;
    }
}

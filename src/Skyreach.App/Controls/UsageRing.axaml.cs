using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Skyreach.App.ViewModels;

namespace Skyreach.App.Controls;

/// <summary>What is used of an agent's account, as a ring. Its tip has a bar for each limit. It only shows, and a click does nothing.</summary>
public partial class UsageRing : UserControl
{
    /// <summary>Without one, there is nothing to see.</summary>
    public static readonly StyledProperty<UsageAgent?> AgentProperty = AvaloniaProperty.Register<UsageRing, UsageAgent?>(nameof(Agent));
    public static readonly StyledProperty<IReadOnlyList<UsageAgent>?> AllProperty = AvaloniaProperty.Register<UsageRing, IReadOnlyList<UsageAgent>?>(nameof(All));
    public static readonly StyledProperty<ICommand?> LookingProperty = AvaloniaProperty.Register<UsageRing, ICommand?>(nameof(Looking));
    public static readonly StyledProperty<UsageFacts?> FactsProperty = AvaloniaProperty.Register<UsageRing, UsageFacts?>(nameof(Facts));

    public UsageAgent? Agent { get => GetValue(AgentProperty); set => SetValue(AgentProperty, value); }
    /// <summary>The tip tells about all of these instead of only the agent of the ring.</summary>
    public IReadOnlyList<UsageAgent>? All { get => GetValue(AllProperty); set => SetValue(AllProperty, value); }
    /// <summary>The tip opens. Gets the agents that it tells about.</summary>
    public ICommand? Looking { get => GetValue(LookingProperty); set => SetValue(LookingProperty, value); }
    /// <summary>What the tip says about the task or the conversation, above the account.</summary>
    public UsageFacts? Facts { get => GetValue(FactsProperty); set => SetValue(FactsProperty, value); }

    private IReadOnlyList<UsageAgent> Shown => All ?? (Agent is { } agent ? [agent] : []);

    public UsageRing()
    {
        InitializeComponent();
        ToolTip.AddToolTipOpeningHandler(Ring, (_, _) => Looking?.Execute(Shown));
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
        if (change.Property != AgentProperty && change.Property != AllProperty) return;
        Ring.DataContext = Agent;
        Ring.IsVisible = Agent != null;
        Tip.Width = All == null ? 320 : 440;
        Accounts.ItemTemplate = (IDataTemplate)Resources[All == null ? "OneAccount" : "EveryAccount"]!;
        Accounts.ItemsSource = Shown;
    }
}

using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Skyreach.App.ViewModels;

namespace Skyreach.App.Controls;

/// <summary>What is used of an agent's account, as a ring. Its tip has a bar for each limit, and a click opens the panel with all agents.</summary>
public partial class UsageRing : UserControl
{
    /// <summary>Without one, there is nothing to see.</summary>
    public static readonly StyledProperty<UsageAgent?> AgentProperty = AvaloniaProperty.Register<UsageRing, UsageAgent?>(nameof(Agent));
    public static readonly StyledProperty<ICommand?> CommandProperty = AvaloniaProperty.Register<UsageRing, ICommand?>(nameof(Command));

    public UsageAgent? Agent { get => GetValue(AgentProperty); set => SetValue(AgentProperty, value); }
    /// <summary>Gets the agent.</summary>
    public ICommand? Command { get => GetValue(CommandProperty); set => SetValue(CommandProperty, value); }

    public static readonly StyledProperty<UsageFacts?> FactsProperty = AvaloniaProperty.Register<UsageRing, UsageFacts?>(nameof(Facts));
    /// <summary>What the tip says about the task or the conversation, above the account.</summary>
    public UsageFacts? Facts { get => GetValue(FactsProperty); set => SetValue(FactsProperty, value); }

    public UsageRing() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CommandProperty) Ring.Command = Command;
        if (change.Property == FactsProperty)
        {
            Own.DataContext = Facts;
            Own.IsVisible = Facts != null;
            Avalonia.Automation.AutomationProperties.SetHelpText(Ring, Facts?.Text ?? "");
        }
        if (change.Property != AgentProperty) return;
        Ring.DataContext = Ring.CommandParameter = Agent;
        Ring.IsVisible = Agent != null;
    }
}

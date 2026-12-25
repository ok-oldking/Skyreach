using Avalonia.Controls;

namespace Skyreach.App.Controls;

/// <summary>The limits of one agent, each with a bar. In the panel and in the tip of a ring.</summary>
public partial class UsageRows : ItemsControl
{
    protected override Type StyleKeyOverride => typeof(ItemsControl);
    public UsageRows() => InitializeComponent();
}

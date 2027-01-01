using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>The mouse over the pet shows nothing, whichever pet it is and whatever is open beside it.</summary>
public partial class CompanionOverlayTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheMouseOverThePetShowsNothing(bool right) => OnStage(async s =>
    {
        var pet = Assert.IsType<PetSprite>(s.Pet);
        // All of this would be there to show.
        (s.Vm.Prompt, s.Vm.ReplyText) = ("Question", "An answer.");
        s.Vm.ShowTaskList([Task_("a", AgentTaskStage.NeedsUser)], Now);
        bool TipOpen() => s.Window.GetVisualDescendants().OfType<Control>().Prepend(s.Window).Any(ToolTip.GetIsOpen);
        Point On(Control control, double x, double y) => control.TranslatePoint(new Point(x, y), s.Window)!.Value;
        async Task HoverPet(string name)
        {
            var before = (s.Vm.IsContentVisible, s.Vm.IsExpanded, s.Vm.ShowTasks, s.Rect, s.PetAt);
            // In and out, and in again for longer than the delay of a tip.
            foreach (var stay in new[] { 0, ToolTip.GetShowDelay(pet) + 100 })
            {
                s.Window.MouseMove(On(pet, 40, 50));
                await s.Point((s.PetAt.X + 40, s.PetAt.Y + 50));
                Assert.True(pet.IsPointerOver, name);
                await Task.Delay(stay);
                await s.Look();
                Assert.False(TipOpen(), name);
                Assert.Equal(before, (s.Vm.IsContentVisible, s.Vm.IsExpanded, s.Vm.ShowTasks, s.Rect, s.PetAt));
                s.Window.MouseMove(new Point(-50, -50));
                Assert.False(pet.IsPointerOver, name);
            }
        }
        try
        {
            foreach (var path in new[] { "", InstallNavigatorCopy() })
            {
                s.Host.Store.Update(settings => settings.PetPath = path);
                await Until(() => pet.PetPath == path);
                await HoverPet($"alone, pet '{path}'");
                Assert.True(s.Window.ShowsOnlyThePet);
                await s.ShowSmall();
                await HoverPet($"small view, pet '{path}'");
                s.Window.ShowFull();
                await Drawn();
                await HoverPet($"full view, pet '{path}'");
                // Other tips still come.
                var button = s.Window.FindControl<Button>("SettingsButton")!;
                s.Window.MouseMove(On(button, button.Bounds.Width / 2, button.Bounds.Height / 2));
                await Until(() => ToolTip.GetIsOpen(button));
                await s.Leave();
                // The other views closed again, and the pet is still quiet.
                await HoverPet($"alone again, pet '{path}'");
            }
            // The right button still opens the menu.
            s.Window.MouseDown(On(pet, 40, 50), MouseButton.Right);
            s.Window.MouseUp(On(pet, 40, 50), MouseButton.Right);
            await Until(() => pet.ContextMenu!.IsOpen);
            pet.ContextMenu!.Close();
        }
        finally { s.Vm.ShowTaskList([], Now); }
    }, right);
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Skyreach.App.Controls;
using Skyreach.Core.Chat;

namespace Skyreach.App.Tests;

/// <summary>The mouse over the pet opens the small view and from there the full one, and the pet has no tip, whichever pet it is.</summary>
public partial class CompanionOverlayTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheMouseOverThePetOpensTheViewsWithoutATip(bool right) => OnStage(async s =>
    {
        var (vm, window) = (s.Vm, s.Window);
        var pet = Assert.IsType<PetSprite>(s.Pet);
        (vm.Prompt, vm.ReplyText) = ("Question", "An answer.");
        vm.ShowTaskList([Task_("a", AgentTaskStage.NeedsUser)], Now);
        bool TipOpen() => window.GetVisualDescendants().OfType<Control>().Prepend(window).Any(ToolTip.GetIsOpen);
        Point On(Control control, double x, double y) => control.TranslatePoint(new Point(x, y), window)!.Value;
        // The mouse of the window and the one of the desktop, on the same place.
        async Task Move(Control control, double x, double y)
        {
            var at = control.PointToScreen(new Point(x, y));
            window.MouseMove(On(control, x, y));
            await s.Point((at.X, at.Y));
        }
        // Over the pet, for longer than the delay of a tip if asked.
        async Task Hover(string name, bool stay = false)
        {
            var home = s.PetAt;
            await Move(pet, 40, 50);
            // The view beside the pet can give it another place in the window.
            await Move(pet, 41, 50);
            Assert.True(pet.IsPointerOver, name);
            if (stay) await Task.Delay(ToolTip.GetShowDelay(pet) + 100);
            await s.Look();
            Assert.False(TipOpen(), name);
            Assert.Equal(home, s.PetAt);
        }
        async Task HoverIdle(string name, bool stay = false)
        {
            Assert.True(window.ShowsOnlyThePet, name);
            await Hover(name, stay);
            Assert.True(vm.IsSmallView && vm.ShowTasks, name);
            Assert.Equal(right, s.Panel.PointToScreen(default).X < s.PetAt.X);
        }
        try
        {
            foreach (var path in new[] { "", InstallNavigatorCopy() })
            {
                s.Host.Store.Update(settings => settings.PetPath = path);
                await Until(() => pet.PetPath == path);
                Assert.Null(ToolTip.GetTip(pet));

                // In, out and in again.
                await HoverIdle($"first, pet '{path}'", stay: true);
                await s.Leave();
                await HoverIdle($"again, pet '{path}'");
                // On to the small view, which opens the full one without a click.
                await Move(s.Panel, s.Panel.Bounds.Width / 2, s.Panel.Bounds.Height / 2);
                Assert.True(vm.IsExpanded);
                await Hover($"full view, pet '{path}'", stay: true);
                Assert.True(vm.IsExpanded);
                // Other tips still come.
                var button = window.FindControl<Button>("SettingsButton")!;
                await Move(button, button.Bounds.Width / 2, button.Bounds.Height / 2);
                await Until(() => ToolTip.GetIsOpen(button));
                await s.Leave();

                // A click on the pet opens the full view directly.
                await HoverIdle($"before the click, pet '{path}'");
                await s.Drag(pet, new Point(40, 50));
                Assert.True(vm.IsExpanded);
                await s.Leave();
            }

            // Dragged out of the small view, the pet opens it again at its new place.
            await HoverIdle("before the drag");
            var before = s.PetAt;
            await s.Put(s.Screen.Width * (right ? 7 : 2) / 8, s.Screen.Height / 2);
            Assert.NotEqual(before, s.PetAt);
            await HoverIdle("after the drag");

            // The right button opens the menu.
            window.MouseDown(On(pet, 40, 50), MouseButton.Right);
            window.MouseUp(On(pet, 40, 50), MouseButton.Right);
            await Until(() => pet.ContextMenu!.IsOpen);
            pet.ContextMenu!.Close();
        }
        finally { vm.ShowTaskList([], Now); }
    }, right);
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Skyreach.Core.Localization;

namespace Skyreach.App.Views;

/// <summary>What the overlay's close button does: "hide" or "quit"; null when cancelled.</summary>
public sealed record CloseChoice(string Action, bool Remember);

/// <summary>Asks whether the close button hides Skyreach to the tray or quits it.</summary>
public partial class CloseChoiceWindow : Window
{
    public CloseChoiceWindow() : this(false) { }

    /// <param name="working">The agent works on a task that ends when Skyreach quits.</param>
    /// <param name="schedules">So many scheduled tasks do not run while Skyreach is closed. 0 to say nothing about them.</param>
    /// <param name="asks">The user has not chosen yet what the close button does.</param>
    public CloseChoiceWindow(bool working, string agent = "Codex", int schedules = 0, bool asks = true)
    {
        InitializeComponent();
        void Refresh()
        {
            if (schedules > 0 && !working)
            {
                if (!asks) Heading.Text = Localizer.T("Scheduled tasks need Skyreach");
                Explanation.Text = (asks ? Localizer.T("Hiding Skyreach keeps shortcuts active. Quitting stops Skyreach and its shortcuts.") + " " : "") + Localizer.T("Active scheduled tasks: {0}. They do not run while Skyreach is closed. Hide it to the tray to keep them going.", schedules);
                SettingsHint.IsVisible = asks;
            }
            if (working)
            {
                Heading.Text = Localizer.T("{0} is still working", agent);
                Explanation.Text = Localizer.T("Quitting now stops its task. Hide Skyreach to let it finish.");
                QuitButton.Content = Localizer.T("Quit anyway");
                Remember.IsVisible = SettingsHint.IsVisible = false;
            }
        }
        Refresh();
        Opened += (_, _) => Localizer.Instance.LanguageChanged += Refresh;
        Closed += (_, _) => Localizer.Instance.LanguageChanged -= Refresh;
        HideButton.Click += (_, _) => Close(new CloseChoice("hide", Remember.IsChecked == true));
        QuitButton.Click += (_, _) => Close(new CloseChoice("quit", Remember.IsChecked == true));
        CancelButton.Click += (_, _) => Close(null);
        CloseButton.Click += (_, _) => Close(null);
        // No title bar: drag the card to move it.
        Card.PointerPressed += (_, e) =>
        {
            if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is null
                && source.FindAncestorOfType<CheckBox>(includeSelf: true) is null)
                BeginMoveDrag(e);
        };
    }
}

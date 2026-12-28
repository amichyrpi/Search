using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseHeldSwitcher(BrowserWindow window, CancellationToken token)
    {
        var start = window.Active;
        ListBox Offers() => VisualChildren(window).OfType<ListBox>().Single(box =>
            AutomationProperties.GetName(box) == "Open tabs");
        async Task Press()
        {
            Check(window.RunShortcut(Key.K, ModifierKeys.Control), "Ctrl+K reaches Switch tab.");
            await Idle(window, token);
        }
        void Release() => window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(window)!, Environment.TickCount, Key.LeftCtrl)
            { RoutedEvent = Keyboard.PreviewKeyUpEvent });

        window.ExecuteCommand("switch");
        await Idle(window, token);
        Check(Offers().SelectedIndex == 0, "The menu selects the most recent other page.");
        await Press();
        Release();
        Check(!window.AddressEditorOpen && window.Active == start, "A fresh Ctrl+K dismisses the menu switcher.");

        await Press();
        Release();
        Check(window.AddressEditorOpen && window.Active == start, "Releasing Ctrl without walking keeps search open.");
        await Press();
        Release();
        Check(!window.AddressEditorOpen && window.Active == start, "A fresh shortcut dismisses the earlier search.");

        await Press();
        Check(Offers().Items.Count >= 2 && Offers().SelectedIndex == 0, "Keyboard search starts on the first offer.");
        await Press();
        Check(Offers().SelectedIndex == 1 && window.Active == start, "A held Ctrl walks the list without committing.");
        window.RunShortcut(Key.Escape, ModifierKeys.None);
        Release();
        await Idle(window, token);
        Check(!window.AddressEditorOpen && window.Active == start, "Releasing after Escape cannot select a stale offer.");
        await Press();
        await Press();
        Release();
        await Idle(window, token);
        Check(!window.AddressEditorOpen && window.Active != start, "Releasing after a walk selects the highlighted tab.");
        window.Select(start!);
        await Idle(window, token);
    }
}

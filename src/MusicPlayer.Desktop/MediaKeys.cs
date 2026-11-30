using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace MusicPlayer.Desktop;

internal static class MediaKeys
{
    public static bool HandleBracket(KeyEventArgs e, PlayerViewModel model, Action<Func<Task>> run)
    {
        if (e.Handled || !model.CanSkip || e.KeyboardDevice.Modifiers != ModifierKeys.None
            || e.OriginalSource is TextBoxBase) return false;
        if (e.Key == Key.OemOpenBrackets) run(model.PreviousAsync);
        else if (e.Key == Key.OemCloseBrackets) run(model.NextAsync);
        else return false;
        e.Handled = true;
        return true;
    }
}

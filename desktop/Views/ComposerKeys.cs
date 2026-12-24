using Avalonia.Controls;
using Avalonia.Input;
using MessengerDesktop.Settings;

namespace MessengerDesktop.Views;

internal static class ComposerKeys
{
    internal static bool IsSend(TextBox input, KeyEventArgs key) =>
        key.Key == Key.Enter &&
        (key.KeyModifiers & (KeyModifiers.Shift | KeyModifiers.Alt)) == 0 &&
        (AppPreferences.Current.SendMode == SendMode.Enter ||
            (key.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0) &&
        !SearchResultKeys.IsComposing(input);
}

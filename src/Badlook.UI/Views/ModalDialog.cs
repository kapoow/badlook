using System;
using System.Threading.Tasks;
using Avalonia.Controls;

namespace Badlook.UI.Views;

internal static class ModalDialog
{
    internal static Task<bool> ShowModalAsync(this Window dialog, Window owner) =>
        ShowAsync(dialog, owner, OperatingSystem.IsLinux() &&
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE")));

    internal static async Task<bool> ShowAsync(Window dialog, Window owner, bool suppressReactivation)
    {
        // On Hyprland, hovering a disabled X11 owner gives it focus. Avalonia then
        // reactivates the dialog and Hyprland warps the pointer back to its centre.
        // Keep ShowDialog's input blocking, but let the compositor manage focus.
        if (!suppressReactivation || owner.PlatformImpl is not { } platform)
            return await dialog.ShowDialog<bool>(owner);

        // Avalonia 12 exposes this property on X11Window but keeps its interface
        // member internal. Fall back to standard dialogs if the backend changes.
        var callback = platform.GetType().GetProperty("GotInputWhenDisabled");
        if (callback?.SetMethod == null || callback.GetValue(platform) is not Action reactivate)
            return await dialog.ShowDialog<bool>(owner);

        callback.SetValue(platform, null);
        try
        {
            return await dialog.ShowDialog<bool>(owner);
        }
        finally
        {
            callback.SetValue(platform, reactivate);
        }
    }
}

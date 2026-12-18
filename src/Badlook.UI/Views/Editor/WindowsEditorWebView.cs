using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;

namespace Badlook.UI.Views.Editor;

/// <summary>
/// Paints the native host while WebView2 starts. NativeWebView's Windows host has no background
/// brush, so showing a fresh editor (on every expand) otherwise flashes black before the first page frame.
/// An Avalonia background cannot paint over this child HWND.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsEditorWebView : NativeWebView.Controls.NativeWebView
{
    private const uint EraseBackground = 0x0014;
    private const uint NonClientDestroy = 0x0082;
    private static readonly SubclassProc PaintBackground = WindowProc;

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        // Avalonia's holder HWND can also be exposed before its WebView child has painted.
        SetBackground(parent.Handle);
        var control = base.CreateNativeControlCore(parent);
        SetBackground(control.Handle);
        return control;
    }

    private static void SetBackground(nint window)
    {
        if (Application.Current?.Resources["SurfaceBrush"] is ISolidColorBrush surface &&
            !GetWindowSubclass(window, PaintBackground, 1, out _))
        {
            var color = surface.Color;
            var brush = CreateSolidBrush((uint)(color.R | color.G << 8 | color.B << 16));
            if (brush != IntPtr.Zero)
            {
                if (SetWindowSubclass(window, PaintBackground, 1, (nuint)brush))
                {
                    // Paint now too: the host is already visible, but WebView2 isn't attached yet.
                    RedrawWindow(window, IntPtr.Zero, IntPtr.Zero, 0x0105); // invalidate, erase, update now
                }
                else
                {
                    DeleteObject(brush);
                }
            }
        }
    }

    private static nint WindowProc(nint window, uint message, nint wParam, nint lParam, nuint id, nuint brush)
    {
        if (message == EraseBackground && GetClientRect(window, out var rect))
        {
            FillRect(wParam, ref rect, (nint)brush);
            return 1;
        }

        if (message == NonClientDestroy)
        {
            RemoveWindowSubclass(window, PaintBackground, id);
            DeleteObject((nint)brush);
        }

        return DefSubclassProc(window, message, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProc(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint window, SubclassProc callback, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowSubclass(nint window, SubclassProc callback, nuint id, out nuint data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint window, SubclassProc callback, nuint id);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern int FillRect(nint deviceContext, ref Rect rect, nint brush);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(nint window, nint rect, nint region, uint flags);

    [DllImport("gdi32.dll")]
    private static extern nint CreateSolidBrush(uint color);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint handle);
}

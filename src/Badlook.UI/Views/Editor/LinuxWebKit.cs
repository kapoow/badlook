using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Badlook.UI.Views.Editor;

/// <summary>
/// What NativeWebView leaves out on Linux, done on its GTK thread:
/// - Focus. It embeds WebKitGTK as a GTK popup window reparented into Avalonia's X11 window,
///   without XEmbed, so GTK never thinks that window has focus and WebKit shows no caret.
///   Focus changes are passed on to GTK here, the way an XEmbed host would.
/// - Keyboard routing. X keeps keyboard focus on Avalonia's window, and then sends keys to whichever
///   child window is under the mouse pointer. Without help, typing only reached the editor while the
///   pointer was over it, and reached the editor instead of a focused Subject field when it was.
///   So X focus moves to the editor's window while it has focus, and keys that still arrive while it
///   doesn't are handed back to Avalonia's window.
/// - Spell checking, which WebKitGTK leaves off unless the app turns it on.
/// </summary>
internal static class LinuxWebKit
{
    // WebKitGTK can leave the embedded X11 editor blank when NVIDIA rejects its GBM
    // buffers. Select WebKit's fallback before GTK starts, preserving explicit overrides.
    public static void ConfigureRenderer()
    {
        const string variable = "WEBKIT_DISABLE_DMABUF_RENDERER";
        var value = Environment.GetEnvironmentVariable(variable);
        if (value == null && File.Exists("/proc/driver/nvidia/version"))
            value = "1";

        // WebKit reads the native environment, which can differ from .NET's after loading .env.
        if (value != null && setenv(variable, value, 0) != 0)
            Console.WriteLine("Could not configure the WebKitGTK renderer");
    }

    [DllImport("libc")]
    private static extern int setenv(string name, string value, int overwrite);

    private const int GdkFocusChange = 12;

    // Dictionaries that aren't installed (hunspell-sv, hunspell-en_us) are skipped by WebKit
    private static readonly string[] SpellCheckingLanguages = ["sv_SE", "en_US"];

    private delegate int GSourceFunc(IntPtr data);

    // Kept alive for the process: GLib calls it from the GTK thread
    private static readonly GSourceFunc Callback = OnIdle;
    private static readonly Lock Gate = new();
    private static readonly Queue<Action> Pending = new();

    // GTK thread only: per editor toplevel, whether it has focus and which Avalonia X11 window hosts it
    private static readonly Dictionary<IntPtr, EditorWindow> Editors = [];
    // Kept alive for the process, like Callback: GTK calls them from its thread
    private static readonly KeyEventHandler KeyHandler = OnKeyEvent;
    private static readonly DestroyHandler Forget = (_, toplevel) => Editors.Remove(toplevel);

    private delegate int KeyEventHandler(IntPtr widget, IntPtr gdkEvent, IntPtr data);

    private delegate void DestroyHandler(IntPtr widget, IntPtr data);

    /// <param name="hostWindow">The Avalonia window's X11 id, which gets the keyboard back on focus out.</param>
    public static void SetFocus(IntPtr webView, IntPtr hostWindow, bool focusIn)
    {
        Post(() => SendFocusChange(webView, hostWindow, focusIn));
    }

    public static void EnableSpellChecking(IntPtr webView)
    {
        Post(() =>
        {
            var context = webkit_web_view_get_context(webView);
            if (context == IntPtr.Zero)
                return;

            webkit_web_context_set_spell_checking_enabled(context, 1);
            var languages = new IntPtr[SpellCheckingLanguages.Length + 1];
            try
            {
                for (var i = 0; i < SpellCheckingLanguages.Length; i++)
                {
                    languages[i] = Marshal.StringToCoTaskMemUTF8(SpellCheckingLanguages[i]);
                }

                webkit_web_context_set_spell_checking_languages(context, languages);
            }
            finally
            {
                foreach (var language in languages)
                {
                    Marshal.FreeCoTaskMem(language);
                }
            }
        });
    }

    private static void Post(Action action)
    {
        if (!OperatingSystem.IsLinux())
            return;

        lock (Gate)
        {
            Pending.Enqueue(action);
        }

        // NativeWebView's GTK thread runs GLib's default main context, so this runs there
        g_idle_add(Callback, IntPtr.Zero);
    }

    private static int OnIdle(IntPtr _)
    {
        while (true)
        {
            Action? action;
            lock (Gate)
            {
                if (!Pending.TryDequeue(out action))
                    return 0;
            }

            try
            {
                action();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"WebKit call failed: {ex.GetType().Name}");
            }
        }
    }

    private static void SendFocusChange(IntPtr webView, IntPtr hostWindow, bool focusIn)
    {
        var toplevel = gtk_widget_get_toplevel(webView);
        var gdkWindow = toplevel == IntPtr.Zero ? IntPtr.Zero : gtk_widget_get_window(toplevel);
        if (gdkWindow == IntPtr.Zero)
            return;

        if (!Editors.TryGetValue(toplevel, out var editor))
        {
            editor = new EditorWindow();
            Editors[toplevel] = editor;
            var keyHandler = Marshal.GetFunctionPointerForDelegate(KeyHandler);
            g_signal_connect_data(toplevel, "key-press-event", keyHandler, toplevel, IntPtr.Zero, 0);
            g_signal_connect_data(toplevel, "key-release-event", keyHandler, toplevel, IntPtr.Zero, 0);
            g_signal_connect_data(toplevel, "destroy", Marshal.GetFunctionPointerForDelegate(Forget), toplevel, IntPtr.Zero, 0);
        }

        editor.HasFocus = focusIn;
        if (hostWindow != IntPtr.Zero)
        {
            editor.HostWindow = hostWindow;
        }

        MoveKeyboardFocus(gdkWindow, editor, focusIn);

        // GdkEventFocus: type (0), window (8), send_event (16), in (18)
        var focusEvent = gdk_event_new(GdkFocusChange);
        Marshal.WriteIntPtr(focusEvent, 8, g_object_ref(gdkWindow));
        Marshal.WriteByte(focusEvent, 16, 1);
        Marshal.WriteInt16(focusEvent, 18, (short)(focusIn ? 1 : 0));
        gtk_widget_send_focus_change(toplevel, focusEvent);
        gdk_event_free(focusEvent);

        if (focusIn)
        {
            gtk_widget_grab_focus(webView);
        }
    }

    private static void MoveKeyboardFocus(IntPtr gdkWindow, EditorWindow editor, bool focusIn)
    {
        var gdkDisplay = gdk_window_get_display(gdkWindow);
        var display = gdk_x11_display_get_xdisplay(gdkDisplay);
        var editorWindow = gdk_x11_window_get_xid(gdkWindow);

        // X refuses focus for a window that isn't showing (a minimized draft), and GDK's default
        // handler would end the app over that error, so trap it
        gdk_x11_display_error_trap_push(gdkDisplay);
        XGetInputFocus(display, out var focused, out _);
        if (focusIn)
        {
            if (gdk_window_is_viewable(gdkWindow) != 0)
            {
                XSetInputFocus(display, editorWindow, RevertToParent, CurrentTime);
            }
        }
        else if (focused == editorWindow && editor.HostWindow != IntPtr.Zero)
        {
            // Only while the editor still has it: never take the keyboard from another app
            XSetInputFocus(display, editor.HostWindow, RevertToParent, CurrentTime);
        }

        gdk_x11_display_error_trap_pop_ignored(gdkDisplay);
    }

    /// <summary>
    /// Keys reaching the editor while it doesn't have focus (the pointer is over it) belong to the
    /// Avalonia control that has focus: send them on to Avalonia's window and keep them from WebKit.
    /// </summary>
    private static int OnKeyEvent(IntPtr widget, IntPtr gdkEvent, IntPtr toplevel)
    {
        if (!Editors.TryGetValue(toplevel, out var editor) || editor.HasFocus || editor.HostWindow == IntPtr.Zero)
            return 0;

        var gdkWindow = gtk_widget_get_window(widget);
        if (gdkWindow == IntPtr.Zero)
            return 0;

        var display = gdk_x11_display_get_xdisplay(gdk_window_get_display(gdkWindow));

        // GdkEventKey: type (0), time (20), state (24), hardware_keycode (48)
        var isPress = Marshal.ReadInt32(gdkEvent, 0) == GdkKeyPress;
        var xEvent = Marshal.AllocHGlobal(XEventSize);
        try
        {
            for (var offset = 0; offset < XEventSize; offset += 8)
            {
                Marshal.WriteInt64(xEvent, offset, 0);
            }

            // XKeyEvent: type (0), display (24), window (32), root (40), time (56), state (80), keycode (84), same_screen (88)
            Marshal.WriteInt32(xEvent, 0, isPress ? XKeyPress : XKeyRelease);
            Marshal.WriteIntPtr(xEvent, 24, display);
            Marshal.WriteIntPtr(xEvent, 32, editor.HostWindow);
            Marshal.WriteIntPtr(xEvent, 40, XDefaultRootWindow(display));
            Marshal.WriteInt64(xEvent, 56, (uint)Marshal.ReadInt32(gdkEvent, 20));
            Marshal.WriteInt32(xEvent, 80, Marshal.ReadInt32(gdkEvent, 24));
            Marshal.WriteInt32(xEvent, 84, (ushort)Marshal.ReadInt16(gdkEvent, 48));
            Marshal.WriteInt32(xEvent, 88, 1);
            var gdkDisplay = gdk_window_get_display(gdkWindow);
            gdk_x11_display_error_trap_push(gdkDisplay);
            XSendEvent(display, editor.HostWindow, 0, isPress ? KeyPressMask : KeyReleaseMask, xEvent);
            gdk_x11_display_error_trap_pop_ignored(gdkDisplay);
        }
        finally
        {
            Marshal.FreeHGlobal(xEvent);
        }

        return 1;
    }

    private sealed class EditorWindow
    {
        public bool HasFocus { get; set; }

        public IntPtr HostWindow { get; set; }
    }

    private const int GdkKeyPress = 8;
    private const int XKeyPress = 2;
    private const int XKeyRelease = 3;
    private const long KeyPressMask = 1;
    private const long KeyReleaseMask = 2;
    private const int RevertToParent = 2;
    private const long CurrentTime = 0;
    private const int XEventSize = 192;

    [DllImport("libglib-2.0.so.0")]
    private static extern uint g_idle_add(GSourceFunc function, IntPtr data);

    [DllImport("libgobject-2.0.so.0")]
    private static extern ulong g_signal_connect_data(
        IntPtr instance, string signal, IntPtr handler, IntPtr data, IntPtr destroyData, int flags);

    [DllImport("libgdk-3.so.0")]
    private static extern IntPtr gdk_window_get_display(IntPtr window);

    [DllImport("libgdk-3.so.0")]
    private static extern IntPtr gdk_x11_display_get_xdisplay(IntPtr display);

    [DllImport("libgdk-3.so.0")]
    private static extern IntPtr gdk_x11_window_get_xid(IntPtr window);

    [DllImport("libgdk-3.so.0")]
    private static extern int gdk_window_is_viewable(IntPtr window);

    [DllImport("libgdk-3.so.0")]
    private static extern void gdk_x11_display_error_trap_push(IntPtr display);

    [DllImport("libgdk-3.so.0")]
    private static extern void gdk_x11_display_error_trap_pop_ignored(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern int XSetInputFocus(IntPtr display, IntPtr window, int revertTo, long time);

    [DllImport("libX11.so.6")]
    private static extern int XGetInputFocus(IntPtr display, out IntPtr window, out int revertTo);

    [DllImport("libX11.so.6")]
    private static extern int XSendEvent(IntPtr display, IntPtr window, int propagate, long eventMask, IntPtr xEvent);

    [DllImport("libX11.so.6")]
    private static extern IntPtr XDefaultRootWindow(IntPtr display);


    [DllImport("libgobject-2.0.so.0")]
    private static extern IntPtr g_object_ref(IntPtr instance);

    [DllImport("libgtk-3.so.0")]
    private static extern IntPtr gtk_widget_get_toplevel(IntPtr widget);

    [DllImport("libgtk-3.so.0")]
    private static extern IntPtr gtk_widget_get_window(IntPtr widget);

    [DllImport("libgtk-3.so.0")]
    private static extern int gtk_widget_send_focus_change(IntPtr widget, IntPtr focusEvent);

    [DllImport("libgtk-3.so.0")]
    private static extern void gtk_widget_grab_focus(IntPtr widget);

    [DllImport("libgdk-3.so.0")]
    private static extern IntPtr gdk_event_new(int type);

    [DllImport("libgdk-3.so.0")]
    private static extern void gdk_event_free(IntPtr gdkEvent);

    [DllImport("libwebkit2gtk-4.1.so.0")]
    private static extern IntPtr webkit_web_view_get_context(IntPtr webView);

    [DllImport("libwebkit2gtk-4.1.so.0")]
    private static extern void webkit_web_context_set_spell_checking_enabled(IntPtr context, int enabled);

    [DllImport("libwebkit2gtk-4.1.so.0")]
    private static extern void webkit_web_context_set_spell_checking_languages(IntPtr context, IntPtr[] languages);
}

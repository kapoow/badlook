# Desktop integration notes

## Done on 2026-12-17

- Blank HTML mail fixed (Outlook/Word layout: a %-width table inside `<div align="center">` was laid out but never
  painted by HtmlRenderer). Workaround in `RemoteContent.WorkAroundRenderer`.
- Remote images on request ("Show images" notice, per message, public internet addresses only via
  `PublicWebClient`) and mailing-list unsubscribe (one-click RFC 8058, web page, or mailto draft). Schema v10 adds
  `list_unsubscribe` / `list_unsubscribe_post`; sync backfills them once for older messages.
- Not yet tried against real servers: an actual one-click unsubscribe, and image loading from real senders.

## Next: Omarchy fit, roughly in order of value

1. **Keyboard navigation implemented.** Press `?` or click the message list's help button for shortcuts.
   `/` focuses search. Enter searches synced mail and F3 finds text in the displayed list. See SEARCH.md.
   Headless tests cover navigation and find. Still check native compose focus and punctuation on a real Swedish keyboard.
2. **Omarchy theme support implemented.** On Linux, Badlook follows
   `~/.local/state/omarchy/current/theme/colors.toml` and the base font size from `~/.config/omarchy/shell.toml`.
   Changes are checked every two seconds. The default elsewhere is light. Tokyo Night checked in offline
   screenshots, live palette application tested headless. Still check a desktop theme switch with WebKit open.
3. **Desktop integration.** A `.desktop` launcher entry (so it shows in the app launcher), registering as the
   `mailto:` handler, and optionally a Hyprland binding (Omamail adds a marked block to
   `~/.config/hypr/bindings.lua` with an undo). An install/update story (ROADMAP Phase 3).
4. **Wayland.** Avalonia runs through XWayland on Hyprland; check sharpness with fractional scaling. The compose
   web view (WebKitGTK) is forced to X11 in `tools/ui/run-app.sh`; check what the real app does on Hyprland.
5. **Mail gaps that show in daily use:** inline `cid:` images (now hidden; could become `data:` URIs at display
   time from stored attachments), IMAP IDLE. See ROADMAP.md.

## Working notes

- .NET 10 SDK is installed system-wide (`dotnet-sdk` from pacman). `dotnet build Badlook.slnx`,
  `dotnet test Badlook.slnx`.
- Screenshots of the real window without touching any server: `dotnet run --project tools/Badlook.Screenshots --
  --out <dir> [state...]` (states listed at the top of its `Program.cs`, including `notices` and `unsubscribe`).
- Headless rendering pitfall: in a hand-rolled Avalonia.Headless probe, `CaptureRenderedFrame()` can keep
  returning a stale frame after later changes. Render on demand with `RenderTargetBitmap.Render(window)` instead.

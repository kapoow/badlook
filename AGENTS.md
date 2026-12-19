# Working on Badlook

Read `HANDOFF.md` at the start of a session if it exists. See [README](README.md) for
setup and [ROADMAP](ROADMAP.md) for priorities. Target .NET 10 and Avalonia 12.

## Architecture

- Each installation has its own SQLite store. The UI reads local data. Remote servers
  are sync sources. Persist changes locally first and retain queued changes on failure.
- Keep domain models, pure logic and interfaces in Core. Keep infrastructure out of Core.
- Sync depends only on Core. Use small services with constructor-injected dependencies.
- Keep MailKit/MimeKit in Mail, SQLite in Storage and system keyring access in Credentials.
- Wire implementations in UI's `ApplicationBootstrapper`. Viewmodels use repositories
  and Sync services. Never connect directly to IMAP, SMTP or CalDAV from the UI.
- Append migrations to `SqliteMigrations.All` with the next version. Never edit a committed migration.
- App preferences belong in `AppSettings` (JSON). Refer to accounts by email address.
  Account-specific settings that disappear with an account can live in SQLite.

## Security

- Resolve passwords through `ICredentialStore`. Never store them in SQLite, settings or logs.
  Keep `.env` local. Only dev flags and the existing one-time account import may read it.
- Require TLS. The local test server may use one explicitly trusted development certificate.
- Sanitize mail with `RemoteContent.PrepareForDisplay` and render only through `MailHtmlView`.
  Bare HTML controls can fetch resources, read local files or launch unsafe links.
- Never execute mail scripts or automatically fetch remote images. Only `RemoteImageService`
  may download images after a user request. Route HTTP requests derived from mail through
  `PublicWebClient` to restrict destinations and avoid cookies and proxies.
- The compose editor runs bundled scripts under its CSP. Clean incoming HTML with DOMPurify.

## UI

- Reuse the palette and style classes in `App.axaml`. Avoid hard-coded colours in views.
- The native compose editor sits above Avalonia content. Hide it when covered by another
  panel. Menus and flyouts in separate windows are safe.
- Use standard folder display names when a role is known. Keep server names as a fallback.

## Development and verification

- Run `dotnet build` and `dotnet test` from the repository root. Cover logic with targeted
  tests. Sync tests use a fake server and temporary SQLite database.
- Never test sending, moving or deleting on real accounts. Use [testmail](tools/testmail/README.md).
  `BADLOOK_DATA_DIR` isolates the database and settings and skips account import. Passwords
  still use the system credential store. Shell variables override `.env`.
- Check UI changes with `dotnet run --project tools/Badlook.Screenshots -- --unread unified folder compose reply`.
  See its Program.cs for states. It uses a database copy without network or keyring access.
  Screenshots may contain real mail. Use `--demo` for shareable images with fictional data.
- Headless compose uses plain text. For native editor checks, run `tools/ui/run-app.sh`
  in the background on the private X display (:99). Use `source tools/ui/ui.sh` for helpers
  and `tools/ui/display.sh --stop` afterward. Never drive the user's desktop (:0).
- After platform-specific changes and before team builds, verify Windows credential storage,
  paths, WebView2 focus, draft restoration and immediate collapse after typing on Windows.
  `. tools/ui/windows.ps1` drives the app there by accessible names; give new controls one.

## Documentation and handoffs

- Keep docs concise. Use Git history for completed work. Avoid feature inventories, session
  logs and information obvious from the code. Add Markdown only when requested or necessary.
- Create a root `HANDOFF.md` only when explicitly requested. Keep it local and never commit it.
- Aim for fewer than 40 lines. Record the objective, agreed decisions, remaining steps and
  only the implementation details or checks needed to resume. Leave out secrets and speculation.
- While the task is unfinished, update the existing handoff in place. Remove completed steps.
  Delete the file when all work it covers is complete and verified.

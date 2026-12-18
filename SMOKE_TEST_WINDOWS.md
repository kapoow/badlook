# Windows smoke test

A short round on Windows for the parts that differ from Linux: the compose editor (WebView2 instead of
WebKitGTK), passwords (Credential Manager instead of the keyring), file locations and window behaviour.
Everything else is the same code on both platforms and covered by the tests.

Run it after platform-specific changes and before handing a build to the team. It uses the test mail
server in WSL, so no real mailbox is touched. Report findings; fix them from the main (WSL) checkout.

## Setup

Needs: Windows 10/11, .NET 10 SDK, git, the WebView2 runtime (part of Windows 10/11; check with
`Get-ItemProperty 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'`).

1. In WSL, start the test server: `tools/testmail/reset.sh`. Windows reaches it through WSL's localhost
   forwarding: `Test-NetConnection localhost -Port 3993` should succeed.
2. Clone the repository to a Windows directory. In PowerShell, set `$repository` to the Git URL
   and `$wslCheckout` to the checkout path copied from WSL with `wslpath -w "$PWD"`.
   ```powershell
   $repository = Read-Host "Repository URL"
   $wslCheckout = Read-Host "Windows path to the WSL checkout"
   git clone $repository badlook
   Set-Location badlook
   ```
3. Copy the local test server's public certificate into the Windows checkout.
   ```powershell
   $ssl = 'tools\testmail\docker-data\ssl'
   New-Item -ItemType Directory -Path $ssl -Force
   Copy-Item (Join-Path $wslCheckout "$ssl\cert.pem") $ssl
   ```
4. Build, test and add the test accounts to a Windows test profile (passwords go to Credential Manager):
   ```powershell
   dotnet build
   dotnet test
   dotnet run tools/testmail/AddTestAccounts.cs
   ```
5. Run the app on that profile:
   ```powershell
   $env:BADLOOK_DATA_DIR = "$PWD\tools\testmail\docker-data\badlook"
   $env:BADLOOK_DEV_TRUSTED_CERT = "$PWD\tools\testmail\docker-data\ssl\cert.pem"
   dotnet run --project src/Badlook.UI
   ```

## Checklist

Write down the commit (`git log -1 --oneline`) and Windows version, then go through these. Mark each
pass/fail and describe failures precisely (what you did, what you expected, what happened; a screenshot helps).

**Start and accounts**
- [ ] The app starts; the console says it uses the data directory and trusts the certificate.
- [ ] Alice and Bob are listed; Sync brings in their folders and the seeded messages, with no errors.
- [ ] Credential Manager (Windows Credentials) shows two "Badlook: ..." entries.
- [ ] Close and restart: syncing works without asking for passwords.

**Reading**
- [ ] The HTML newsletter shows its heading and list; no remote image loads, no script runs.
- [ ] Swedish text (Möte på fredag?) shows correctly in the list and the reader.
- [ ] Attachments: clicking report.txt opens it in the default app; the arrow on numbers.csv saves it with a file picker.

**Compose editor (WebView2)**
- [ ] New message: the formatting toolbar appears and the cursor is in the editor.
- [ ] Typing works with the mouse anywhere in the window (not only over the editor).
- [ ] Bold, italic, underline, bullet and numbered lists, quote and link work, by toolbar and by Ctrl+B / Ctrl+I / Ctrl+U.
- [ ] Typing åäö ÅÄÖ with the keyboard works.
- [ ] With the cursor in Subject and the mouse over the editor, typing goes into Subject.
- [ ] Tab and clicks move between To, Subject and the editor as expected.
- [ ] Spell checking underlines misspelled words (Swedish needs Swedish in Windows' language settings).

**Floating drafts**
- [ ] Minimize, restore and expand a draft; the editor follows and nothing is drawn on top of it wrongly.
- [ ] Expand and collapse repeatedly: the body does not flash black while the native editor starts.
- [ ] Type in an expanded draft and press Esc (or collapse/minimize) at once: nothing typed is lost.
- [ ] With two drafts open, the editor of the one behind an expanded draft doesn't show through.
- [ ] The From picker and the Move menu open over the editor correctly.
- [ ] Esc shrinks an expanded draft.

**Drafts, replies and sending**
- [ ] Type a draft, close it with X, restart the app: it reopens (minimized) with its formatting.
- [ ] The draft is in Alice's Drafts folder after a sync.
- [ ] Reply to Bob's "Möte på fredag?": the original is quoted with its formatting; send with Ctrl+Enter.
- [ ] Forward the newsletter to bob@badlook.test: its heading and list are kept.
- [ ] As Bob (All inboxes), both arrive formatted; the copies are in Alice's Sent folder.

**Acting on mail and settings**
- [ ] Archive, delete (to Trash) and move a message; after a sync they stay where they went.
- [ ] Settings (application menu): change the sync interval; it's saved in the test profile's `settings.json`.
- [ ] Resize the window and panes; with Windows display scaling at 125% or 150% the editor lines up with the draft panel.

## Regression checks

Use the test profile above. Record results with the build under test and keep screenshots and
network traces outside the repository.

- **F1** Close the last window and confirm the application process exits.
- **F2** Check startup sync both with and without the development flag.
- **F3** Check Unicode status messages in the Windows console.
- **F4** Check that UI Automation can identify the compose fields.
- **F5** Monitor connections while opening the seeded newsletter. The tracker must stay blocked
  until the reader explicitly requests images.
- **F6** With focus in Subject, click Bold and type. The text should appear in the body with bold
  formatting. Also test Tab from Subject and the other toolbar buttons.
- **F7** Restart with a formatted draft, restore it at normal size and confirm the body is visible.
  Open a second draft and check that its To field keeps focus while the first editor loads.
- **F8** Try Esc from each field of an expanded draft.
- **F9** Narrow the reader and check that the toolbar remains usable.
- **F10** Expand and collapse a draft several times. Watch for black frames during the transition.
- **F11** Type in an expanded draft and immediately collapse it, minimize it, expand another draft,
  or open a new message. Verify that every character survives each transition.

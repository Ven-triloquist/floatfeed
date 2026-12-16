# FloatFeed

A small floating, see-through RSS/Atom reader widget for Windows.

- **Portable**: one `FloatFeed.exe`, no installer, no admin rights, no .NET install needed.
- **Floats on top** of other windows (toggle with the pin button).
- **Transparent**: background opacity from 0–100%, adjustable live in settings.
- **Your colours**: pick text, accent and background colours (presets or any `#RRGGBB`).
- **Resizable**: drag any edge or corner. Drag the header to move it.
- **Your feeds**: add any RSS or Atom URL, untick a feed to hide it, or remove it.
- Each article shows its source, publish date/time and how long ago it was posted.
- **Hover** an article for a preview card: picture, full date and a longer piece of the text.
- **Click** an article to read it in a **side panel** that docks next to the widget (Ctrl+click opens your
  browser instead; you can switch the default in settings). The panel has:
  - **Reader view** (book icon, on by default): clean text and pictures. If the feed carries the whole
    article it shows instantly; otherwise the page is loaded and simplified.
  - Turn reader view off to see the **original web page** inside the panel.
  - Previous/next article (`Alt+Up` / `Alt+Down`), copy link, open in browser, `Esc` to close.
  - The panel is **anchored** to the widget: it stays on the same side, dragging its header moves the widget
    and panel together, and after you resize it from any edge it settles back beside the widget.
    Untick "Keep the side reader attached" in settings to drag it loose instead (double-click its header to dock it again).
- Read articles are dimmed. Right-click an article for read in panel / open in browser / copy link / mark read.
- Auto-refresh (default every 15 min), `F5` to refresh now, and a feed filter at the top left.
- **Tray icon**: click it to show/hide the widget; right-click for refresh, always-on-top, settings and exit.
  Untick "Show in taskbar" to keep it out of the taskbar entirely.

## Download

Grab the latest `FloatFeed.exe` from the **Releases** page of this repo. Put it in any folder you own
(for example `Documents\FloatFeed`) and double-click it.

Windows SmartScreen may say "Windows protected your PC" because the exe isn't code-signed.
Click **More info → Run anyway**.

## Updates

FloatFeed checks this repo's latest GitHub release shortly after it starts and then every 12 hours
(untick "Check for updates automatically" in settings to stop that; **Check now** still works).
When a newer version is out, a banner appears at the bottom of the widget. Click it to open the
Updates section in settings, then **Download and install**: the new `FloatFeed.exe` downloads in the
background, is checked against the release's SHA-256 checksum, replaces the old exe in the same folder
and restarts. Nothing is left behind: the old exe is deleted when the new one starts. If FloatFeed's
folder isn't writable, the update stops and nothing changes. The x on the banner hides it until the next version.

## Settings

Settings are saved in `FloatFeed.settings.json` **next to the exe**, so you can carry the folder
around on a USB stick. If that folder isn't writable, they go to `%APPDATA%\FloatFeed` instead.

The reader panel uses Microsoft Edge WebView2, which is built into Windows 11 (and installed on most
Windows 10 PCs). Its browser cache lives in `%LOCALAPPDATA%\FloatFeed\WebView2`. Without WebView2 the
panel still shows the text that came with the feed.

"Start with Windows" writes a per-user entry under
`HKCU\Software\Microsoft\Windows\CurrentVersion\Run` (no admin needed). Untick it to remove it.

## Building

Every push to `main` builds the exe with GitHub Actions (`.github/workflows/build.yml`) and publishes
a new release. To build locally you need the .NET 10 SDK:

```
dotnet publish src/FloatFeed/FloatFeed.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

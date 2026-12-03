# FloatFeed

A small floating, see-through RSS/Atom reader widget for Windows.

- **Portable**: one `FloatFeed.exe`, no installer, no admin rights, no .NET install needed.
- **Floats on top** of other windows (toggle with the pin button).
- **Transparent**: background opacity from 0–100%, adjustable live in settings.
- **Your colours**: pick text, accent and background colours (presets or any `#RRGGBB`).
- **Resizable**: drag any edge or corner. Drag the header to move it.
- **Your feeds**: add any RSS or Atom URL, untick a feed to hide it, or remove it.
- Each article shows its source, publish date/time and how long ago it was posted.
- Click an article to open it in your browser. Read articles are dimmed. Right-click for copy link / mark read.
- Auto-refresh (default every 15 min), `F5` to refresh now, and a feed filter at the top left.
- **Tray icon**: click it to show/hide the widget; right-click for refresh, always-on-top, settings and exit.
  Untick "Show in taskbar" to keep it out of the taskbar entirely.

## Download

Grab the latest `FloatFeed.exe` from the **Releases** page of this repo. Put it in any folder you own
(for example `Documents\FloatFeed`) and double-click it.

Windows SmartScreen may say "Windows protected your PC" because the exe isn't code-signed.
Click **More info → Run anyway**.

## Settings

Settings are saved in `FloatFeed.settings.json` **next to the exe**, so you can carry the folder
around on a USB stick. If that folder isn't writable, they go to `%APPDATA%\FloatFeed` instead.

"Start with Windows" writes a per-user entry under
`HKCU\Software\Microsoft\Windows\CurrentVersion\Run` (no admin needed). Untick it to remove it.

## Building

Every push to `main` builds the exe with GitHub Actions (`.github/workflows/build.yml`) and publishes
a new release. To build locally you need the .NET 10 SDK:

```
dotnet publish src/FloatFeed/FloatFeed.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

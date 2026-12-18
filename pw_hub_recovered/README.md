# PW Account Hub — recovered source

This directory contains a best-effort source reconstruction of `Pw.Hub.exe`
1.0.2. It is separate from Game Launcher Bot and from the Game Tools Hub shell.

The C# project was recovered from the managed `Pw.Hub.dll` embedded in the
self-contained .NET application. Lua and JavaScript files were copied from the
open `Scripts` directory distributed with the reference application.

## Important limitations

- This is decompiled code, not the original repository.
- Original comments, solution structure, build scripts and most local variable
  names are unavailable.
- WPF views were recovered as compiled BAML resources and are packaged into the
  WPF-generated resource container. They are usable, but not editable XAML yet.
- Cross-target compilation succeeds with the .NET 8 SDK. Runtime verification
  still requires Windows and the WebView2 Runtime.
- Do not commit generated account databases, cookies, fingerprints, tokens or
  logs. They are excluded by `.gitignore`.

## Recovered stack

- .NET 8 / WPF / x64
- Microsoft WebView2
- Entity Framework Core with SQLite
- NLua and KeraLua
- AvalonEdit
- Markdig
- NotifyIconEx

## Build

On Windows with the .NET 8 SDK:

```powershell
dotnet restore .\src\Pw.Hub.csproj
dotnet build .\src\Pw.Hub.csproj -c Debug
```

The project file now uses NuGet package references instead of temporary paths
to DLLs extracted from the application bundle.

Bundled scripts use lowercase English `snake_case` file names and English code
comments. Russian text is retained only where runtime matching depends on the
Russian labels or responses returned by `pwonline.ru`.

The recovered project currently builds with zero errors and 23 compiler
warnings. Most warnings describe fire-and-forget async calls or unused fields
preserved by decompilation and should be reviewed before feature development.

The unified Windows build publishes this project into `client/PwHub` and launches
it through Game Tools Hub. Bundle updates preserve `pwhub.db`, cookies,
fingerprints, logs, and local `appsettings*.json` files.

Normal runtime logs are written to `PwHub\logs`. Failures before the main logger
starts are appended to `PwHub\logs\startup-error.log`. If the installation
directory is not writable, diagnostics fall back to
`%LOCALAPPDATA%\GameToolsHub\PwHub\logs\startup-error.log`.

The recovered legacy self-updater is intentionally disabled. PW Account Hub
updates are checked and installed only by Game Tools Hub, avoiding a second
PowerShell updater and duplicate elevation prompts.

## Browser isolation and session transfer

`WebCoreBrowser` supports two modes:

- `SeparateProfile` uses an isolated WebView2 user-data folder;
- `InPrivate` enables WebView2 private mode.

Normal account switching uses a stable `SeparateProfile` folder derived from the
account ID. These folders live under
`%LOCALAPPDATA%\GameToolsHub\PwHub\Profiles`, retain complete WebView2 site data
and are not deleted when switching accounts. `WebCoreBrowser` listens for a
WebView2 process failure and replaces the invalid control while retaining the
active profile and allowed page. It records structured failure and recovery
diagnostics in the normal JSONL log, including the process kind, reason, exit
code, Runtime version and crash-report directory, without account data or URLs.

The Hub opens directly into the local workspace. It remembers the last selected
PW account for the Windows user and reopens it if it still exists in the local
database. If several older module profiles have saved selections, select the
desired account once. PW Online can still require a fresh sign-in when a website
session expires.

Opening the module library checks the saved module token and prompts for login
only when needed. Canceling leaves the local workspace open. Module sync, update
checks and module profile features become available after library sign-in.

The Hub first loads PW Online with the selected WebView2 profile. After a
verified login it keeps up to three recent PW cookie snapshots per account in
`Cookies/History`. Windows DPAPI protects new snapshots for the current Windows
user. Earlier `Cookies/<id>.json` files remain unchanged and can serve as a
fallback while the new history fills up.

If a loaded PW page shows a guest, the Hub tries snapshots newest first and
checks the displayed PW account against the saved SiteId. It stops on an account
mismatch or a navigation failure and attempts to restore the previous cookies.
A recognized manual sign-out disables recovery until the next verified sign-in
or import. Expired or revoked sessions can require signing in again.

The daily `logs/YYYY-MM-DD.jsonl` file records recovery results and profile
checks. If that directory is unwritable, logs go to
`%LOCALAPPDATA%\GameToolsHub\PwHub\logs`. The Hub checks Chromium settings JSON
and the SQLite cookies file header before opening an existing profile. On signs
of damage it stops opening the affected profile and leaves its files in place.

The browser extension in `../pw_hub_browser_extension` can transfer an authorized
PW Online session between Chrome or Edge and the selected PW Hub account.
`BrowserSessionBridge` accepts requests only on the IPv4 loopback interface,
requires one-time pairing and a persistent random access token, limits request
sizes, and rejects cookies outside `pwonline.ru` and `pw.mail.ru`.

# Finance for Windows

Native WinUI 3 client for the existing Finance server. The sign-in screen accepts the server's HTTPS origin, username and password. Loopback HTTP is allowed only for interactive development sign-in; those sessions are never saved or restored. Requests do not follow redirects. Windows Credential Manager stores only the HTTPS session cookie and its exact origin, account, session identity and expiry, in one credential local to the current Windows user on this PC. Finance never saves the password. `%LOCALAPPDATA%\EveryoneSoftware\Finance\connection.json` still holds only the last successful origin and username as sign-in hints.

When Finance opens or you return to its window, it checks the saved credential and sign-out record, then verifies the session with the issuing server before showing private data. If the server is unavailable, **Try again** rechecks the same saved session. If another window removes or replaces it, or the server rejects it, sign in again to choose an account. **Sign out** records the intent in a separate current-user registry entry (no cookie), then tries to remove the exact saved credential and revoke the server session. A recorded sign-out blocks that session from reopening even if removal and revocation fail. Finance reports local storage failures and warns if it cannot verify that the server no longer accepts the original cookie. **Disconnect locally** excludes server revocation.

The app covers Overview (balances, history and recent transactions), Accounts and account details (including latest brokerage holdings), searchable Transactions, Real Estate estimate history, and Settings with server sign-out. Manual accounts can import UTF-8 CSV, OFX and QFX exports through a server preview and explicit confirmation. CSV supports standard headers with date and signed-amount options. Account/property management, custom column mapping, batch import and investment snapshot writes remain in the web app. No bank sign-in or demo ledger is built in.

## Updating Finance

If your installed version says it is not configured to check for updates, close Finance and run the Windows Setup EXE from a newer, updater-enabled release once. Existing installs that only remembered the server URL and username require one sign-in to create the new saved session.

Installed builds check for the newest stable **Windows** release in the background at launch. You can also use **Check for updates**, then **Download update** and **Restart and install**. Checking never downloads, installs or restarts the app. Update requests go to GitHub without using your Finance credentials, and an Android-only release does not hide Windows updates. An executable run directly from a build folder cannot update itself.

## Build and launch on Windows

From the repository root on an x64 Windows desktop with .NET 10 SDK:

```powershell
dotnet publish apps/windows/Finance.App/Finance.App.csproj -c Release -o apps/windows/artifacts/publish
powershell.exe -NoProfile -File apps/windows/validation/Check-WinUI.ps1 -PublishDirectory apps/windows/artifacts/publish
```

The published folder is self-contained. Run `Finance.exe` in that folder; keep its resources and DLLs beside it. The launch check validates the generated resource index and the visible signed-out UI, not signed-in behavior. With a disposable server and Windows user, sign in, close Finance, and reopen it as a new process. Verify that a delayed identity check and a server outage both hide private data and that retry reconnects to the same session. While the first window is disconnected or inactive, use a second window to sign out or explicitly sign in to a different account. The first window must not show either account on retry or foreground return without a new sign-in. Also test rapid focus changes during a delayed refresh, online and offline sign-out across restart, and file-picker return followed by successful revalidation or peer sign-out. Exercise each navigation route, transaction search, file picker cancellation, invalid and duplicate import previews, dismissal without writes, and confirmation with account readback. Check native keyboard navigation and title-bar behavior at multiple DPI settings.

For visual acceptance, check the signed-in views in Windows light, dark and contrast themes. Resize Overview from side-by-side cards to a stacked layout; try empty, single-day and multi-day history. In Transactions, verify search, keyboard scrolling, and right-aligned amounts with long descriptions in a narrow window. In Settings, verify the shared Windows Common panel shows the installed version. With two updater-enabled releases, install the older build on a disposable Windows desktop, verify the newer offer, download explicitly, restart to apply, and confirm both the new version and retained connection preferences.

## Release packaging

`scripts/build-finance-windows.ps1` is the Windows build entrypoint. It requires native x64 Windows, .NET 10, PowerShell 7.4+, and an unlocked interactive desktop on a disposable runner with no existing Finance installation or profile. It uses Velopack **1.2.161** for the CLI, installer hooks and in-app updater. The package ID is `EveryoneSoftware.Finance`; the application executable is `Finance.exe`, and the channel and runtime are both `win-x64`.

From a clean checkout on a disposable Windows VM:

```powershell
$env:RELEASE_VERSION = '0.1.1' # CI supplies 0.1.<run number>
$env:GITHUB_SHA = git rev-parse HEAD
$env:RELEASE_ARTIFACT_DIR = 'dist/native/windows' # new or empty
./scripts/build-finance-windows.ps1 -DisposableDesktop
```

The hosted caller supplies the same environment variables and does not need `-DisposableDesktop`. The script tests the source contracts, publishes a self-contained WinUI and .NET payload with exact version and source metadata, and verifies that the full package contains the published files byte for byte. Its five-minute installer smoke runs the staged Setup, compares the installed full package with the artifact, checks uninstall registration and the Start menu shortcut, captures the responding installed window, and verifies supported uninstall removed the installation. Logs, screenshot and a JSON verdict go to `<artifact-directory>-smoke`, outside the publishable assets. If the runner has no usable desktop or the smoke fails, the artifact directory is not populated. Use a new output path for a retry so earlier evidence is retained.

After a successful smoke, the output contains only these three files:

- `Finance-windows-x64-<version>-Setup.exe` — unsigned per-user installer; Windows may display a warning.
- `EveryoneSoftware.Finance-<version>-win-x64-full.nupkg` — full package, with the filename and bytes emitted by Velopack.
- `releases.win-x64.json` — Velopack feed, unchanged; its size and SHA-1/SHA-256 fields are checked against the full package.

This build script does not publish, code-sign, or produce release-level checksums and metadata. Installer smoke does not verify signed-in functionality or upgrades.

## Validation from Linux/WSL

```sh
node --test apps/windows/validation/contracts.mjs
dotnet run --project apps/windows/validation/UpdateChecks.csproj -c Release
dotnet run --project apps/windows/validation/UpdateFlowChecks.csproj -c Release
pwsh -NoProfile -File apps/windows/validation/Check-WinUI.ps1
pwsh -NoProfile -File apps/windows/validation/Test-ReleasePackage.ps1
node apps/windows/validation/real-server.mjs
dotnet build apps/windows/Finance.App/Finance.App.csproj -c Release \
  -p:WindowsAppSDKSelfContained=false -p:SelfContained=false -p:OutputType=Library \
  -p:PrepareForRunDependsOn=CopyFilesToOutputDirectory
```

Use `npm ci` at the repository root and have OpenSSL available for the Linux/WSL integration harness. If the host lacks ICU, export `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`. The harness runs the standalone Finance server with disposable SQLite and a fixture TLS certificate trusted only by the test processes. It exercises restore, origin and account binding, outage/retry, renewal, expiry, a successful sign-out response that leaves the original cookie valid, verified revocation, and interactive-only loopback HTTP. Run `dotnet run --project apps/windows/validation/ApiChecks.csproj -- --vault-only` on Windows to check Credential Manager and the sign-out marker across a fresh process with a retained fixture credential. Neither check nor the Linux compile target establishes installed WinUI behavior or production packaging.

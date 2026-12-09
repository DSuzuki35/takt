# TAKT updates

TAKT 1.0.2 is the first build with an updater. Install it manually once by extracting the whole release and copying the three matching DLLs from `SimHubPlugin` into the folder containing `SimHubWPF.exe`. Future updates preserve the extracted installation's location and your separate TAKT settings.

## Check and install

Open **Settings → Software updates**. By default TAKT checks after its first window render, once per 24 hours. Turn off **Check and download automatically** to use manual checks only. The manual button also retries after an offline check, timeout or GitHub rate limit. TAKT uses the public GitHub release feed without credentials. A download stays staged until you choose to install it.

TAKT shows the available version and a **Release notes** link. If a staged ZIP is removed, TAKT clears its saved version and continues checking on the usual schedule. If the cache becomes inaccessible, the window stays available and explains how to retry. Close SimHub yourself before installing. Confirm the displayed SimHub folder, or choose the folder containing `SimHubWPF.exe`. TAKT can detect a running nonstandard installation and the usual Program Files locations. The confirmation explicitly says **App only** when no SimHub folder is configured. An app-only update refreshes the packaged plugin copies. You must still install them into SimHub before using that host. Use **Clear missing folder** if the saved installation was removed.

After you confirm, an isolated helper rechecks the public release and ZIP. TAKT saves settings and exits, including the tray icon, only once the helper reports ready. Windows can ask for consent to update protected files. On success, the helper offers to reopen TAKT as the original user. Run TAKT normally to install updates. A helper launched with an administrator token refuses installation.

The build window lasts 90 days from the build date, including its final day. An expired build opens just the update window. You can also launch `App\TAKT.exe --update-only` for updates without opening audio devices or starting IPC.

## Verification and rollback

TAKT accepts a strictly newer, canonical three-part stable version. A release must have exactly one correctly named ZIP asset with a GitHub SHA-256 digest. The client limits the download to 64 MiB, checks redirects against known HTTPS GitHub delivery hosts, limits expansion to 160 MiB and checks each file against the manifest. The digest ties the ZIP to the GitHub release metadata. The automatic path checks that digest, manifest hashes and TAKT file versions. To check the signing publisher separately, inspect the extracted TAKT binaries with Windows. [Verify a download](../SECURITY.md)

The helper verifies the download independently. It backs up changed files beside their originals, copies verified replacement files to temporary siblings, then swaps them into place. It verifies all installed files before committing, including each deployed plugin DLL. The transaction journal lives at the installation root as `.takt-update.json`. A `.takt-plugin-update` marker beside deployed plugins stops the TAKT plugin from initializing during recovery. Leave both markers and the `.takt-….bak` files in place after an interrupted update.

The SimHub marker contains an independent recovery record with the installation path, target names and old/new hashes. Recovery checks it before changing deployed DLLs. A missing record and a mixed set require manual recovery. If every file is already at one complete version, the helper can retire the portable journal without changing SimHub. If a custom ACL allows ordinary users to replace the recovery record, its parent directories or a candidate while an individual DLL requires administrator permission, the helper refuses that privileged operation. Preserve the journal and backups for an administrator to inspect. Ordinary writes to user-writable installations continue to use your existing permissions.

If an update fails, the helper restores the owned files it can verify, then checks the entire previous set before allowing startup. When another file occupies a previously empty name, or Windows denies verified removal, the helper preserves the conflicting file and reports its path. Keep both startup markers and backups. An administrator can inspect the reported files, move conflicting or uninstalled candidates aside, and retry recovery. Close SimHub and reopen TAKT to recover an interrupted transaction. Recovery shows the verified app and SimHub destinations and works offline. A launch attempted during an active transaction exits immediately. If the main executable cannot start, run the **cached** helper from another folder as a standard user:

```powershell
& "$env:LOCALAPPDATA\TAKT\Updates\<installation-id>\helper\TAKT.Updater.exe" recover "D:\Your TAKT folder\App"
```

Use the cache directory corresponding to the interrupted installation. The installation ID is the uppercase SHA-256 of the UTF-8 bytes of the uppercase, absolute App folder path, without a trailing separator. Preserve the journal and backups if recovery reports a changed file, damaged backup, or denied Windows permission. Keep SimHub closed until recovery succeeds.

For a protected installation, start recovery as the original standard user and allow Windows to request consent for eligible file operations. A file that did not exist before the update can require manual removal if Windows denies the helper permission to delete the verified file through its open handle. The helper also stops if the evidence needed to authorize a protected replacement is missing or writable by an untrusted user. Keep the error message, paths, journal and backups. An administrator can take a copy of the affected folders and compare the reported files with known release files before moving a conflict aside. Retry recovery from the same installation. If the record or backup itself is damaged, preserve it for inspection and obtain a complete verified release before restoring a matched app and plugin set manually. [Troubleshooting](troubleshooting.md)

## Release package contract

Asset and tag follow `TAKT-1.0.2.zip` and `v1.0.2`, substituting the numeric stable version. Use a standard single-volume ZIP (no ZIP64) with a single outer directory named `TAKT-1.0.2/`. Directory entries for that root, `App/` and `SimHubPlugin/` are optional. All file entries below are required, case-sensitive, with forward slashes.

| Location | Files |
| --- | --- |
| Root | `MANUAL.txt`, `LICENSE`, `THIRD-PARTY-NOTICES.md`, `update-manifest.json` |
| App | `TAKT.exe`, `TAKT.dll`, `TAKT.Ipc.dll`, `TAKT.deps.json`, `TAKT.runtimeconfig.json`, `TAKT.Update.dll`, `TAKT.Updater.exe`, `TAKT.Updater.dll`, `TAKT.Updater.deps.json`, `TAKT.Updater.runtimeconfig.json` |
| App | `NAudio.dll`, `NAudio.Asio.dll`, `NAudio.Core.dll`, `NAudio.Midi.dll`, `NAudio.Wasapi.dll`, `NAudio.WinForms.dll`, `NAudio.WinMM.dll` |
| SimHubPlugin | `TAKT.Ipc.dll`, `TAKT.Plugin.dll`, `TAKT.Plugin.ShakeItAdapter.dll` |

`PackageLayout.Files` in `src/TAKT.Update/PackageLayout.cs` defines the package allowlist. Sign the TAKT PE files before hashing. All TAKT PE file versions must equal the release version plus a zero fourth component. Record every file in the allowlist exactly once in the UTF-8 manifest. Omit the manifest's own hash from its contents. Hashes contain 64 hexadecimal characters. The following illustrates the object shape; a production manifest must contain every required file.

```json
{
  "schema": 1,
  "version": "1.0.2",
  "files": {
    "App/TAKT.exe": "<SHA-256 of the signed executable>"
  }
}
```

Compute the ZIP digest after adding the manifest. Upload the ZIP under the exact asset name and check the GitHub digest against that final file. New payload names or layout changes require a coordinated updater contract change in an earlier client.

## Helper interface

Start the installed version's helper from a private staging directory containing its EXE, DLL, deps/runtimeconfig files and shared `TAKT.Update.dll`. The app uses `%LOCALAPPDATA%\TAKT\Updates\<installation-id>\helper`. The helper remains unelevated. Windows Shell file operations request consent when native writes to protected owned files fail.

```text
TAKT.Updater.exe install <absolute-App-directory> <parent-PID> <SimHub-directory-or-> <ZIP-path> <confirmed-version>
TAKT.Updater.exe recover <absolute-App-directory> <parent-PID> <confirmed-SimHub-directory-or->
TAKT.Updater.exe recover <absolute-App-directory>
```

In app-launched mode, provide each argument separately and redirect stdin/stdout. The helper confirms the parent process image, checks for other TAKT and SimHub instances and holds a named update mutex. For installation it fetches the latest release itself, confirms the exact version, verifies the ZIP and validates the package. Before mutation it prints `READY` or `ERROR <message>`. After `READY`, the parent saves settings, sends `INSTALL` plus a newline, flushes stdin and exits. EOF or any other response cancels. The helper waits for the parent to exit, takes an exclusive read handle on the configured SimHub executable and runs the transaction. Standalone recovery asks for confirmation interactively. Success returns 0, cancellation before installation returns 2, and an error returns 1.

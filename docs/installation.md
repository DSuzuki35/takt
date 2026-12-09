# Install TAKT

Use a Windows 10 or 11 x64 machine with the **.NET Desktop Runtime 10 x64** for the TAKT app and updater. Install SimHub separately for game telemetry. Its TAKT entry plugin and adapter target .NET Framework 4.8. The adapter checks the ShakeIt interfaces exposed by your installed SimHub when it loads. [Microsoft runtime downloads](https://dotnet.microsoft.com/download/dotnet/10.0) · [SimHub](https://www.simhubdash.com/)

## Extract the portable release

1. Download `TAKT-1.0.2.zip` and its `.zip.sha256` file from the stable release. Choose the named binary ZIP in the release assets. [TAKT releases](https://github.com/DSuzuki35/takt/releases)
2. In PowerShell, run `Get-FileHash .\TAKT-1.0.2.zip -Algorithm SHA256` and compare the entire hash with the checksum. After extraction you can also inspect the publisher of the TAKT binaries. [Security and verification](../SECURITY.md)
3. If upgrading from **1.0.1 or earlier**, choose **Exit** on TAKT's notification-area icon and close SimHub completely. The 1.0.1 build needs this manual upgrade even if it has expired.
4. Extract the complete ZIP into a fresh, permanent local folder. Keep `App`, `SimHubPlugin`, the manual, notices and manifest together. Use a normal local drive path for in-app updates. Network paths, junctions and symbolic links are unsupported.
5. In File Explorer, open the folder that contains your actual `SimHubWPF.exe`. Copy **all three** files from `SimHubPlugin` into that folder, accepting replacement of the older copies. Windows may request administrator permission to copy into Program Files.

| File in SimHub | Purpose |
| --- | --- |
| `TAKT.Plugin.dll` | SimHub entry point and compatibility check |
| `TAKT.Plugin.ShakeItAdapter.dll` | Embedded ShakeIt engine and TAKT output |
| `TAKT.Ipc.dll` | Shared-memory protocol used by this release |

Keep the original three files inside the extracted `SimHubPlugin` folder, too. When upgrading manually, launch the executable from the new folder and update any shortcuts that still point to the old one. TAKT reads your settings separately from `%APPDATA%\TAKT\settings.json`.

## First output

![TAKT Output devices page before setup, with enable checkboxes, buffer selectors and device Test buttons](images/output-devices.png)

*Enable the interface connected to your amplifier. The screenshot shows inactive outputs and one preview row; your device names will differ.*

1. Launch `App\TAKT.exe` normally. Start with a low amplifier level. Under **Output devices**, enable your haptic interface and check that its state becomes **Running**.
2. Press **Test** on that device. Under **Channels & dynamics**, test individual channels, give them names you recognize in SimHub, and select **Save**.
3. Start SimHub. Enable the **TAKT** plugin if prompted and open the **TAKT** page. In the embedded effect profile, assign a tone-based effect to one of the channels you just named. Test the effect there, then try it with game telemetry.
4. In TAKT, open **Settings → Software updates → Choose SimHub folder** and select the folder containing `SimHubWPF.exe` if detection has not found it. Future installs show the selected path before asking for confirmation.

You can run the app and device tests without SimHub. A separate SimHub install needs the matching plugin DLLs before it can send game effects. [User guide](user-guide.md) · [Troubleshooting](troubleshooting.md)

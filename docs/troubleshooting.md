# Troubleshooting

## The app will not open

- **Windows asks for .NET.** Install **.NET Desktop Runtime 10 x64** on Windows 10 or 11 x64. Keep the executable, DLLs and JSON files together in the extracted `App` folder. [Runtime download](https://dotnet.microsoft.com/download/dotnet/10.0)
- **TAKT seems to disappear.** Look for its clock-trace icon in the notification area. Double-click it or choose **Open TAKT**. The window's close button sends it there. Choose **Exit** to stop the process.
- **Only the updater appears.** Check the displayed expiry date. An expired 1.0.2 build can check for and install a newer stable release. A 1.0.1 installation needs the complete current ZIP and the manual plugin copy. [Installation](installation.md)

## The shaker is silent

| What happens | What to check |
| --- | --- |
| Device absent | Check power, USB connection and Windows playback devices. Click **Refresh**. To enumerate an ASIO driver, enable **ASIO devices** in Settings and make sure the vendor's x64 driver is installed. |
| Device appears but cannot start | Read the device state and error in Diagnostics. Close other audio clients using the endpoint. For WASAPI, check exclusive-mode permission in Windows playback-device properties, then try a larger buffer. For ASIO, check the vendor's driver control panel. |
| Device Test works, but one channel is silent | Test that specific output in **Channels & dynamics**. Check physical wiring, amplifier channel and channel gain. Confirm the same named channel is enabled on the effect inside SimHub's **TAKT** page. |
| Local tests work, but game effects are silent | Check the TAKT plugin status in SimHub and that game telemetry is active. Verify all three deployed DLLs came from the running app's release. Test a tone-based effect in the embedded profile. Non-tone renderers, including the unsupported parametric engine effect, cannot produce output through this bridge. |
| A SimHub update broke the plugin | Copy the compatibility message from the TAKT plugin page or SimHub log. The entry plugin checks required ShakeIt methods before loading the adapter. An incompatible signature requires a compatible combination of SimHub and TAKT. |
| Playback pops, or the requested buffer differs | Compare the actual driver buffer with the requested value. Increase the WASAPI request or adjust the ASIO driver's buffer. Record the device, driver version and actual buffer when reporting the problem. |
| Normal Windows audio goes silent | TAKT takes exclusive ownership of an enabled WASAPI endpoint. Use a separate transducer endpoint or disable the affected endpoint in TAKT to release it. |

## An update is waiting or failed

Use **Check for updates** to retry a network failure or rate limit. Installation requires a connection for the helper's independent release check, even when the ZIP is already staged. Exit other TAKT instances and close SimHub. If Windows requests permission, verify the paths in the confirmation. An inaccessible or changed file can require operator recovery. Keep the journal and backups, and keep SimHub closed. [Update and recovery instructions](updates.md)

## Find settings and logs

**Diagnostics → Open log folder** opens the current log directory, normally `%APPDATA%\TAKT\logs`. The current log is `takt.log`, with one older file, `takt.log.1`. Look for engine open or restart messages and volume changes around the time of the symptom. SimHub's own log records plugin startup and compatibility messages prefixed with `[TAKT]`.

The app writes `%APPDATA%\TAKT\settings.json` and keeps the previous copy as `settings.json.bak`. If it cannot read the primary file, it tries the backup. If recovery fails, it uses defaults. Before manually changing settings, exit TAKT completely and copy both files to a separate folder. SimHub maintains its own plugin and effect configuration.

For an ordinary bug, include the TAKT and SimHub versions, Windows version, backend, device/driver, actual buffer, exact error text and a short log excerpt. Remove personal paths and device identifiers you do not want to share. For a suspected security issue use private reporting. [Issues](https://github.com/DSuzuki35/takt/issues) · [Security reporting](../SECURITY.md)

# TAKT

TAKT sends SimHub haptic effects to bass shakers and tactile transducers connected to audio interfaces. Its SimHub plugin runs an embedded ShakeIt engine and publishes tone voices through shared memory. The Windows desktop app renders those voices on your selected output channels using WASAPI exclusive mode or experimental ASIO.

**Version 1.0.2** adds automatic downloads of stable releases and asks before installing them. If you have 1.0.1, install 1.0.2 manually once. [Download the stable release](https://github.com/DSuzuki35/takt/releases/latest)

![TAKT 1.0.2 Channels & dynamics workspace with a raw-versus-processed waveform, mix headroom and per-channel gain controls](docs/images/channels-and-dynamics.png)

*Channels & dynamics in 1.0.2. This preview uses sample channels and the built-in demo waveform; no audio outputs are active. [Explore the interface](docs/user-guide.md).*

## Get started

1. Use Windows 10 or 11 x64 with the **.NET Desktop Runtime 10 x64**. Install SimHub for game effects. [Microsoft runtime downloads](https://dotnet.microsoft.com/download/dotnet/10.0) · [SimHub](https://www.simhubdash.com/)
2. Exit TAKT from the notification area and close SimHub. Extract the complete release ZIP to a permanent local folder.
3. Copy the three DLLs in `SimHubPlugin` into the folder containing `SimHubWPF.exe`. Launch `App\TAKT.exe` as your normal Windows user and enable the TAKT plugin in SimHub. [Installation and first test](docs/installation.md)

Each build runs audio through the date shown in its title bar, 90 days after its build date. After that date, version 1.0.2 opens its update window so you can install a current build. [Updates and recovery](docs/updates.md)

## Documentation

| I want to… | Guide |
| --- | --- |
| Route an effect, tune gain or choose a buffer | [User guide](docs/user-guide.md) |
| Diagnose a silent output, missing device or plugin error | [Troubleshooting](docs/troubleshooting.md) |
| Find what changed in a release | [Changelog](docs/changelog.md) |
| Understand the components or build a package | [Development](docs/development.md) |
| Report a security issue privately | [Security reporting](SECURITY.md) |

TAKT is distributed under PolyForm Noncommercial 1.0.0. NAudio and the embedded fonts retain their own licenses. [TAKT license](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.md)

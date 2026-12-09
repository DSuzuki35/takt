# Development and release packaging

## Components

| Project | Role |
| --- | --- |
| `src/TAKT.Plugin` | .NET Framework 4.8 SimHub entry point. Probes required ShakeIt members before loading the adapter. |
| `src/TAKT.Plugin.ShakeItAdapter` | Hosts the embedded ShakeIt engine and publishes tone voices and their channel-map generation. |
| `src/TAKT.Ipc` | .NET Standard 2.0 data layout and shared-memory exchange. The app supplies physical channel mappings and receives effect snapshots with protocol 3. |
| `src/TAKT.App` | x64 .NET 10 Windows desktop app. Synthesizes and mixes voices, then drives WASAPI exclusive or ASIO output through NAudio 2.2.1. |
| `src/TAKT.Update` and `src/TAKT.Updater` | Shared release validation and installation logic, plus the standalone Windows helper for install and recovery. |
| `tools/ReleasePackage` | Build-time utility using the same allowed files, version checks, hashing and ZIP extraction code as the client. |

## Build and test on Windows

Use an x64 .NET 10 SDK with Windows desktop support and the .NET Framework 4.8 reference assemblies. Install SimHub locally or point the build at a directory containing its required assemblies. The plugins reference SimHub.Plugins, SimHub.Logging, GameReaderCommon, Newtonsoft.Json and log4net from that directory. The default is `C:\Program Files (x86)\SimHub`. The package does not redistribute SimHub's assemblies.

From the repository root, run these commands in PowerShell. **Keep `SkipSimHubDeploy=true` on builds and tests** to compile against SimHub without copying anything into its installation. Pass `'-p:SimHubDir=D:\Apps\SimHub'` on each command for a nonstandard installation.

```powershell
dotnet build TAKT.sln -c Release -p:SkipSimHubDeploy=true
dotnet test TAKT.sln -c Release -m:1 -p:SkipSimHubDeploy=true --no-build
```

The solution includes IPC, adapter, app and updater tests. Desktop rendering and accessibility smoke tests require an interactive, unlocked Windows desktop. The `-m:1` option runs the test projects serially so their windows do not compete for focus during these checks. Smoke processes use a temporary settings path and render-self-test mode. Updater filesystem tests use fixtures. Running the normal app opens enabled devices from the user's saved configuration.

## Build a package

The numeric release version comes from `Directory.Build.props`. The build also records the UTC build date for the expiry calculation. For a local packaging test, choose a fresh directory. Example from the repository root:

```powershell
.\tools\publish-release.ps1 -UnsignedVerification -OutputDirectory .\artifacts\package-check
```

Use `-DotNet 'D:\SDK\dotnet.exe'` for a specific SDK and `-SimHubDirectory 'D:\Apps\SimHub'` for alternate plugin references. The script always builds Release with deployment disabled. It creates the framework-dependent app and helper, compiles the net48 plugin set, and copies only the files in the updater's allowlist to a fresh staging directory.

For a signed release, start from the commit intended for publication. Test that commit first. Install the Windows SDK SignTool and authenticate to the signing provider so the code-signing certificate and private key are available through **CurrentUser → Personal**. Set `TAKT_SIGN_THUMBPRINT` to the certificate's thumbprint. Set `TAKT_SIGNTOOL` only if SignTool needs an explicit path.

```powershell
$env:TAKT_SIGN_THUMBPRINT = '<your code-signing certificate thumbprint>'
.\tools\publish-release.ps1
```

1. Signing covers both TAKT executables and every shipped TAKT DLL, including both copies of the IPC library. SignTool uses SHA-256 file and RFC 3161 timestamp digests. The script checks Windows trust, the selected signer and the timestamp on every TAKT binary. NAudio files retain their distributed bytes.
2. The packager writes `update-manifest.json` with SHA-256 hashes of the staged files, checks the complete manifest and TAKT file versions, and writes the versioned ZIP with fixed entry timestamps. It opens the finished ZIP using the client's digest, size, path and extraction checks.
3. Find `publish/TAKT-1.0.2.zip` and `publish/TAKT-1.0.2.zip.sha256`. Existing assets with these names stop the job. The same payload bytes and packager produce the same archive with a given toolchain. A different build date, source commit, signing timestamp or SDK can change the bytes.
4. Publish tag `v1.0.2` at the tested commit as a stable release and attach both assets under their generated names. Compare the public release API's ZIP digest with the local checksum, download the public asset, and hash it again. The updater requires exactly one ZIP with that canonical name. [Release contract and recovery](updates.md)

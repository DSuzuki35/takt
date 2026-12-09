# Security

Report a suspected vulnerability privately to the maintainers. Include the affected TAKT version, Windows version, relevant installation permissions, the impact you observed and any details needed to investigate. Remove private keys, credentials and unrelated personal data from attachments. [Open a private vulnerability report](https://github.com/DSuzuki35/takt/security/advisories/new)

Use a public issue for ordinary device, audio or configuration problems. [Troubleshooting](docs/troubleshooting.md) · [Issue tracker](https://github.com/DSuzuki35/takt/issues)

## Verify a download on Windows

Download the named ZIP and checksum from the official release. Compare the SHA-256 value returned by `Get-FileHash .\TAKT-1.0.2.zip -Algorithm SHA256` with the value in `TAKT-1.0.2.zip.sha256`. Both files come from the same GitHub release. [Official releases](https://github.com/DSuzuki35/takt/releases)

For a separate publisher check, right-click an extracted TAKT executable or DLL, open **Properties → Digital Signatures**, select the signature and inspect its signer, timestamp and Windows validation result. The following PowerShell command lists these details for TAKT files in the extracted package. Run it from the folder containing `App` and `SimHubPlugin`.

```powershell
Get-ChildItem -Path .\App, .\SimHubPlugin -File |
    Where-Object { $_.BaseName -match '^TAKT(\.|$)' -and $_.Extension -in '.exe', '.dll' } |
    Get-AuthenticodeSignature |
    Select-Object Path, Status, SignerCertificate, TimeStamperCertificate
```

Check for **Valid**, the expected publisher and a timestamp certificate. If a signing check or checksum fails, stop and report which file failed. Windows can still display reputation warnings for signed software.

TAKT's updater trusts the repository's stable GitHub release metadata over HTTPS. Both the app and the installation helper use the release ZIP digest, manifest hashes and TAKT file versions. Authenticode inspection is a separate manual publisher check. [Update and recovery model](docs/updates.md)

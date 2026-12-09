# Changelog

## 1.0.2

- Adds stable-release checks and verified background downloads. Users can turn off automatic checks and must confirm installation. The confirmation shows the app and selected SimHub destination.
- Updates the portable app and its packaged plugins together. For a configured SimHub installation, the helper includes the three deployed DLLs in the same journaled transaction. Interrupted updates can recover offline.
- Opens an update-only window after expiry, with audio and IPC stopped. Version 1.0.1 requires a one-time manual installation of 1.0.2.
- Publishes the source, build instructions, release package contract, licenses and SHA-256 checksum. The audio path and protocol 3 channel mapping carry forward from 1.0.1. [Installation](installation.md) · [Update details](updates.md)

## 1.0.1

- Binds effect snapshots to their protocol 3 channel-map generation so stale mappings are discarded.
- Recovers unusable app settings from a previous good copy and improves matching for devices that reconnect with a new endpoint ID.
- Improves scrolling on large channel lists, displays save feedback and captures scope data only for workspaces that use it.

# SteamPatch V0.1 - experimental
This local development branch preserves DepotDownloader's original SteamKit2, authentication, CDN, manifest and download implementations. It adds an optional low-space path to its existing downloader.
## Provenance
- SteamRE/DepotDownloader: d4a47ed109ac9ecbaac6d225492254761f67bb76 (GPL-2.0, original LICENSE retained).
- Swintec/steam-inplace-patcher: 439986247c3f7c89ec3f74922bc728c162c89224 (package metadata ISC; no standalone LICENSE at inspected revision). Used as algorithmic reference, not bundled JavaScript. Keep source copies separate; review license scope before distributing any copied donor code.
## Build / offline tests
dotnet build -c Release
dotnet run --project SteamPatch.Tests -c Release
## Experimental mode
-low-space requires an explicit existing -dir containing .steampatch-lab, outside steamapps. Use an isolated disposable copy only. No real Steam game files or appmanifest files were modified in this development run.
The engine verifies target-position data first, reuses safe same-file old chunks, orders dependent writes, and defers cycle-breaking blocks for download. It verifies downloaded chunks and final whole-file SHA-1 before recording depot success. Interrupted updates can revalidate existing data; a full crash-transaction journal and power-loss acceptance are not implemented. Obsolete files are retained. No cross-file reuse, installed Steam manifest import, official client recognition, live CDN acceptance, or full game compatibility certification yet. Upstream config store uses a flushed replacement in experimental mode, not a fully proven filesystem transaction.
## Measured local acceptance
Original DepotDownloader Release: 0 errors, 0 warnings.
Original patcher on Node 22: schedule (300 reported cases), verification, debug, GUI tests passed. Node 24 packaging and CDN crypto not tested.
Combined Release: 0 errors, 0 warnings.
Synthetic disk tests: 1014 cases; 256 MiB fixture with 2 MiB changed data and no separate staging file. Network payload simulated locally; not a Steam CDN measurement.
CLI refused unsafe invocation; git diff --check passed.

# SteamPatch V0.3 (experimental lab edition)

SteamPatch extends SteamRE/DepotDownloader with a low-space in-place patch engine. All game access remains subject to Steam's normal ownership and authorization checks.

## Source provenance
- SteamRE/DepotDownloader: d4a47ed109ac9ecbaac6d225492254761f67bb76; GPL-2.0; original LICENSE and Git history retained.
- Swintec/steam-inplace-patcher: 439986247c3f7c89ec3f74922bc728c162c89224; package metadata says ISC, no standalone LICENSE at that revision. Algorithmic reference only; donor JavaScript is not bundled. Resolve licensing before copying any donor implementation.
- Upstream-specific scheduled and WinGet publishing workflows are deliberately not enabled in this derivative.

## Build and test
.NET 10 SDK:
```
dotnet build DepotDownloader.sln -c Release
dotnet run --project SteamPatch.Tests -c Release
dotnet DepotDownloader/bin/Release/net10.0/SteamPatch.dll --list-installed
```
Windows GUI: run gui/SteamPatch.ps1 in Windows PowerShell (STA), or put the script beside a published SteamPatch.exe.

## Isolated use
Create a disposable directory outside all Steam library paths, with an empty .steampatch-lab file inside it. Run:
```
SteamPatch.exe -app 1007 -depot 1004 -manifest 7604377918839582995 -dir C:\SteamPatchLab -low-space
```
This example is an anonymously accessible test depot; never execute downloaded payloads as part of testing. Use -steam-source APPID to import a matching cached old manifest from the local Steam installation into the isolated directory. Use -qr for an authorized interactive Steam session. A complete depot is required in low-space mode; partial file lists are refused.

## Design
- Same-file dependency graph, bounded cycle stash (8 MiB per worker), fallback to CDN, and verified cross-file reuse from retained obsolete files.
- Target-position SHA-1, downloaded chunk length and hash verification, complete target file SHA-1, growth preflight, local exclusive lock, durable per-depot intent record, target-manifest binding, and replacement-based config persistence.
- A pending transaction is resumed using the exact target manifest; already valid bytes are retained. This is forward recovery, not rollback. Obsolete files are not automatically deleted.
- Steam VDF inventory uses SteamKit2 KeyValue, and the Windows GUI is a lab launcher. Neither writes live appmanifest files nor shuts down Steam.

## Local acceptance as of 2026-12-13
- Release build: 0 warnings / 0 errors.
- Offline test harness: 1026 cases, including 256 MiB disk fixture, bounded dependency cycles, journal, cross-file source verification and growth checks.
- Anonymous CDN: 69 chunks, 8 files, 67,863,136 bytes expanded; complete manifest SHA-1 validation.
- Real repair: one corrupted byte in isolated payload; one chunk fetched (443,088 compressed bytes / 1,048,576 expanded); final SHA-1 matched.
- Installed Steam inventory: 53 app records across two libraries; fixture also checked path rejection and 64-bit manifest IDs.
- Cached-source import: 19,265,607 bytes verified in an isolated copy, zero network payload.
- Windows GUI construction smoke test passed for source and single-file self-contained packaging.

## V0.3 acceptance and limitations
- Local inventory now exposes installed/target build, download byte counts, branch and a local ACF update hint. This is not a fresh server version check.
- --lab-finalize LAB APP BUILD EXPECTED_ACF_SHA256 verifies the exact installed depot set, rejects pending transactions and validates every target file before replacing a copied ACF under LAB/.DepotDownloader. The original is backed up. BUILD is a caller-provided fixture ID, not proof of a Steam-authorized live build. Live appmanifest writes remain prohibited.
- Windows handle-level hardlink rejection, Windows reserved/ambiguous path rejection, metadata reparse-point checks, and Linux statx link-count validation (Linux acceptance depends on CI).
- Explicit persistent Windows login uses DPAPI CurrentUser encryption in a new isolated store. Ephemeral sessions do not write credentials; Linux persistent login fails closed. No legacy plaintext migration. Local Windows DPAPI roundtrip and tamper tests passed using synthetic data, not an actual Steam account.
- Local Windows regression count: 1037. Three real child-process termination/recovery fixtures passed (intent, resize, partial write); this is not a physical power-loss test.
- Dense 10 GiB fixture: 4 MiB changed, full target revalidation, 36.014 s patch + verification; file creation 5.930 s. No sparse/compressed flag. Fixture cleaned.
- Real public depot 228989 transition: 5753583882400741046 -> 2779919052309208394, 25,781,401 bytes downloaded uncompressed; 242 bytes reused; final SHA-1 validation passed. Both manifests are authorized anonymous content; not a commercial game acceptance.
- Reproducible optional CDN acceptance: powershell -NoProfile -File tests/Invoke-CdnAcceptance.ps1 (downloads public test data, never executes it, deletes only its unique temporary fixture).
- NuGet vulnerability scan of app and test project reported no vulnerable packages at scan time; not an independent security audit.

## Release gate
Experimental only. Live Steam appmanifest reconciliation and client acceptance, cross-file cycles involving files being rewritten, real historical build transitions, power-cut/NTFS crash durability, secure credential storage review, comprehensive large-game/OS acceptance, and independent security review are not complete. No production claim. The actual Steam client/game files were not modified.

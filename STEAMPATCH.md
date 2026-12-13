# SteamPatch V0.15 (experimental lab edition)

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

## V0.4 planning and acceptance
- -plan-only resolves the selected Steam depot manifests, verifies chunk hashes at existing target positions, and emits a STEAMPATCH_PLAN JSON record. Manifest IDs are decimal strings to retain 64-bit precision in JSON consumers. It may create/update the isolated metadata cache and lock, but does not create or alter game payloads, installed depot configuration, or pending journals.
- -plan-installed scans an existing installed game read-only with -dir pointing to a separate marked metadata workspace. It defaults to the installed depot set and branch; explicit selected depots must belong to that installed record. Stale records whose game directories are absent are ignored; multiple existing matches are rejected. No live appmanifest writes, no free-license acquisition in plan mode. Read-only scans are not a stable snapshot if another process modifies the game.
- Estimates are conservative: same-position verified bytes, manifest compressed payload upper bound for remaining blocks, positive file growth plus a 64 MiB reserve. Moved/cross-file reuse can reduce network requirements; protocol retries and filesystem allocation behavior can increase actual usage. Sparse/compressed files are conservatively counted at their full target size. Fits is not a disk-space reservation.
- Preflight validates manifest identity and unencrypted filenames, file hashes, complete chunk coverage, 16 MiB per-block cap, overlapping/ancestor path conflicts, links, existing file handles, pending depot compatibility, and aggregate growth across all selected depots before new journal/config/payload mutation. Conflicting depot file overlays are deliberately rejected. Existing pending receipts are preserved.
- Cached manifests and checksum sidecars are staged and replaced rather than overwritten in place; a torn pair fails checksum validation. The local sidecar is not a cryptographic proof of Valve provenance.
- Local Windows offline regression count 1050; added invalid block, pending set and junction tests. Linux symlink acceptance depends on CI.
- CDN acceptance passed empty, unchanged and damaged-file plans. Empty: 67,863,136 target/growth bytes, 24,251,776 compressed upper bound; unchanged: zero download and growth; one damaged block: 1,048,576 expanded / 443,088 compressed upper bound, zero growth. Actual repair matched the estimate. Plan preserved payload/config and pending state.
- Installed read-only acceptance: public app 228980 depot 228983, 19,265,607 bytes / 20 chunks, zero growth/download, original ACF and source hashes unchanged. Only isolated metadata was used.
- Dense 50 GiB test: 53,687,091,200 bytes, 512 changed 4 MiB blocks (2 GiB). Creation 23.725 s; scan/planning 95.468 s; patch plus full target revalidation 203.574 s; peak process working set 46,661,632 bytes; process CPU 32.312 s including fixture generation. Non-sparse, non-compressed, repeated synthetic source block, local payload simulation (not a CDN/network measurement). Fixture deleted after acceptance.
- Windows launcher defaults to planning and can select installed read-only scan. It is a basic launcher, not yet the final graphical application.

## V0.5 global cross-file reuse
- The global graph runs before per-file mutation, after aggregate validation and creation of pending depot intents. It can reuse blocks across files and selected depots even if both source and destination will be rewritten. Source bytes are SHA-1 verified during candidate selection and again before each move; writes use exclusive single-link handles and flush before reporting durable-write progress.
- Dependency edges order reads before overlapping writes; cycles use an 8 MiB default global RAM stash. No full-size staging copy is created. Blocks that cannot be safely retained or read fall back to the original per-file engine and CDN. Process termination can lose volatile stash blocks, which then require re-download.
- Global optimization is opportunistic and bounded: maximum 250,000 target/source blocks, 1,000,000 edges, 32 candidate sources per hash/length. If the graph budget is exceeded, the global pass skips before its own file writes; the previous per-file engine remains available. These limits do not bound all app metadata or total process memory.
- Windows local suite: 1310 cases, including 258 global cross-file differential/negative cases, an actual child-process termination after the first flushed cross-file move, and a graph-budget denial before mutation. The terminated cycle was recovered using one simulated CDN block and a retained journal.
- Physical cross-file fixture: two 256 MiB files, 128 blocks of 4 MiB, swapped in place. Previous per-file algorithm would require 536,870,912 expanded network bytes for this specific fixture; V0.5 required zero. 64 cycles, 4 MiB peak stash, 3.249 s move phase and 4.030 s including verification. Peak test process working set 119,164,928 bytes. Synthetic local benchmark, not a live CDN speed comparison; fixture removed.
- Real public CDN regression passed install, three planning scenarios, one-block repair, no-op and isolated ACF handoff. These public depot tests did not exercise a real cross-file cycle. NuGet reported no vulnerable application packages at the time of scanning.
- Remaining restrictions: no writes to live Steam installations, no authenticated commercial game acceptance, no physical power-loss acceptance, no comprehensive graph for workloads exceeding the cap, and no independent security approval.

## V0.6 durable global cycle cache
- The global graph now uses an 8 MiB bounded disk cache by default. Cycle blocks are written and flushed before dependency release, stored under a hash of the exact app/depot/target set, and revalidated by length and SHA-1 before reuse. Fresh entries are removed after the destination write is flushed and all current users have consumed the entry. Recovered entries are retained until successful verification of all selected depots.
- The cache uses content-addressed filenames, bounded occupancy, same-target recovery, temporary-file promotion, reparse/hardlink checks and explicit corrupt-cache denial. The 64 MiB preflight reserve includes cache headroom. Normal download mode and lab handoff reject unresolved cache state. Recovery of a different selection is intentionally refused; resume the exact selection.
- Windows offline regression suite: 1315 cases. Actual child-process kill after first flushed global write: V0.5 volatile path needed one simulated network block; V0.6 durable path needed zero. Wrong target, capacity and corruption tests passed.
- Physical 512 MiB swap benchmark, 64 cycles: 4 MiB peak disk cache, zero network payload, 4.629 s move phase, 5.402 s including verification, 87,625,728 bytes peak working set. V0.5 comparable fixture: 4.030 s including verification. No full-size staging copy. Synthetic data, no real CDN throughput comparison.
- Public CDN regression: install, plans, repair, no-op and copied ACF handoff passed. No actual public depot cross-file cycle was available.
- Durability remains forward recovery, not complete rollback. File flush and process-kill acceptance do not establish filesystem directory-entry persistence after physical power loss. The per-file cycle path still uses volatile scratch; graph limits and CDN fallback remain. Corrupt cache is preserved and requires explicit inspection. Live Steam write mode remains disabled.

## V0.7 shared durable single-file cycle recovery
- The single-file scheduler consumes verified recovered content-addressed blocks and persists cycle scratch before releasing conflicting readers. A flushed destination write precedes release of newly created cache entries; recovered entries remain until successful full-depot acceptance. Cache exhaustion falls back to CDN.
- Local file preparation is serialized in low-space mode so the global and single-file schedulers share one 8 MiB cache budget. The CDN concurrency path remains parallel (existing 1-8 clamp). This is a deliberate safety/performance tradeoff; no general throughput improvement is claimed.
- Windows offline regression suite: 1476 cases. Added one actual single-file process kill after first flushed cycle write and 160 deterministic variable-length reorder/growth/shrink/duplicate/zero-budget cases. Exact final bytes and cache bounds passed; killed cycle resumed with zero simulated network blocks.
- Physical single-file 256 MiB reversal (64 x 4 MiB blocks), same test harness: volatile 1.301 s patch / 1.709 s with verification; durable 1.979 s / 2.535 s, 4 MiB peak disk cache, zero missing blocks in both. Local synthetic benchmark, not actual network throughput.
- Actual public CDN regression and GUI construction passed; application NuGet scan reported no known vulnerable package. V0.6 exact Windows/Linux CI passed.
- This still is forward recovery with verified CDN fallback, not complete rollback or physical power-loss proof. Live Steam writing remains disabled; the graph optimization remains bounded, and serial local preparation performance on large mixed workloads is unmeasured.

## V0.8 transfer resource planning
- Low-space mode computes bounded CDN worker concurrency from the largest selected expanded/compressed chunk, a rounded allocation allowance, and an estimated active transfer budget. Default auto budget uses one-eighth of the GC-reported available memory, clamped to 64-256 MiB. Explicit -memory-budget-mib accepts 64-1024 MiB; maximum actual concurrency remains 8. Unsupported chunk sizes or budgets that cannot fit one worker are rejected before game payload mutation.
- STEAMPATCH_BUDGET reports budget, requested workers, selected workers, estimated per-worker and active-transfer bytes. This is a planning estimate, not a measured or hard process RSS cap; graph, metadata, runtime and library overhead are not globally bounded.
- Low-space CDN chunk retry loop now stops after eight attempts rather than retrying indefinitely; exact network failure injection is still pending. The shared 8 MiB persistent disk cache and serialized local preparation from V0.7 are unchanged.
- Windows offline regression suite: 1688 cases, including 212 new resource budget tests (200 randomized invariants). Real public CDN acceptance with 64 MiB budget requested eight workers and selected six, estimated active transfer bytes 67,108,864; default 256 MiB selected eight workers with estimated active transfer bytes 83,886,080. Install, repair, zero-download validation and lab ACF handoff passed.
- V0.7 exact Windows/Linux CI passed. No 100-300 GiB dense fixture or actual process memory bound was established in this slice. Live Steam write mode remains disabled.

## V0.9 bounded file-handle lifetime and large-offset acceptance
- Low-space preparation runs in batches of at most 16 files; CDN writes are scoped per chunk with a cancellable per-file gate, exclusive single-link handle, exact target-length and range checks, and flush before close. Batch-owned gates are released after the workers join even on failure. This reduces retained handles and queue scope; the number of queued chunks within one batch and total process memory are not hard-capped.
- Cross-file donor lookup compares canonical target paths, rejects malformed chunks, limits candidates per hash to 32 and checks source handles for hardlinks. The original TOCTOU limitations remain.
- Windows offline regression suite: 1737 cases, 49 additional cases including 40 files and 480 concurrent writes, six peak write handles, zero outstanding handles, size/bounds and cancellation denial, and malformed source blocks. The public CDN acceptance (69 chunks, eight files) used two peak write handles and zero after completion. Repair and no-op also passed.
- Actual NTFS sparse offset probe: 500 GiB and 1 TiB logical lengths; beginning, beyond 4 GiB and end positions validated by SHA-1, four unique 1 MiB extents allocated in total. This is an addressing test, not a full-image scan or physical 1 TiB allocation.
- The dense test harness now supports --physical-100g (25,600 blocks of 4 MiB, 512 changed blocks). Full acceptance requires completion of both planning and final verification; this is not a live commercial game or actual CDN throughput benchmark.
- V0.8 exact Windows/Linux CI passed. Live Steam write mode and production release remain blocked.

## V0.10 current public-build lab handoff
- New -lab-finalize-current <SHA256> mode accepts only explicit unique direct public-branch depots in a marked isolated workspace. It rejects explicit historical manifests, LAN cache, non-public branches, installed-game scan mode, persistent credentials and incompatible modes. It does not patch game files.
- The session obtains current public app metadata, discards any cached AppInfo before forced refresh, resolves the server build number, fetches target manifests from the CDN rather than the local manifest cache, and verifies the exact copied ACF/depot-config/manifest correspondence. After verifying all target files, it refreshes AppInfo again before the copied ACF replacement and denies changed build or depot GID. This is a server-observed correspondence check, not a signed Valve attestation or an atomic server-side transaction.
- ACF parsing uses the exact previously hashed byte buffer, rejects duplicate case-insensitive fields and wrong root names, and uses bounded single-link reads. The copied original SHA256 is rechecked immediately before replacement; the original is preserved as a backup. The legacy --lab-finalize fixture mode is explicitly non-authoritative and remains for offline tests.
- Actual public CDN acceptance: app 1007, depot 1004, build 25329704, manifest 7604377918839582995, eight files / 67,863,136 bytes. Seven negative cases denied without ACF or backup mutation (historical manifest, non-public branch, wrong digest, pending journal, duplicate ACF field, incorrect depot set, damaged payload). Positive current handoff succeeded despite a damaged local manifest sidecar, with no payload or depot.config change. Fresh sidecar was deliberately not rewritten.
- Windows local offline suite remains 1737 PASS; real CDN acceptance includes the seven new denials and positive current handoff. Manifest retry limit is eight attempts; actual network fault injection and changing server build during verification are not yet tested. NuGet scan reported no vulnerable package at scan time.
- Prior V0.9 100 GiB physical fixture acceptance completed with exit 0: 107,374,182,400 bytes, 25,600 blocks, 512 changed blocks (2,147,483,648 bytes), creation 56.639 s, planning 189.445 s, patch plus full chunk revalidation 390.272 s, peak working set 51,519,488 bytes, CPU 46.938 s including generation. Non-sparse/uncompressed Archive file; local synthetic payload simulation, not CDN benchmark. Fixture removed and large-lab empty.
- V0.9 exact Windows/Linux CI passed. Shared/proxied depots, commercial game authentication, real Steam client recognition, live writes, power-loss durability and independent security review remain outside current acceptance.

## V0.11 immutable public build binding and final handoff boundary
- The initial fresh public app response is captured as an immutable app/build/exact selected depot-to-manifest mapping. The fetched CDN manifests must match this original mapping, and the second fresh public response must match it again before replacement. Duplicate, invalid, missing or substituted mappings are rejected. This binds the selected set, not every depot available to an account.
- The final copied ACF replacement now checks both the original ACF and the prepared temporary file after the asynchronous recheck, repeats the pending transaction/cache check, and refuses an existing backup. The workspace lock is cooperative; unrelated file mutation in the remaining filesystem race window and physical power loss are not excluded by this test.
- Installed read-only planning reports each depot's installed and resolved target manifest IDs as decimal strings, resolved branch, branch build, explicit historical selection flag and same/different/unknown status. The branch build is branch metadata, not an assertion that an explicit historical manifest belongs to that build.
- Offline Windows suite 1763 PASS: 18 new public-binding/manifest-comparison cases plus eight final replacement boundary cases using controlled callbacks (changed build/manifest, original/temporary ACF change, pending intent, stash, existing backup and successful replacement). Simulated changed server metadata uses the production comparison and commit functions; no actual Valve-side build change was induced.
- Actual public CDN regression passed, including seven denied current-handoff cases and current positive app 1007/depot 1004/build 25329704. Actual installed read-only plan app 228980/depot 228983 matched installed and target manifest 8124929965194586177 with zero download estimate and no isolated depot.config creation. No installed game writes.
- V0.10 exact Windows/Linux CI passed. Production NO-GO remains; live Steam client recognition and commercial game acceptance are not established.

## V0.12 filesystem allocation-aware admission
- Low-space admission measures the volume allocation unit and available bytes with native Windows APIs or Linux 64-bit statvfs; allocated file bytes come from the Windows file standard information or Linux statx block count. Existing verified dense allocation is credited only in whole allocation units. Sparse/compressed/unknown allocation uses conservative full target allocation. The logical GrowthBytes estimate remains separate from AllocationGrowthBytes.
- Aggregate admission and per-depot recheck use the same rounded allocation formula with a 64 MiB reserve. STEAMPATCH_SPACE exposes measured and effective free bytes, allocation unit, estimated growth and admission outcome. The optional -space-limit-mib can only reduce the available-space input; it is an admission test/limit, not a real partition quota or an allocation reservation. It does not bound total writes.
- Windows offline suite 1977 PASS, including 214 new allocation cases (200 randomized 64-bit invariants, actual native volume/file allocation queries, rounding, sparse/unknown, overflow and exact admission boundaries). NTFS allocation unit 4096 bytes.
- Actual public CDN fixture app 1007/depot 1004: 67,863,136 logical bytes, estimated allocation growth 67,878,912 bytes, reserve 67,108,864 bytes. A 128 MiB effective cap denied before payload, config or pending-intent creation; 130 MiB admitted and installed successfully. Repair, zero-download validation and fresh ACF handoff also passed.
- V0.11 exact Windows/Linux CI passed. V0.12 Linux native ABI acceptance depends on matching CI. Space estimates assume one underlying volume, and cannot guarantee free space against unrelated writers, nested mount points, filesystem metadata/COW overhead or quota changes. A physically constrained disk, disk-full injection, 300 GiB dense run, and live Steam recognition remain untested.

## V0.13 recovered-cache dependency scheduling
- A new mixed dependency fixture reproduced a V0.12 failure: a recovered-cache destination without a physical source was incorrectly selected as a cycle breaker (FileStream.Position = -1). The baseline single-file run exited 1. Both local and global schedulers now restrict cycle-break candidates to physical readers with outgoing dependencies, and the local scheduler uses a bounded-by-move-count candidate queue instead of repeated scans. Both mixed recovery cases pass with exact target bytes and zero simulated CDN blocks.
- The single-file donor index ignores malformed hashes, lengths and offsets; invalid match requests return false before buffer allocation.
- Local Windows suite 1982 PASS: five additional cases include both mixed-cache graphs, two injected post-flush IOException recovery scenarios, and malformed donor fallback. Post-flush failures preserve the pending journal and durable cycle bytes, then recover with zero simulated CDN data. These are controlled exceptions, not physical disk-full or power-loss tests.
- Actual public CDN regression passed including low-space admission, repair, no-op, and current public handoff. V0.12 exact Windows/Linux CI passed. Production remains NO-GO.
- The initial baseline command completion was unconfirmed by the remote agent. State was inspected before starting a separate baseline test process, whose recorded exit 1 and exception established the failure. No duplicate GitHub run was triggered.

## V0.14 friend-test distribution
- Start-SteamPatch.cmd opens a small guided Windows test menu. Installed app planning creates a unique isolated temporary workspace and uses ephemeral Steam QR login by default. It never supplies live-write or persistent-login flags. The separate public demo downloads historical Steamworks depot 228989 and transitions to manifest 2779919052309208394.
- Actual launcher self-test and full demo passed. Old content 25,674,515 bytes, new 25,781,643 bytes; new download 25,230,320 compressed bytes / 25,781,401 expanded bytes, allocation growth estimate 139,264 bytes, 65 MiB effective admission cap, final no-download verification. This is actual CDN data with a simulated downward space cap, not a physical disk quota.
- Actual anonymous full installed Steamworks plan passed: app 228980, build 27272748, 8 selected installed depots, 182 files, 374 chunks, 262,144,485 bytes, all target manifests matched and download estimate zero. No live game mutation.
- Anonymous access to installed free and commercial game candidates was denied by Steam. QR authentication requires the account holder to approve the login; authenticated commercial-game acceptance, closed-client live mutation, ACF reconciliation in the real library and launching the updated game through Steam remain blocked. The test package is expressly not a live-game updater.
- V0.13 exact Windows/Linux CI passed. Friend distribution includes the executable, launcher, documentation, GPL license and exact corresponding source archive. Windows CI now runs the launcher smoke test.

## V0.15 combined current update and small-game rehearsal
- New -lab-update-current <SHA256> combines current direct public depot resolution, fresh CDN manifests, low-space update, complete file verification and copied ACF handoff within one Steam session. The original copied ACF digest and exact depot selection are checked before authentication and before payload mutation; the immutable public build/depot binding is rechecked before update and final replacement. Only marked isolated directories outside steamapps are allowed. Persistent login and mismatched Steam source are denied.
- Actual historical-to-current Steamworks update app 228980/depot 228989: 25,674,515 -> 25,781,643 bytes; 139,264 bytes estimated allocation growth; 64 MiB effective cap denied, 65 MiB admitted, original ACF backup matched and final download estimate zero. Wrong digest and wrong depot set also denied without payload/ACF mutation. Reproducible via tests/Invoke-IntegratedAcceptance.ps1.
- --prepare-installed-copy creates a new disposable full copy of a completed public installation (maximum 2 GiB/100,000 files). Source and destination SHA256 verification, original ACF recheck, copy receipt and marker after completion. Not an atomic snapshot, not the large-game low-space path. Actual DDNet app 412220: 930 files, 103,234,353 bytes, two depots; copy receipt and existing destination denial passed. Original installation remained untouched by SteamPatch.
- Actual Steam graceful shutdown: same Windows session, no observed running game, downloading entries or active update states. Client exited normally, DDNet original ACF digest unchanged, Steam process restarted. This is not client recognition of an updated game.
- Friend launcher adds small-game copy rehearsal and Resume using copied ACF receipt and ephemeral QR authentication. Actual account-holder QR approval and commercial-game access remain required. Unauthenticated public fixture acceptance is not commercial-game acceptance.
- Local Windows suite 1982 PASS. New Linux hosted CI step creates a disposable 128 MiB ext4 loop image, tests kernel ENOSPC during the actual scoped writer, verifies pending receipt/handle cleanup and retries after freeing only its own filler. This new real-disk-full test is pending exact CI acceptance. No local elevation or host-disk filling was performed.
- Live library writes, actual Steam client recognition, launch of a newly updated commercial game and the friend's original 300 GB installation remain unaccepted. Full rollback is not guaranteed by the low-space algorithm. No production claim.

## Release gate
Experimental only. Live Steam appmanifest reconciliation and client acceptance, cross-file cycles involving files being rewritten, real historical build transitions, power-cut/NTFS crash durability, secure credential storage review, comprehensive large-game/OS acceptance, and independent security review are not complete. No production claim. The actual Steam client/game files were not modified.

// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DepotDownloader
{
    // Explicit native Steam fallback. Steam owns all payload and metadata writes.
    // This is not the low-space updater and does not bypass Steam's allocation rules.
    internal static class NativeSteamUpdate
    {
        internal static string ValidationUri(uint app)
        {
            if (app == 0) throw new ArgumentException("Invalid AppID.");
            return "steam://validate/" + app.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        internal static bool OtherTransfer(SteamLibrary.InstalledGame game, uint target)
        {
            if (game.AppId == target) return false;
            // Exactly FullyInstalled|UpdateRequired is a queued update, not
            // an active transfer. The native Steam scheduler owns its order.
            // This exception must never be used for direct payload mutation.
            return !TargetReady(game);
        }
        internal static bool TargetReady(SteamLibrary.InstalledGame game)
            => game.BytesToStage != ulong.MaxValue && game.BytesStaged == game.BytesToStage && game.StagingSize == 0 &&
                game.BytesToDownload != ulong.MaxValue && game.BytesDownloaded != ulong.MaxValue &&
                game.BytesDownloaded <= game.BytesToDownload &&
                (game.StateFlags == 6 || (game.StateFlags == 4 && game.BytesToDownload == game.BytesDownloaded));
        internal enum Admission { Ready, Wait, Invalid }

        internal static async Task<UpdateBatch.Outcome> ExecuteAsync(PublicBuildBinding target, Action<string> report, CancellationToken token, string queueRoot)
        {
            string root = SteamLibrary.DefaultRoot(), log = Path.Combine(root, "logs", "content_log.txt");
            Admission Admit()
            {
                var games = SteamLibrary.Discover(root);
                var matches = games.Where(g => g.AppId == target.App && Directory.Exists(g.Directory)).ToArray();
                if (matches.Length != 1 || matches[0].Branch != "public") return Admission.Invalid;
                // Even a target's existing transfer must not be restarted by this app.
                return TargetReady(matches[0]) && !games.Any(g => OtherTransfer(g, target.App)) ? Admission.Ready : Admission.Wait;
            }
            var watch = Stopwatch.StartNew();
            var receipt = NativeSteamReceipt.Load(queueRoot);
            receipt?.Target().RequireSame(target);
            var result = await RunAsync(target.App, Admit, () => SteamClientEvidence.Capture(log),
                uri => { using var request = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); },
                cursor => SteamClientEvidence.Observe(log, cursor, target),
                () => SteamInstalledReadback.Verify(root, target),
                () => watch.Elapsed < TimeSpan.FromHours(24), ms => Task.Delay(ms, token), report, token,
                receipt?.Cursor, c => receipt = NativeSteamReceipt.Begin(queueRoot, target, c)).ConfigureAwait(false);
            if (result == UpdateBatch.Outcome.Verified)
                NativeSteamReceipt.Complete(queueRoot, receipt ?? throw new InvalidDataException("Missing native receipt."));
            return result;
        }

        static async Task<UpdateBatch.Outcome> RunAsync(uint app, Func<Admission> admit, Func<SteamClientEvidence.Cursor> capture,
            Action<string> dispatch, Func<SteamClientEvidence.Cursor, SteamClientEvidence.Observation> observe,
            Action readback, Func<bool> withinBudget, Func<int, Task> delay, Action<string> report, CancellationToken token, SteamClientEvidence.Cursor resume = null, Action<SteamClientEvidence.Cursor> beforeDispatch = null)
        {
            while (withinBudget())
            {
                token.ThrowIfCancellationRequested();
                if (resume == null)
                {
                    var state = admit();
                    if (state == Admission.Invalid) return UpdateBatch.Outcome.RecoveryRequired;
                    if (state == Admission.Wait)
                    {
                        report("Diğer Steam işlemleri bitince otomatik başlanacak.");
                        await delay(3000).ConfigureAwait(false); continue;
                    }
                    var cursor = capture();
                    token.ThrowIfCancellationRequested();
                    if (admit() != Admission.Ready) { await delay(3000).ConfigureAwait(false); continue; }
                    beforeDispatch?.Invoke(cursor);
                    dispatch(ValidationUri(app));
                    resume = cursor;
                    report("Steam doğrulama/güncelleme isteği gönderildi; Steam sonucu bekleniyor.");
                }
                else report("Önceki Steam isteği takip ediliyor; yeniden gönderilmiyor.");
                while (withinBudget())
                {
                    token.ThrowIfCancellationRequested();
                    var seen = observe(resume);
                    if (seen is SteamClientEvidence.Observation.Failed or SteamClientEvidence.Observation.Unknown)
                        return UpdateBatch.Outcome.RecoveryRequired;
                    if (seen == SteamClientEvidence.Observation.Completed)
                    {
                        readback();
                        return observe(resume) == SteamClientEvidence.Observation.Completed ?
                            UpdateBatch.Outcome.Verified : UpdateBatch.Outcome.RecoveryRequired;
                    }
                    await delay(2000).ConfigureAwait(false);
                }
                return UpdateBatch.Outcome.RecoveryRequired;
            }
            return UpdateBatch.Outcome.RecoveryRequired;
        }

        internal static async Task<int> SelfTest()
        {
            const uint app = 1007;
            var installed = new SteamLibrary.InstalledGame(1008, "fixture", "", "", 1, new(), 4, 0, 0, 0, "public");
            if (OtherTransfer(installed, app) || OtherTransfer(installed with { StateFlags = 6, BytesToDownload = 10 }, app) ||
                !OtherTransfer(installed with { StateFlags = 1026, BytesToDownload = 10 }, app) ||
                !OtherTransfer(installed with { StateFlags = 4, BytesToDownload = 10 }, app) ||
                !OtherTransfer(installed with { StateFlags = 0 }, app) ||
                OtherTransfer(installed with { AppId = app, StateFlags = 1026 }, app)) return 1;
            if (!TargetReady(installed) || !TargetReady(installed with { StateFlags = 6, BytesToDownload = 10 }) ||
                TargetReady(installed with { StateFlags = 1026 }) || TargetReady(installed with { StateFlags = 64 }) ||
                TargetReady(installed with { StateFlags = 4, BytesToDownload = 10 })) return 1;
            if (TargetReady(installed with { StateFlags = 6, BytesToStage = 1 }) ||
                TargetReady(installed with { StagingSize = 1 }) ||
                TargetReady(installed with { StateFlags = 6, BytesToDownload = ulong.MaxValue }) ||
                TargetReady(installed with { BytesToStage = ulong.MaxValue, BytesStaged = ulong.MaxValue }) ||
                TargetReady(installed with { StateFlags = 6, BytesDownloaded = 1 }) ||
                !OtherTransfer(installed with { StateFlags = 6, BytesToStage = 1 }, app)) return 1;
            Console.WriteLine("NATIVE_QUEUE_CLASSIFICATION_PASS cases=17");
            int sent = 0, checks = 0, reads = 0;
            var cursor = new SteamClientEvidence.Cursor(0, "fixture", 0, "fixture");
            var done = SteamClientEvidence.Observation.Completed;
            var pending = SteamClientEvidence.Observation.Pending;
            var unknown = SteamClientEvidence.Observation.Unknown;
            async Task<UpdateBatch.Outcome> Test(Func<Admission> admit, Func<SteamClientEvidence.Observation> observe, Func<bool> budget,
                CancellationToken token = default)
            {
                sent = reads = 0;
                return await RunAsync(app, admit, () => cursor, uri =>
                {
                    if (uri != "steam://validate/1007") throw new InvalidDataException("Wrong URI.");
                    sent++;
                }, c => c == cursor ? observe() : throw new InvalidDataException("Wrong cursor."),
                () => reads++, budget, _ => Task.CompletedTask, _ => { }, token);
            }
            var result = await Test(() => ++checks <= 2 ? Admission.Wait : Admission.Ready,
                () => done, () => true);
            if (result != UpdateBatch.Outcome.Verified || sent != 1 || reads != 1 || checks < 4) return 1;
            result = await Test(() => Admission.Invalid, () => done, () => true);
            if (result != UpdateBatch.Outcome.RecoveryRequired || sent != 0 || reads != 0) return 1;
            result = await Test(() => Admission.Ready, () => unknown, () => true);
            if (result != UpdateBatch.Outcome.RecoveryRequired || sent != 1 || reads != 0) return 1;
            checks = 0;
            result = await Test(() => Admission.Ready, () => ++checks == 1 ? done : unknown, () => true);
            if (result != UpdateBatch.Outcome.RecoveryRequired || sent != 1 || reads != 1) return 1;
            checks = 0;
            result = await Test(() => Admission.Wait, () => done, () => ++checks < 4);
            if (result != UpdateBatch.Outcome.RecoveryRequired || sent != 0 || reads != 0) return 1;
            checks = 0;
            result = await Test(() => Admission.Ready, () => pending, () => ++checks < 4);
            if (result != UpdateBatch.Outcome.RecoveryRequired || sent != 1 || reads != 0) return 1;
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                try { await Test(() => Admission.Ready, () => done, () => true, cts.Token); return 1; }
                catch (OperationCanceledException) { if (sent != 0 || reads != 0) return 1; }
            }
            string root = Path.Combine(Path.GetTempPath(), "SteamPatch-native-receipt-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                string log = Path.Combine(root, "content.log");
                File.WriteAllText(log, "fixture\n");
                var realCursor = SteamClientEvidence.Capture(log);
                var target = new PublicBuildBinding(app, 42, new System.Collections.Generic.Dictionary<uint, ulong> { { 1004, 123 } });
                var entry = NativeSteamReceipt.Begin(root, target, realCursor);
                var recovered = NativeSteamReceipt.Load(root);
                if (!NativeSteamReceipt.SameTarget(recovered, target) || recovered.Cursor != realCursor) return 1;
                if (NativeSteamReceipt.SameTarget(recovered, new PublicBuildBinding(app, 43, new System.Collections.Generic.Dictionary<uint, ulong> { { 1004, 123 } }))) return 1;
                try { NativeSteamReceipt.Begin(root, target, realCursor); return 1; } catch (InvalidDataException) { }
                sent = reads = 0;
                result = await RunAsync(app, () => throw new InvalidOperationException("Resume must not admit"),
                    () => throw new InvalidOperationException("Resume must not capture"), _ => sent++,
                    c => c == realCursor ? done : unknown, () => reads++, () => true, _ => Task.CompletedTask, _ => { }, default, recovered.Cursor);
                if (result != UpdateBatch.Outcome.Verified || sent != 0 || reads != 1) return 1;
                NativeSteamReceipt.Complete(root, entry);
                if (NativeSteamReceipt.Load(root) != null || NativeSteamReceipt.PendingExists(root)) return 1;
                sent = 0;
                result = await RunAsync(app, () => Admission.Ready, () => realCursor, _ =>
                {
                    if (NativeSteamReceipt.Load(root) == null) throw new InvalidOperationException("Dispatch without receipt.");
                    sent++;
                }, _ => unknown, () => { }, () => true, _ => Task.CompletedTask, _ => { }, default, null,
                    c => NativeSteamReceipt.Begin(root, target, c));
                if (result != UpdateBatch.Outcome.RecoveryRequired || sent != 1 || NativeSteamReceipt.Load(root) == null) return 1;
                File.AppendAllText(Path.Combine(root, "native-pending-v1.json"), " ");
                try { NativeSteamReceipt.Load(root); return 1; } catch (InvalidDataException) { }
            }
            finally { Directory.Delete(root, true); }
            Console.WriteLine("NATIVE_STEAM_FALLBACK_SELFTEST_PASS cases=7 actualSteamRequests=0");
            Console.WriteLine("NATIVE_STEAM_RECEIPT_SELFTEST_PASS resumeDispatches=0 tamperDenied=1");
            return 0;
        }
    }
}

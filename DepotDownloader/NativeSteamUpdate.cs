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
            => game.AppId != target && ((game.StateFlags & 0xFF1F80UL) != 0 || game.BytesToDownload != game.BytesDownloaded);
        internal enum Admission { Ready, Wait, Invalid }

        internal static Task<UpdateBatch.Outcome> ExecuteAsync(PublicBuildBinding target, Action<string> report, CancellationToken token)
        {
            string root = SteamLibrary.DefaultRoot(), log = Path.Combine(root, "logs", "content_log.txt");
            Admission Admit()
            {
                var games = SteamLibrary.Discover(root);
                var matches = games.Where(g => g.AppId == target.App && Directory.Exists(g.Directory)).ToArray();
                if (matches.Length != 1 || matches[0].Branch != "public") return Admission.Invalid;
                return (matches[0].StateFlags & 64UL) == 0 && !games.Any(g => OtherTransfer(g, target.App)) ? Admission.Ready : Admission.Wait;
            }
            var watch = Stopwatch.StartNew();
            return RunAsync(target.App, Admit, () => SteamClientEvidence.Capture(log),
                uri => { using var request = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); },
                cursor => SteamClientEvidence.Observe(log, cursor, target),
                () => SteamInstalledReadback.Verify(root, target),
                () => watch.Elapsed < TimeSpan.FromHours(24), ms => Task.Delay(ms, token), report, token);
        }

        static async Task<UpdateBatch.Outcome> RunAsync(uint app, Func<Admission> admit, Func<SteamClientEvidence.Cursor> capture,
            Action<string> dispatch, Func<SteamClientEvidence.Cursor, SteamClientEvidence.Observation> observe,
            Action readback, Func<bool> withinBudget, Func<int, Task> delay, Action<string> report, CancellationToken token)
        {
            while (withinBudget())
            {
                token.ThrowIfCancellationRequested();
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
                dispatch(ValidationUri(app));
                report("Steam doğrulama/güncelleme isteği gönderildi; Steam sonucu bekleniyor.");
                while (withinBudget())
                {
                    token.ThrowIfCancellationRequested();
                    var seen = observe(cursor);
                    if (seen is SteamClientEvidence.Observation.Failed or SteamClientEvidence.Observation.Unknown)
                        return UpdateBatch.Outcome.RecoveryRequired;
                    if (seen == SteamClientEvidence.Observation.Completed)
                    {
                        readback();
                        return observe(cursor) == SteamClientEvidence.Observation.Completed ?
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
            Console.WriteLine("NATIVE_STEAM_FALLBACK_SELFTEST_PASS cases=7 actualSteamRequests=0");
            return 0;
        }
    }
}

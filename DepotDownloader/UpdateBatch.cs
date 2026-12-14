// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DepotDownloader
{
    // Sequential scheduler only. Executor must own the actual installation lifecycle.
    internal static class UpdateBatch
    {
        internal enum Outcome { Verified, Skipped, RecoveryRequired, Cancelled, Failed }
        internal record Job(uint AppId, PublicBuildBinding Target);
        internal record Result(uint AppId, Outcome Status);
        internal static async Task<Result[]> RunAsync(IEnumerable<Job> jobs,
            Func<Job, CancellationToken, Task<Outcome>> executor, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(jobs);
            ArgumentNullException.ThrowIfNull(executor);
            var queue = jobs.Take(10001).ToArray();
            if (queue.Length > 10000 || queue.Any(j => j == null || j.AppId == 0 || j.Target == null || j.AppId != j.Target.App) ||
                queue.Select(j => j.AppId).Distinct().Count() != queue.Length)
                throw new InvalidDataException("Ambiguous update queue.");
            var results = new List<Result>(queue.Length);
            foreach (var job in queue)
            {
                if (token.IsCancellationRequested)
                {
                    results.Add(new(job.AppId, Outcome.Cancelled));
                    break;
                }
                Outcome outcome;
                try
                {
                    outcome = await executor(job, token).ConfigureAwait(false);
                    if (!Enum.IsDefined(outcome)) outcome = Outcome.RecoveryRequired;
                }
                catch (OperationCanceledException) { outcome = Outcome.RecoveryRequired; }
                catch (Exception) { outcome = Outcome.RecoveryRequired; }
                results.Add(new(job.AppId, outcome));
                // An unknown/failed transaction may have partially changed a game.
                // Never start the next title until that state has been resolved.
                if (outcome != Outcome.Verified && outcome != Outcome.Skipped) break;
            }
            return results.ToArray();
        }
    }
}

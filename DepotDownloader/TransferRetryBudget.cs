// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace DepotDownloader
{
    internal sealed class TransferRetryBudget
    {
        internal const int MaxAttempts = 8;
        internal int Attempts { get; private set; }

        internal static int DelayMilliseconds(int attempt)
        {
            if (attempt < 1 || attempt > MaxAttempts) throw new ArgumentOutOfRangeException(nameof(attempt));
            return attempt == 1 ? 0 : Math.Min(4000, 250 << (attempt - 2));
        }

        // Exhaustion is reported by the caller, with its existing resume diagnostics.
        internal async Task<bool> NextAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Attempts >= MaxAttempts) return false;
            int next = Attempts + 1;
            int delay = DelayMilliseconds(next);
            if (delay != 0) await Task.Delay(delay, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Attempts = next;
            return true;
        }
    }
}

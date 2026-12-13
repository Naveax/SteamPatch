// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace DepotDownloader
{
    internal static class TransferBudget
    {
        internal const int MiB = 1024 * 1024;
        internal const int MaxCompressedBytes = 32 * MiB;
        internal record ChunkSize(long Expanded, long Compressed);
        internal record Plan(int BudgetMiB, int RequestedWorkers, int Workers, long EstimatedWorkerBytes, long EstimatedActiveBytes);

        internal static int AutoMiB(long available)
        {
            return (int)Math.Clamp(available / (8L * MiB), 64, 256);
        }

        static long Rounded(long bytes) => checked((long)BitOperations.RoundUpToPowerOf2((ulong)Math.Max(bytes, 1)));

        internal static long WorkerBytes(ChunkSize c)
        {
            if (c.Expanded <= 0 || c.Expanded > LowSpacePatch.MaxBlockBytes ||
                c.Compressed <= 0 || c.Compressed > MaxCompressedBytes)
                throw new InvalidDataException("Chunk exceeds supported transfer bounds.");
            // Conservative allowance for pooled output and temporary encoded/decoded copies.
            // This is a concurrency estimate, not a hard process RSS limit.
            return checked(2 * Rounded(c.Expanded) + 2 * Rounded(c.Compressed) + 4L * MiB);
        }

        internal static Plan Calculate(int budgetMiB, int requested, IEnumerable<ChunkSize> chunks)
        {
            if (budgetMiB < 64 || budgetMiB > 1024) throw new ArgumentOutOfRangeException(nameof(budgetMiB));
            if (requested < 1 || requested > 64) throw new ArgumentOutOfRangeException(nameof(requested));
            long worker = 4L * MiB;
            foreach (var c in chunks) worker = Math.Max(worker, WorkerBytes(c));
            const long baseline = 16L * MiB;
            long available = (long)budgetMiB * MiB - baseline;
            if (worker > available) throw new InvalidDataException("Transfer budget cannot fit one worker; increase -memory-budget-mib.");
            int workers = (int)Math.Min(Math.Min(requested, 8), available / worker);
            return new(budgetMiB, requested, workers, worker, baseline + workers * worker);
        }
    }
}

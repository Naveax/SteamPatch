// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DepotDownloader
{
    internal sealed class ScopedChunkWriter
    {
        int active, peak;
        internal int Active => Volatile.Read(ref active);
        internal int Peak => Volatile.Read(ref peak);

        // The per-file gate is owned by the enclosing batch, not the individual task.
        internal async Task WriteAsync(string root, string name, long expectedLength, long offset,
            ReadOnlyMemory<byte> bytes, SemaphoreSlim gate, CancellationToken token)
        {
            if (expectedLength < 0 || offset < 0 || bytes.Length <= 0 || offset > expectedLength ||
                bytes.Length > expectedLength - offset)
                throw new InvalidDataException("Chunk write outside the validated target.");
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                LowSpacePatch.GuardPath(root, name);
                var stream = File.Open(Path.Combine(root, name), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                int now = Interlocked.Increment(ref active);
                try
                {
                    int prior;
                    do { prior = Peak; if (now <= prior) break; } while (Interlocked.CompareExchange(ref peak, now, prior) != prior);
                    LowSpacePatch.RequireSingleLink(stream);
                    if (stream.Length != expectedLength) throw new InvalidDataException("Target file length changed after preflight.");
                    stream.Position = offset;
                    await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                    stream.Flush(true);
                }
                finally { try { stream.Dispose(); } finally { Interlocked.Decrement(ref active); } }
            }
            finally { gate.Release(); }
        }
    }
}

// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

// SteamPatch: single-file dependency scheduling, inspired by Swintec/steam-inplace-patcher.
// Cycles are resolved by re-fetching a block rather than retaining an unbounded stash.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace DepotDownloader
{
    internal static class LowSpacePatch
    {
        internal record Block(long Offset, int Length, byte[] Hash);
        internal record Move(int Index, long Source);

        internal static void GuardPath(string root, string relative)
        {
            if (Path.IsPathRooted(relative)) throw new InvalidDataException("Rooted manifest path.");
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var full = Path.GetFullPath(Path.Combine(fullRoot, relative));
            var prefix = fullRoot + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!full.StartsWith(prefix, comparison) ||
                Path.GetRelativePath(fullRoot, full).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(p => p.Equals(".DepotDownloader", StringComparison.OrdinalIgnoreCase) ||
                        p.Equals(".steampatch-lab", StringComparison.OrdinalIgnoreCase) || p.Contains(':')))
                throw new InvalidDataException("Unsafe manifest path.");
            for (string p = full; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
            {
                if ((File.Exists(p) || Directory.Exists(p)) &&
                    (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Reparse point in manifest path.");
            }
        }
        internal static bool Matches(FileStream f, Block b, long offset)
        {
            if (offset < 0 || offset > f.Length || b.Length > f.Length - offset) return false;
            var data = new byte[b.Length];
            f.Position = offset;
            f.ReadExactly(data);
            return SHA1.HashData(data).AsSpan().SequenceEqual(b.Hash);
        }

        // Returns target indices needing network data. Every reused chunk is verified before writing.
        internal static List<int> Prepare(FileStream f, long targetLength, Block[] targets,
            Block[] old, CancellationToken token)
        {
            if (targetLength < 0) throw new InvalidDataException("Invalid file length");
            long end = 0;
            foreach (var b in targets)
            {
                if (b.Offset != end || b.Length <= 0 || b.Hash.Length != 20 || b.Length > targetLength - end)
                    throw new InvalidDataException("Invalid target chunk coverage");
                end += b.Length;
            }
            if (end != targetLength) throw new InvalidDataException("Incomplete target chunk coverage");
            var source = new Dictionary<string, List<Block>>();
            foreach (var b in old)
            {
                var k = Convert.ToHexString(b.Hash);
                if (!source.TryGetValue(k, out var entries)) source[k] = entries = new();
                entries.Add(b);
            }
            var moves = new Dictionary<int, Move>();
            var missing = new HashSet<int>();
            for (int i = 0; i < targets.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var b = targets[i];
                if (Matches(f, b, b.Offset)) continue;
                if (source.TryGetValue(Convert.ToHexString(b.Hash), out var candidates))
                {
                    var match = candidates.FirstOrDefault(c => c.Length == b.Length && Matches(f, b, c.Offset));
                    if (match != null) { moves[i] = new Move(i, match.Offset); continue; }
                }
                missing.Add(i);
            }

            // A reader must execute before any move overwriting its source.
            // Network writes are deferred until every local read has finished.
            var edges = new Dictionary<int, List<int>>();
            var degree = moves.Keys.ToDictionary(i => i, _ => 0);
            foreach (var m in moves.Values)
            {
                var endRead = checked(m.Source + targets[m.Index].Length);
                int lo = 0, hi = targets.Length;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (targets[mid].Offset + targets[mid].Length <= m.Source) lo = mid + 1;
                    else hi = mid;
                }
                var list = new List<int>();
                for (int j = lo; j < targets.Length && targets[j].Offset < endRead; j++)
                    if (j != m.Index && moves.ContainsKey(j)) { list.Add(j); degree[j]++; }
                edges[m.Index] = list;
            }
            if (f.Length < targetLength) f.SetLength(targetLength);
            var ready = new Queue<int>(degree.Where(x => x.Value == 0).Select(x => x.Key));
            var pending = new HashSet<int>(moves.Keys);
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                // Drop one local read in a cycle; fetch the target from CDN later.
                bool fetch = ready.Count == 0;
                int i = fetch ? pending.First() : ready.Dequeue();
                if (!pending.Remove(i)) continue;
                var b = targets[i];
                if (fetch) missing.Add(i);
                else
                {
                    var data = new byte[b.Length];
                    f.Position = moves[i].Source;
                    f.ReadExactly(data);
                    if (!SHA1.HashData(data).AsSpan().SequenceEqual(b.Hash)) missing.Add(i);
                    else { f.Position = b.Offset; f.Write(data); }
                }
                foreach (int j in edges[i])
                    if (pending.Contains(j) && --degree[j] == 0) ready.Enqueue(j);
            }
            f.SetLength(targetLength);
            f.Flush(true);
            return missing.OrderBy(i => i).ToList();
        }
    }
}

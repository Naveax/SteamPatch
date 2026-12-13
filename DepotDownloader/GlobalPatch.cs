// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace DepotDownloader
{
    internal static class GlobalPatch
    {
        internal record Target(string Name, long Length, LowSpacePatch.Block[] Blocks);
        internal record Result(long MovedBytes, int Moves, int Cycles, int Deferred, int PeakStash, bool Skipped, int PeakDurableBytes = 0);
        record Move(string Name, LowSpacePatch.Block Block, CrossFileIndex.Source Source);
        static readonly StringComparer Names = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        static (string, int) Key(LowSpacePatch.Block b) => (Convert.ToHexString(b.Hash), b.Length);
        static Result Skip() => new(0, 0, 0, 0, 0, true);

        static byte[] Read(string root, CrossFileIndex.Source source, LowSpacePatch.Block target)
        {
            LowSpacePatch.GuardPath(root, source.Name);
            try
            {
                using var f = File.Open(Path.Combine(root, source.Name), FileMode.Open, FileAccess.Read, FileShare.Read);
                LowSpacePatch.RequireSingleLink(f);
                if (source.Block.Offset < 0 || source.Block.Offset > f.Length || target.Length > f.Length - source.Block.Offset)
                    return null;
                var bytes = new byte[target.Length];
                f.Position = source.Block.Offset;
                f.ReadExactly(bytes);
                return SHA1.HashData(bytes).AsSpan().SequenceEqual(target.Hash) ? bytes : null;
            }
            catch (IOException) { return null; }
        }

        static bool CanRead(string root, CrossFileIndex.Source source, LowSpacePatch.Block target)
        {
            LowSpacePatch.GuardPath(root, source.Name);
            try
            {
                using var f = File.Open(Path.Combine(root, source.Name), FileMode.Open, FileAccess.Read, FileShare.Read);
                LowSpacePatch.RequireSingleLink(f);
                return LowSpacePatch.Matches(f, target, source.Block.Offset);
            }
            catch (IOException) { return false; }
        }

        internal static Result Apply(string root, Target[] targets, IEnumerable<CrossFileIndex.Source> sources,
            CancellationToken token, int stashLimit = 8 * 1024 * 1024, Action<int> durableWriteProgress = null, DurableStash durable = null)
        {
            if (stashLimit < 0 || stashLimit > 64 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(stashLimit));
            const int nodeLimit = 250000;
            const int edgeLimit = 1000000;
            string Canonical(string name) => Path.GetFullPath(Path.Combine(root, name));
            var names = new HashSet<string>(Names);
            long blocks = 0;
            foreach (var target in targets)
            {
                token.ThrowIfCancellationRequested();
                LowSpacePatch.GuardPath(root, target.Name);
                if (!names.Add(Canonical(target.Name))) throw new InvalidDataException("Duplicate global target.");
                LowSpacePatch.ValidateBlocks(target.Length, target.Blocks);
                blocks += target.Blocks.Length;
            }
            if (blocks > nodeLimit) return Skip();
            var index = new Dictionary<(string, int), List<CrossFileIndex.Source>>();
            int sourceCount = 0;
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                if (++sourceCount > nodeLimit) return Skip();
                var b = source.Block;
                if (b.Length <= 0 || b.Length > LowSpacePatch.MaxBlockBytes || b.Offset < 0 ||
                    b.Offset > long.MaxValue - b.Length || b.Hash == null || b.Hash.Length != 20) continue;
                if (!index.TryGetValue(Key(b), out var list)) index[Key(b)] = list = new();
                // Bound candidate verification cost; lack of a donor is recoverable via CDN.
                if (list.Count < 32) list.Add(source);
            }
            bool possible = targets.Any(t => t.Blocks.Any(b => index.TryGetValue(Key(b), out var list) &&
                list.Any(s => !Names.Equals(Canonical(s.Name), Canonical(t.Name)))));
            if (!possible && (durable == null || durable.Bytes == 0)) return Skip();

            var moves = new List<Move>();
            foreach (var t in targets)
            {
                token.ThrowIfCancellationRequested();
                var path = Canonical(t.Name);
                using var current = File.Exists(path) ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
                if (current != null) LowSpacePatch.RequireSingleLink(current);
                foreach (var b in t.Blocks)
                {
                    token.ThrowIfCancellationRequested();
                    if (current != null && LowSpacePatch.Matches(current, b, b.Offset)) continue;
                    if (durable != null && durable.Contains(b))
                    {
                        moves.Add(new(t.Name, b, null)); continue;
                    }
                    if (!index.TryGetValue(Key(b), out var candidates)) continue;
                    foreach (var s in candidates)
                    {
                        bool valid = Names.Equals(Canonical(s.Name), path)
                            ? current != null && LowSpacePatch.Matches(current, b, s.Block.Offset)
                            : CanRead(root, s, b);
                        if (!valid) continue;
                        moves.Add(new(t.Name, b, s)); break;
                    }
                }
            }
            if (moves.Count == 0) return new(0, 0, 0, 0, 0, false);

            var writers = Enumerable.Range(0, moves.Count).GroupBy(i => Canonical(moves[i].Name), Names)
                .ToDictionary(g => g.Key, g => g.OrderBy(i => moves[i].Block.Offset).ToArray(), Names);
            var edges = new List<int>[moves.Count];
            var degree = new int[moves.Count];
            int edgeCount = 0;
            for (int i = 0; i < moves.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var m = moves[i]; edges[i] = new();
                if (m.Source == null || !writers.TryGetValue(Canonical(m.Source.Name), out var ids)) continue;
                long start = m.Source.Block.Offset, end = checked(start + m.Block.Length);
                int lo = 0, hi = ids.Length;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2; var b = moves[ids[mid]].Block;
                    if (b.Offset + b.Length <= start) lo = mid + 1; else hi = mid;
                }
                for (int j = lo; j < ids.Length && moves[ids[j]].Block.Offset < end; j++)
                {
                    int writer = ids[j]; if (writer == i) continue;
                    if (++edgeCount > edgeLimit) return Skip();
                    edges[i].Add(writer); degree[writer]++;
                }
            }

            var ready = new Queue<int>(Enumerable.Range(0, moves.Count).Where(i => degree[i] == 0));
            var pending = new HashSet<int>(Enumerable.Range(0, moves.Count));
            var candidatesLeft = new Queue<int>(Enumerable.Range(0, moves.Count)
                .Where(i => moves[i].Source != null && edges[i].Count != 0));
            var released = new bool[moves.Count];
            var stash = new Dictionary<int, byte[]>();
            var diskStash = new HashSet<int>();
            var diskUsers = new Dictionary<(string, int), int>();
            long moved = 0; int writes = 0, cycles = 0, deferred = 0, held = 0, peak = 0;
            void Release(int id)
            {
                if (released[id]) return;
                released[id] = true;
                foreach (int next in edges[id]) if (pending.Contains(next) && --degree[next] == 0) ready.Enqueue(next);
            }
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                if (ready.Count == 0)
                {
                    while (candidatesLeft.Count > 0 && (!pending.Contains(candidatesLeft.Peek()) || released[candidatesLeft.Peek()])) candidatesLeft.Dequeue();
                    if (candidatesLeft.Count == 0) throw new InvalidDataException("Global dependency graph stalled.");
                    int id = candidatesLeft.Dequeue(); var m = moves[id]; cycles++;
                    var data = durable != null
                        ? (durable.CanSave(m.Block) ? Read(root, m.Source, m.Block) : null)
                        : (m.Block.Length <= stashLimit - held ? Read(root, m.Source, m.Block) : null);
                    if (data != null && durable != null && durable.TrySave(m.Block, data))
                    {
                        diskStash.Add(id);
                        var key = Key(m.Block); diskUsers.TryGetValue(key, out int users); diskUsers[key] = users + 1;
                    }
                    else if (data != null && durable == null) { stash.Add(id, data); held += data.Length; peak = Math.Max(peak, held); }
                    else { pending.Remove(id); deferred++; }
                    Release(id); continue;
                }
                int i = ready.Dequeue(); if (!pending.Remove(i)) continue;
                var move = moves[i];
                byte[] bytes;
                bool fromDisk = diskStash.Remove(i);
                if (fromDisk || move.Source == null) bytes = durable.Read(move.Block);
                else if (stash.Remove(i, out bytes)) held -= bytes.Length;
                else bytes = Read(root, move.Source, move.Block);
                if (bytes == null) deferred++;
                else
                {
                    LowSpacePatch.GuardPath(root, move.Name);
                    using var dst = File.Open(Canonical(move.Name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    LowSpacePatch.RequireSingleLink(dst);
                    dst.Position = move.Block.Offset; dst.Write(bytes); dst.Flush(true);
                    moved += bytes.Length; writes++;
                    durableWriteProgress?.Invoke(writes);
                    if (fromDisk)
                    {
                        var key = Key(move.Block);
                        if (--diskUsers[key] == 0) { diskUsers.Remove(key); durable.ReleaseNew(move.Block); }
                    }
                }
                Release(i);
            }
            return new(moved, writes, cycles, deferred, peak, false, durable?.PeakBytes ?? 0);
        }
    }
}

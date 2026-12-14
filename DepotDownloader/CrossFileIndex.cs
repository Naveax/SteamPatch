// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace DepotDownloader
{
    internal sealed class CrossFileIndex
    {
        internal record Source(string Name, LowSpacePatch.Block Block);
        readonly string root;
        readonly Dictionary<(string Hash, int Length), List<Source>> entries = new();
        internal const int MaximumSources = 250000;
        internal int SourceCount { get; private set; }
        internal bool Truncated { get; private set; }

        internal CrossFileIndex(string root, IEnumerable<Source> sources, int limit = MaximumSources, CancellationToken token = default)
        {
            if (limit < 1 || limit > MaximumSources) throw new ArgumentOutOfRangeException(nameof(limit));
            this.root = root;
            int seen = 0;
            string previousName = null;
            bool previousExists = false;
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                if (++seen > limit) { Truncated = true; break; }
                // Manifest chunks arrive grouped by filename. Guard once per
                // consecutive source path here, and guard again before every read.
                if (previousName == null || !string.Equals(previousName, source.Name, StringComparison.Ordinal))
                {
                    LowSpacePatch.GuardPath(root, source.Name);
                    previousName = source.Name;
                    previousExists = File.Exists(Path.Combine(root, source.Name));
                }
                if (!previousExists) continue;
                if (source.Block.Offset < 0 || source.Block.Length <= 0 || source.Block.Length > LowSpacePatch.MaxBlockBytes ||
                    source.Block.Hash == null || source.Block.Hash.Length != 20 || source.Block.Offset > long.MaxValue - source.Block.Length) continue;
                var hash = (Convert.ToHexString(source.Block.Hash), source.Block.Length);
                if (!entries.TryGetValue(hash, out var matches)) entries[hash] = matches = new();
                if (matches.Count < 32) { matches.Add(source); SourceCount++; }
                else Truncated = true;
            }
        }

        internal bool HasMatching(LowSpacePatch.Block target, CancellationToken token = default)
        {
            if (target == null || target.Length <= 0 || target.Length > LowSpacePatch.MaxBlockBytes || target.Hash?.Length != 20) return false;
            if (!entries.TryGetValue((Convert.ToHexString(target.Hash), target.Length), out var matches)) return false;
            foreach (var source in matches)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    LowSpacePatch.GuardPath(root, source.Name);
                    using var stream = File.Open(Path.Combine(root, source.Name), FileMode.Open, FileAccess.Read, FileShare.Read);
                    LowSpacePatch.RequireSingleLink(stream);
                    if (LowSpacePatch.Matches(stream, target, source.Block.Offset)) return true;
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
            }
            return false;
        }
        internal byte[] TryRead(LowSpacePatch.Block target)
        {
            if (target.Length <= 0 || target.Length > LowSpacePatch.MaxBlockBytes || target.Hash == null || target.Hash.Length != 20) return null;
            if (!entries.TryGetValue((Convert.ToHexString(target.Hash), target.Length), out var matches)) return null;
            foreach (var source in matches)
            {
                if (source.Block.Length != target.Length) continue;
                try
                {
                    LowSpacePatch.GuardPath(root, source.Name);
                    using var stream = File.Open(Path.Combine(root, source.Name), FileMode.Open, FileAccess.Read, FileShare.Read);
                    LowSpacePatch.RequireSingleLink(stream);
                    if (source.Block.Offset < 0 || source.Block.Offset > stream.Length ||
                        target.Length > stream.Length - source.Block.Offset) continue;
                    var data = new byte[target.Length];
                    stream.Position = source.Block.Offset;
                    stream.ReadExactly(data);
                    if (SHA1.HashData(data).AsSpan().SequenceEqual(target.Hash)) return data;
                }
                catch (IOException) { } // unavailable or corrupt sources are fetched from CDN
            }
            return null;
        }
    }
}

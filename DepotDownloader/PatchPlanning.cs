// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using SteamKit2;

namespace DepotDownloader
{
    internal static class PatchPlanning
    {
        internal record Estimate(long TargetBytes, long ExistingBytes, long GrowthBytes, long AllocationGrowthBytes, long SamePositionBytes, long DownloadUpperBytes, long CompressedUpperBytes, int Files, int Chunks, long DonorCandidateBytes, bool DonorIndexTruncated);

        internal static void ValidateManifest(DepotManifest manifest, uint depot, ulong gid)
        {
            if (manifest == null || manifest.DepotID != depot || manifest.ManifestGID != gid || manifest.FilenamesEncrypted)
                throw new InvalidDataException("Manifest identity or filename state mismatch.");
        }

        internal static void ValidatePaths(string root, IEnumerable<DepotManifest.FileData> files)
        {
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var paths = new Dictionary<string, bool>(comparer);
            foreach (var f in files)
            {
                LowSpacePatch.GuardPath(root, f.FileName);
                if (!string.IsNullOrEmpty(f.LinkTarget)) throw new InvalidDataException("Manifest links are not supported in low-space mode.");
                var path = Path.GetFullPath(Path.Combine(root, f.FileName));
                bool dir = f.Flags.HasFlag(EDepotFileFlag.Directory);
                if (!paths.TryAdd(path, dir) && (!dir || !paths[path]))
                    throw new InvalidDataException("Duplicate or conflicting manifest path: " + f.FileName);
                if (dir)
                {
                    if (File.Exists(path)) throw new InvalidDataException("Directory conflicts with existing file.");
                    continue;
                }
                if (Directory.Exists(path)) throw new InvalidDataException("File conflicts with existing directory.");
                if (f.FileHash == null || f.FileHash.Length != 20) throw new InvalidDataException("Invalid file hash.");
                LowSpacePatch.ValidateBlocks(checked((long)f.TotalSize), f.Chunks.OrderBy(c => c.Offset)
                    .Select(c => new LowSpacePatch.Block(checked((long)c.Offset), checked((int)c.UncompressedLength), c.ChunkID)).ToArray());
                if (File.Exists(path))
                {
                    using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    LowSpacePatch.RequireSingleLink(stream);
                }
            }
            foreach (var path in paths.Keys)
                for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                    if ((paths.TryGetValue(parent, out var dir) && !dir) || File.Exists(parent))
                        throw new InvalidDataException("File is an ancestor of another manifest path.");
        }

        internal static Estimate Measure(string root, IEnumerable<DepotManifest.FileData> files, bool scan, CancellationToken token, long allocationUnit, CrossFileIndex donors = null, Action<long, long> report = null)
        {
            long target = 0, existing = 0, growth = 0, allocation = 0, same = 0, compressed = 0, donorBytes = 0;
            int count = 0, chunks = 0;
            long scanned = 0, totalScan = 0;
            var watch = Stopwatch.StartNew();
            if (report != null && scan)
            {
                var snapshot = files.ToArray();
                files = snapshot;
                totalScan = snapshot.Where(f => !f.Flags.HasFlag(EDepotFileFlag.Directory)).Aggregate(0L, (sum, f) => checked(sum + (long)f.TotalSize));
                report(0, totalScan);
            }
            foreach (var f in files)
            {
                token.ThrowIfCancellationRequested();
                if (f.Flags.HasFlag(EDepotFileFlag.Directory)) continue;
                var path = Path.Combine(root, f.FileName);
                var info = new FileInfo(path);
                long length = info.Exists ? info.Length : 0;
                long size = checked((long)f.TotalSize);
                target = checked(target + size);
                existing = checked(existing + length);
                // Compressed and sparse existing files may allocate more on rewrite.
                growth = checked(growth + LowSpacePatch.RequiredGrowth(length, size,
                    info.Exists && (info.Attributes & (FileAttributes.SparseFile | FileAttributes.Compressed)) != 0));
                count++;
                using var stream = info.Exists ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
                    scan ? FileOptions.SequentialScan : FileOptions.None) : null;
                if (stream != null)
                {
                    LowSpacePatch.RequireSingleLink(stream);
                    if (stream.Length != length) throw new IOException("File length changed before planning.");
                }
                allocation = checked(allocation + DiskBudget.Growth(length, size, stream == null ? 0 : DiskBudget.Allocated(stream),
                    info.Exists && (info.Attributes & (FileAttributes.SparseFile | FileAttributes.Compressed)) != 0, allocationUnit));
                if (!scan) continue;
                foreach (var c in f.Chunks.OrderBy(c => c.Offset))
                {
                    token.ThrowIfCancellationRequested();
                    chunks++;
                    var b = new LowSpacePatch.Block(checked((long)c.Offset), checked((int)c.UncompressedLength), c.ChunkID);
                    if (stream != null && LowSpacePatch.MatchesAtLength(stream, b, b.Offset, length)) same = checked(same + b.Length);
                    else
                    {
                        compressed = checked(compressed + c.CompressedLength);
                        if (donors?.HasMatching(b, token) == true) donorBytes = checked(donorBytes + b.Length);
                    }
                    scanned = checked(scanned + b.Length);
                    if (report != null && watch.ElapsedMilliseconds >= 1000)
                    {
                        report(scanned, totalScan); watch.Restart();
                    }
                }
                if (stream != null && stream.Length != length) throw new IOException("File length changed during planning.");
            }
            if (report != null && scan)
            {
                if (scanned != totalScan) throw new InvalidDataException("Scan coverage mismatch.");
                report(scanned, totalScan);
            }
            return new(target, existing, growth, allocation, same, target - same, compressed, count, chunks, donorBytes, donors?.Truncated ?? false);
        }
    }
}

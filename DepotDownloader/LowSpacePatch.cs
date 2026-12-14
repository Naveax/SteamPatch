// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

// SteamPatch: single-file dependency scheduling, inspired by Swintec/steam-inplace-patcher.
// Cycles use a bounded stash; overflow falls back to CDN recovery.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Threading;

namespace DepotDownloader
{
    internal static class LowSpacePatch
    {
        internal record Block(long Offset, int Length, byte[] Hash);
        internal record Move(int Index, long Source);

        [StructLayout(LayoutKind.Sequential)]
        struct FileInfoWin
        {
            public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
                Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoWin info);

        [StructLayout(LayoutKind.Explicit, Size = 256)]
        struct Statx
        {
            [FieldOffset(0)] public uint Mask;
            [FieldOffset(16)] public uint Links;
            [FieldOffset(32)] public ulong Inode;
            [FieldOffset(136)] public uint DeviceMajor;
            [FieldOffset(140)] public uint DeviceMinor;
        }

        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        static extern int StatxLinux(int fd, string path, int flags, uint mask, out Statx data);

        internal static string HandleIdentity(FileStream file)
        {
            RequireSingleLink(file);
            if (OperatingSystem.IsWindows())
            {
                if (!GetFileInformationByHandle(file.SafeFileHandle, out var info)) throw new IOException("File identity unavailable.");
                return FormattableString.Invariant($"win:{info.Volume:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}:{info.CreationHigh:X8}{info.CreationLow:X8}");
            }
            if (OperatingSystem.IsLinux())
            {
                const int emptyPath = 0x1000;
                const uint inodeMask = 0x100;
                if (StatxLinux(file.SafeFileHandle.DangerousGetHandle().ToInt32(), "", emptyPath, inodeMask, out var info) != 0 ||
                   (info.Mask & inodeMask) == 0) throw new IOException("File identity unavailable.");
                return FormattableString.Invariant($"linux:{info.DeviceMajor:X8}:{info.DeviceMinor:X8}:{info.Inode:X16}");
            }
            throw new PlatformNotSupportedException("File identity unavailable.");
        }

        internal static void RequireSingleLink(FileStream file)
        {
            if (OperatingSystem.IsWindows())
            {
                if (!GetFileInformationByHandle(file.SafeFileHandle, out var info) ||
                    info.Links != 1 || (info.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Unsafe hard-linked or reparse-point file handle.");
            }
            else if (OperatingSystem.IsLinux())
            {
                const int emptyPath = 0x1000;
                const uint linkMask = 0x4;
                if (StatxLinux(file.SafeFileHandle.DangerousGetHandle().ToInt32(), "", emptyPath, linkMask, out var info) != 0 ||
                    (info.Mask & linkMask) == 0 || info.Links != 1)
                    throw new IOException("Unsafe hard-linked file or link count unavailable.");
            }
            else throw new PlatformNotSupportedException("Low-space handle validation requires Windows or Linux.");
        }

        internal static void GuardMetadata(string full)
        {
            for (string p = Path.GetFullPath(full); !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(p); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Reparse point in protected path.");
            }
        }

        internal static long RequiredGrowth(long existing, long target, bool sparse = false)
        {
            if (existing < 0 || target < 0) throw new InvalidDataException("Negative file length.");
            return sparse ? target : Math.Max(0, target - existing);
        }

        internal static void GuardPath(string root, string relative)
        {
            if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(p => p is "." or ".." || string.IsNullOrEmpty(p)))
                throw new InvalidDataException("Rooted or ambiguous manifest path.");
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var full = Path.GetFullPath(Path.Combine(fullRoot, relative));
            var prefix = fullRoot + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!full.StartsWith(prefix, comparison) ||
                Path.GetRelativePath(fullRoot, full).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(p => p.Equals(".DepotDownloader", StringComparison.OrdinalIgnoreCase) ||
                        p.Equals(".steampatch-lab", StringComparison.OrdinalIgnoreCase) ||
                        p.Equals(".steampatch-lock", StringComparison.OrdinalIgnoreCase) || p.Contains(':')))
                throw new InvalidDataException("Unsafe manifest path.");
            if (OperatingSystem.IsWindows())
            {
                foreach (var part in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                {
                    var stem = part.Split('.')[0].ToUpperInvariant();
                    if (part.Length == 0 || part.EndsWith(' ') || part.EndsWith('.') ||
                        stem is "CON" or "PRN" or "AUX" or "NUL" ||
                        (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])))
                        throw new InvalidDataException("Ambiguous Windows path.");
                }
            }
            GuardMetadata(full);
        }
        internal static bool Matches(FileStream f, Block b, long offset)
            => MatchesAtLength(f, b, offset, f.Length);

        // A sequential read-only scan captures the length once and rechecks it
        // at the end. Short reads still fail rather than becoming a match.
        internal static bool MatchesAtLength(FileStream f, Block b, long offset, long length)
        {
            if (b == null || b.Hash == null || b.Hash.Length != 20 || b.Length <= 0 || b.Length > MaxBlockBytes ||
                length < 0 || offset < 0 || offset > length || b.Length > length - offset) return false;
            var buffer = ArrayPool<byte>.Shared.Rent(b.Length);
            try
            {
                var data = buffer.AsSpan(0, b.Length);
                if (f.Position != offset) f.Position = offset;
                f.ReadExactly(data);
                Span<byte> hash = stackalloc byte[20];
                SHA1.HashData(data, hash);
                return hash.SequenceEqual(b.Hash);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        internal const int MaxBlockBytes = 16 * 1024 * 1024;

        internal static void ValidateBlocks(long targetLength, Block[] targets)
        {
            if (targetLength < 0) throw new InvalidDataException("Invalid file length");
            long end = 0;
            foreach (var b in targets)
            {
                if (b.Offset != end || b.Length <= 0 || b.Length > MaxBlockBytes || b.Hash == null || b.Hash.Length != 20 || b.Length > targetLength - end)
                    throw new InvalidDataException("Invalid target chunk coverage");
                end += b.Length;
            }
            if (end != targetLength) throw new InvalidDataException("Incomplete target chunk coverage");
        }

        // Returns target indices needing network data. Every reused chunk is verified before writing.
        internal static List<int> Prepare(FileStream f, long targetLength, Block[] targets,
            Block[] old, CancellationToken token, DurableStash durable = null, Action<int> durableWriteProgress = null)
        {
            RequireSingleLink(f);
            ValidateBlocks(targetLength, targets);
            // Unchanged files need no donor index, length mutation or durable flush.
            Dictionary<(string Hash, int Length), List<Block>> source = null;
            void BuildSource()
            {
                if (source != null) return;
                source = new();
                foreach (var b in old)
                {
                    token.ThrowIfCancellationRequested();
                    if (b == null || b.Hash == null || b.Hash.Length != 20 || b.Length <= 0 || b.Length > MaxBlockBytes ||
                        b.Offset < 0 || b.Offset > long.MaxValue - b.Length) continue;
                    var k = (Convert.ToHexString(b.Hash), b.Length);
                    if (!source.TryGetValue(k, out var entries)) source[k] = entries = new();
                    entries.Add(b);
                }
            }
            var moves = new Dictionary<int, Move>();
            var missing = new HashSet<int>();
            for (int i = 0; i < targets.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var b = targets[i];
                if (Matches(f, b, b.Offset)) continue;
                if (durable != null && durable.Contains(b))
                {
                    moves[i] = new Move(i, -1); continue;
                }
                BuildSource();
                if (source.TryGetValue((Convert.ToHexString(b.Hash), b.Length), out var candidates))
                {
                    var match = candidates.FirstOrDefault(c => c.Length == b.Length && Matches(f, b, c.Offset));
                    if (match != null) { moves[i] = new Move(i, match.Offset); continue; }
                }
                missing.Add(i);
            }

            if (moves.Count == 0)
            {
                if (f.Length != targetLength)
                {
                    f.SetLength(targetLength);
                    f.Flush(true);
                }
                return missing.OrderBy(i => i).ToList();
            }

            // A reader must execute before any move overwriting its source.
            // Network writes are deferred until every local read has finished.
            var edges = new Dictionary<int, List<int>>();
            var degree = moves.Keys.ToDictionary(i => i, _ => 0);
            foreach (var m in moves.Values)
            {
                if (m.Source == -1) { edges[m.Index] = new(); continue; }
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
            var cycleCandidates = new Queue<int>(moves.Keys.Where(i => moves[i].Source >= 0 && edges[i].Count != 0));
            const int stashLimit = 8 * 1024 * 1024;
            int stashBytes = 0;
            var stash = new Dictionary<int, byte[]>();
            var diskStash = new HashSet<int>();
            var diskUsers = new Dictionary<string, int>(StringComparer.Ordinal);
            int writes = 0;
            string DiskKey(Block b) => Convert.ToHexString(b.Hash) + "-" + b.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            void WriteBlock(Block b, ReadOnlySpan<byte> bytes)
            {
                f.Position = b.Offset; f.Write(bytes);
                if (durable != null || durableWriteProgress != null)
                {
                    f.Flush(true);
                    durableWriteProgress?.Invoke(++writes);
                }
            }
            var released = new HashSet<int>();
            void Release(int id)
            {
                if (!released.Add(id)) return;
                foreach (int j in edges[id])
                    if (pending.Contains(j) && --degree[j] == 0) ready.Enqueue(j);
            }
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                if (ready.Count == 0)
                {
                    while (cycleCandidates.Count > 0 && (!pending.Contains(cycleCandidates.Peek()) || released.Contains(cycleCandidates.Peek())))
                        cycleCandidates.Dequeue();
                    if (cycleCandidates.Count == 0) throw new InvalidDataException("Single-file dependency graph stalled.");
                    int cycle = cycleCandidates.Dequeue();
                    var block = targets[cycle];
                    if (durable != null ? durable.CanSave(block) : block.Length <= stashLimit - stashBytes)
                    {
                        var data = new byte[block.Length];
                        f.Position = moves[cycle].Source;
                        f.ReadExactly(data);
                        if (SHA1.HashData(data).AsSpan().SequenceEqual(block.Hash))
                        {
                            if (durable != null)
                            {
                                if (!durable.TrySave(block, data)) throw new IOException("Recovery cache budget changed during serial patch.");
                                diskStash.Add(cycle);
                                var key = DiskKey(block); diskUsers.TryGetValue(key, out int users); diskUsers[key] = users + 1;
                            }
                            else
                            {
                                stash.Add(cycle, data);
                                stashBytes += data.Length;
                            }
                            Release(cycle);
                            continue;
                        }
                    }
                    pending.Remove(cycle);
                    missing.Add(cycle);
                    Release(cycle);
                    continue;
                }
                int i = ready.Dequeue();
                if (!pending.Remove(i)) continue;
                var b = targets[i];
                bool fromDisk = diskStash.Remove(i);
                if (fromDisk || moves[i].Source == -1)
                {
                    WriteBlock(b, durable.Read(b));
                    if (fromDisk)
                    {
                        var key = DiskKey(b);
                        if (--diskUsers[key] == 0) { diskUsers.Remove(key); durable.ReleaseNew(b); }
                    }
                }
                else if (stash.Remove(i, out var saved))
                {
                    stashBytes -= saved.Length;
                    WriteBlock(b, saved);
                }
                else
                {
                    var data = ArrayPool<byte>.Shared.Rent(b.Length);
                    try
                    {
                        var bytes = data.AsSpan(0, b.Length);
                        f.Position = moves[i].Source;
                        f.ReadExactly(bytes);
                        if (!SHA1.HashData(bytes).AsSpan().SequenceEqual(b.Hash)) missing.Add(i);
                        else WriteBlock(b, bytes);
                    }
                    finally { ArrayPool<byte>.Shared.Return(data); }
                }
                Release(i);
            }
            if (f.Length != targetLength) f.SetLength(targetLength);
            f.Flush(true);
            return missing.OrderBy(i => i).ToList();
        }
    }
}

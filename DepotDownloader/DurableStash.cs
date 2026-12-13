// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace DepotDownloader
{
    // Bounded content-addressed crash recovery cache. Never trust cached bytes without hashing.
    internal sealed class DurableStash
    {
        readonly string path;
        readonly int limit;
        readonly Dictionary<string, int> entries = new(StringComparer.Ordinal);
        readonly HashSet<string> initial = new(StringComparer.Ordinal);
        internal int Bytes { get; private set; }
        internal int PeakBytes { get; private set; }

        internal DurableStash(string metadata, IEnumerable<PatchReceipt> targets, int limit)
        {
            if (limit < 0 || limit > 64 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(limit));
            this.limit = limit;
            LowSpacePatch.GuardMetadata(metadata);
            var binding = string.Join(";", targets.OrderBy(t => t.Depot).Select(t => FormattableString.Invariant($"{t.App}:{t.Depot}:{t.Target}")));
            path = Path.Combine(metadata, "global-stash-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(binding))));
            foreach (var dir in Directory.EnumerateFileSystemEntries(metadata, "global-stash-*"))
                if (!Path.GetFullPath(dir).Equals(Path.GetFullPath(path), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidDataException("Recovery stash belongs to a different target set; resume the exact prior selection.");
            LowSpacePatch.GuardMetadata(path);
            if (File.Exists(path)) throw new InvalidDataException("Recovery stash path is not a directory.");
            if (!Directory.Exists(path)) return;
            foreach (var file in Directory.EnumerateFileSystemEntries(path))
            {
                LowSpacePatch.GuardMetadata(file);
                var name = Path.GetFileName(file);
                if (name.EndsWith(".tmp", StringComparison.Ordinal) && Guid.TryParseExact(name[..^4], "N", out _) && File.Exists(file))
                {
                    File.Delete(file); // incomplete uncommitted staging; no source overwrite depended on it
                    continue;
                }
                var parts = name.Split('-');
                if (parts.Length != 2 || parts[0].Length != 40 || !parts[0].All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F') ||
                    !int.TryParse(parts[1], out int length) || length <= 0 || length > LowSpacePatch.MaxBlockBytes ||
                    name != Key(new(0, length, Convert.FromHexString(parts[0]))))
                    throw new InvalidDataException("Unexpected recovery stash entry.");
                using var f = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                LowSpacePatch.RequireSingleLink(f);
                if (f.Length != length || !SHA1.HashData(f).AsSpan().SequenceEqual(Convert.FromHexString(parts[0])))
                    throw new InvalidDataException("Corrupt recovery stash; preserve for inspection.");
                Bytes = checked(Bytes + length);
                if (Bytes > limit) throw new InvalidDataException("Recovery stash exceeds budget.");
                entries.Add(name, length); initial.Add(name);
            }
            PeakBytes = Bytes;
        }

        static string Key(LowSpacePatch.Block b) => Convert.ToHexString(b.Hash) + "-" + b.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        internal bool Contains(LowSpacePatch.Block b) => entries.ContainsKey(Key(b));
        internal bool CanSave(LowSpacePatch.Block b) => Contains(b) || b.Length <= limit - Bytes;
        internal bool TrySave(LowSpacePatch.Block b, byte[] data)
        {
            if (data.Length != b.Length || !SHA1.HashData(data).AsSpan().SequenceEqual(b.Hash)) throw new InvalidDataException("Invalid stash data.");
            if (Contains(b)) return true;
            if (!CanSave(b)) return false;
            Directory.CreateDirectory(path); LowSpacePatch.GuardMetadata(path);
            string temp = Path.Combine(path, Guid.NewGuid().ToString("N") + ".tmp"), key = Key(b);
            try
            {
                using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { stream.Write(data); stream.Flush(true); }
                File.Move(temp, Path.Combine(path, key));
                entries.Add(key, b.Length); Bytes += b.Length; PeakBytes = Math.Max(PeakBytes, Bytes);
                return true;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        internal byte[] Read(LowSpacePatch.Block b)
        {
            if (!Contains(b)) throw new InvalidDataException("Missing recovery stash block.");
            string file = Path.Combine(path, Key(b)); LowSpacePatch.GuardMetadata(file);
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            LowSpacePatch.RequireSingleLink(stream);
            if (stream.Length != b.Length) throw new InvalidDataException("Recovery stash length mismatch.");
            var data = new byte[b.Length]; stream.ReadExactly(data);
            if (!SHA1.HashData(data).AsSpan().SequenceEqual(b.Hash)) throw new InvalidDataException("Recovery stash hash mismatch.");
            return data;
        }
        internal void ReleaseNew(LowSpacePatch.Block b)
        {
            var key = Key(b); if (initial.Contains(key)) return;
            if (entries.TryGetValue(key, out int length))
            {
                var file = Path.Combine(path, key); LowSpacePatch.GuardMetadata(file); File.Delete(file);
                entries.Remove(key); Bytes -= length;
            }
        }
        internal void Complete()
        {
            if (!Directory.Exists(path)) return;
            foreach (var key in entries.Keys.ToArray())
            {
                var file = Path.Combine(path, key); LowSpacePatch.GuardMetadata(file); File.Delete(file);
                entries.Remove(key);
            }
            Bytes = 0;
            Directory.Delete(path, false);
        }
    }
}

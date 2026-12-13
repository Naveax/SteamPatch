// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace DepotDownloader
{
    internal static class HandoffCommit
    {
        internal static byte[] ReadProtected(string path)
        {
            LowSpacePatch.GuardMetadata(path);
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            LowSpacePatch.RequireSingleLink(stream);
            if (stream.Length > 4 * 1024 * 1024) throw new InvalidDataException("ACF exceeds supported size.");
            var data = new byte[checked((int)stream.Length)];
            stream.ReadExactly(data);
            return data;
        }
        internal static void RequireNoPending(string meta)
        {
            LowSpacePatch.GuardMetadata(meta);
            if (Directory.EnumerateFileSystemEntries(meta, "pending-*.json").Any() ||
                Directory.EnumerateFileSystemEntries(meta, "global-stash-*").Any())
                throw new InvalidDataException("Pending transaction; complete recovery first.");
        }
        // Caller owns the workspace lock. This checks the final boundary but cannot
        // make an unrelated process obey that lock or make Valve metadata atomic.
        internal static async Task ReplaceAsync(string acf, string temp, string backup, byte[] original, Func<Task> recheck, Action beforeReplace = null)
        {
            var expectedTemp = SHA256.HashData(ReadProtected(temp));
            if (recheck != null) await recheck().ConfigureAwait(false);
            RequireNoPending(Path.GetDirectoryName(acf));
            if (!SHA256.HashData(ReadProtected(acf)).AsSpan().SequenceEqual(SHA256.HashData(original)))
                throw new InvalidDataException("ACF changed during verification.");
            if (!SHA256.HashData(ReadProtected(temp)).AsSpan().SequenceEqual(expectedTemp))
                throw new InvalidDataException("Prepared ACF changed during verification.");
            LowSpacePatch.GuardMetadata(backup);
            if (File.Exists(backup) || Directory.Exists(backup)) throw new IOException("Backup already exists; inspect before retry.");
            beforeReplace?.Invoke();
            File.Replace(temp, acf, backup);
        }
    }
}

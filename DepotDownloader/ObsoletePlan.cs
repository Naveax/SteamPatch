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
    // Old-manifest evidence only. No deletion or space credit is authorized.
    internal static class ObsoletePlan
    {
        internal record Candidate(string Name, long Length, byte[] Hash);
        internal record Result(int VerifiedFiles, long VerifiedBytes, int ModifiedFiles, int MissingFiles, int UncertainFiles, bool Truncated);
        internal static Result Measure(string root, IEnumerable<string> target, IEnumerable<Candidate> old, CancellationToken token, int limit = 250000)
        {
            if (limit < 1 || limit > 250000) throw new ArgumentOutOfRangeException(nameof(limit));
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var targets = new HashSet<string>(comparer);
            foreach (var name in target)
            {
                token.ThrowIfCancellationRequested();
                LowSpacePatch.GuardPath(root, name);
                targets.Add(Path.GetFullPath(Path.Combine(root, name)));
            }
            var candidates = new Dictionary<string, List<Candidate>>(comparer);
            int verified = 0, modified = 0, missing = 0, uncertain = 0, seen = 0;
            long bytes = 0;
            bool truncated = false;
            foreach (var c in old)
            {
                token.ThrowIfCancellationRequested();
                if (++seen > limit) { truncated = true; break; }
                try
                {
                    LowSpacePatch.GuardPath(root, c.Name);
                    string path = Path.GetFullPath(Path.Combine(root, c.Name));
                    if (targets.Contains(path)) continue;
                    if (c.Length < 0 || c.Hash?.Length != 20) { uncertain++; continue; }
                    if (!candidates.TryGetValue(path, out var list)) candidates.Add(path, list = new());
                    if (list.Count < 32) list.Add(c);
                    else truncated = true;
                }
                catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
                { uncertain++; }
            }
            foreach (var (path, choices) in candidates)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    LowSpacePatch.GuardPath(root, choices[0].Name);
                    if (Directory.Exists(path)) { uncertain++; continue; }
                    if (!File.Exists(path)) { missing++; continue; }
                    using var f = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    LowSpacePatch.RequireSingleLink(f);
                    long length = f.Length;
                    if (!choices.Any(c => c.Length == length)) { modified++; continue; }
                    byte[] hash = SHA1.HashData(f);
                    if (f.Length != length) { uncertain++; continue; }
                    if (choices.Any(c => c.Length == length && c.Hash.AsSpan().SequenceEqual(hash)))
                    { verified++; bytes = checked(bytes + length); }
                    else modified++;
                }
                catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
                { uncertain++; }
            }
            return new(verified, bytes, modified, missing, uncertain, truncated);
        }

        internal static int SelfTest()
        {
            string root = Path.Combine(Path.GetTempPath(), "SteamPatch-obsolete-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                byte[] data = [1, 2, 3, 4], hash = SHA1.HashData(data);
                foreach (string name in new[] { "keep.bin", "old.bin", "modified.bin", "user.bin" })
                    File.WriteAllBytes(Path.Combine(root, name), data);
                File.WriteAllBytes(Path.Combine(root, "modified.bin"), [4, 3, 2, 1]);
                var old = new[]{new Candidate("keep.bin",4,hash),new Candidate("old.bin",4,hash),
                    new Candidate("old.bin",4,hash),new Candidate("modified.bin",4,hash),new Candidate("absent.bin",4,hash),
                    new Candidate("../invalid.bin",4,hash)};
                var result = Measure(root, new[] { "keep.bin" }, old, default);
                if (result.VerifiedFiles != 1 || result.VerifiedBytes != 4 || result.ModifiedFiles != 1 || result.MissingFiles != 1 ||
                    result.UncertainFiles != 1 || result.Truncated) return 1;
                var capped = Measure(root, new[] { "keep.bin" }, old, default, 2);
                if (!capped.Truncated || capped.VerifiedFiles != 1) return 1;
                if (Directory.GetFiles(root).Length != 4 ||
                    !File.ReadAllBytes(Path.Combine(root, "old.bin")).AsSpan().SequenceEqual(data) ||
                    !File.ReadAllBytes(Path.Combine(root, "modified.bin")).AsSpan().SequenceEqual(new byte[] { 4, 3, 2, 1 }) ||
                    !File.ReadAllBytes(Path.Combine(root, "user.bin")).AsSpan().SequenceEqual(data)) return 1;
                Console.WriteLine("OBSOLETE_PLAN_SELFTEST_PASS verified=1 modified=1 missing=1 unsafe=1 truncated=1 writes=0");
                return 0;
            }
            finally { Directory.Delete(root, true); }
        }
    }
}

// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace DepotDownloader
{
    internal static class LabCopy
    {
        // Deliberately bounded small-game rehearsal, not the large-game update path.
        const long MaxBytes = 2L * 1024 * 1024 * 1024;
        const int MaxFiles = 100000;
        static readonly StringComparison Comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        internal static int Prepare(uint app, string destination)
        {
            var matches = SteamLibrary.Discover(SteamLibrary.DefaultRoot())
                .Where(g => g.AppId == app && Directory.Exists(g.Directory) && g.Depots.Count > 0).ToArray();
            if (matches.Length != 1) throw new InvalidDataException("Unique installed app required.");
            var game = matches[0];
            if (game.StateFlags != 4 || game.UpdateHint || !game.Branch.Equals("public", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Only completed public installations can be copied.");
            string src = Path.TrimEndingDirectorySeparator(Path.GetFullPath(game.Directory));
            string dst = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
            if (dst.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p.Equals("steamapps", StringComparison.OrdinalIgnoreCase)) ||
                dst.Equals(src, Comparison) || dst.StartsWith(src + Path.DirectorySeparatorChar, Comparison) ||
                File.Exists(dst) || Directory.Exists(dst))
                throw new InvalidDataException("New isolated destination outside steamapps required.");
            string sourceAcf = Path.Combine(game.Library, "steamapps", $"appmanifest_{app}.acf");
            byte[] original = HandoffCommit.ReadProtected(sourceAcf);
            string digest = Convert.ToHexString(SHA256.HashData(original));
            var files = new List<(string Name, long Length, byte[] Hash)>();
            var dirs = new List<string>();
            long total = 0;
            void Visit(string folder)
            {
                LowSpacePatch.GuardMetadata(folder);
                foreach (string entry in Directory.EnumerateFileSystemEntries(folder))
                {
                    string name = Path.GetRelativePath(src, entry);
                    LowSpacePatch.GuardPath(src, name);
                    if (Directory.Exists(entry)) { dirs.Add(name); Visit(entry); continue; }
                    using var f = File.Open(entry, FileMode.Open, FileAccess.Read, FileShare.Read);
                    LowSpacePatch.RequireSingleLink(f);
                    total = checked(total + f.Length);
                    if (total > MaxBytes || files.Count >= MaxFiles) throw new InvalidDataException("Small-game copy exceeds 2 GiB or file limit.");
                    files.Add((name, f.Length, SHA256.HashData(f)));
                }
            }
            Visit(src);
            LowSpacePatch.GuardMetadata(Path.GetDirectoryName(dst));
            Directory.CreateDirectory(dst);
            try
            {
                LowSpacePatch.GuardMetadata(dst);
                var volume = DiskBudget.Query(dst);
                long growth = files.Aggregate(0L, (sum, f) => checked(sum + DiskBudget.Round(f.Length, volume.AllocationUnit)));
                if (!DiskBudget.Fits(volume.FreeBytes, growth)) throw new IOException("Insufficient space for disposable full copy.");
                foreach (var dir in dirs)
                {
                    LowSpacePatch.GuardPath(dst, dir);
                    Directory.CreateDirectory(Path.Combine(dst, dir));
                }
                foreach (var file in files)
                {
                    LowSpacePatch.GuardPath(src, file.Name); LowSpacePatch.GuardPath(dst, file.Name);
                    using (var input = File.Open(Path.Combine(src, file.Name), FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var output = File.Open(Path.Combine(dst, file.Name), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        LowSpacePatch.RequireSingleLink(input); LowSpacePatch.RequireSingleLink(output);
                        if (input.Length != file.Length) throw new IOException("Source file changed during copy.");
                        input.CopyTo(output); output.Flush(true);
                    }
                    using var verify = File.Open(Path.Combine(dst, file.Name), FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (!SHA256.HashData(verify).AsSpan().SequenceEqual(file.Hash)) throw new IOException("Copy verification failed.");
                }
                // Check observed source bytes again. This is not an atomic filesystem snapshot.
                foreach (var file in files)
                {
                    LowSpacePatch.GuardPath(src, file.Name);
                    using var input = File.Open(Path.Combine(src, file.Name), FileMode.Open, FileAccess.Read, FileShare.Read);
                    LowSpacePatch.RequireSingleLink(input);
                    if (input.Length != file.Length || !SHA256.HashData(input).AsSpan().SequenceEqual(file.Hash))
                        throw new IOException("Source changed during verification.");
                }
                if (!HandoffCommit.ReadProtected(sourceAcf).AsSpan().SequenceEqual(original))
                    throw new IOException("Original Steam ACF changed during copy.");
                string meta = Path.Combine(dst, ".DepotDownloader"); Directory.CreateDirectory(meta);
                string acf = Path.Combine(meta, $"appmanifest_{app}.acf");
                using (var output = File.Open(acf, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { output.Write(original); output.Flush(true); }
                LabHandoff.ValidateOriginal(dst, app, digest, game.Depots.Keys);
                var receipt = new { AppId = app, Files = files.Count, Bytes = total, AcfSHA256 = digest, Depots = game.Depots.Keys.Order().ToArray() };
                using (var record = File.Open(Path.Combine(meta, "copy-receipt.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(record, receipt);
                    record.Flush(true);
                }
                using (var marker = File.Open(Path.Combine(dst, ".steampatch-lab"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    marker.Flush(true);
                Console.WriteLine("STEAMPATCH_COPY " + JsonSerializer.Serialize(receipt));
                return 0;
            }
            catch
            {
                // Keep incomplete disposable data for inspection. Never authorize mutation with a marker.
                Console.Error.WriteLine("Incomplete copy retained without a completed lab marker.");
                throw;
            }
        }
    }
}

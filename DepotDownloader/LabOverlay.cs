// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using SteamKit2;

namespace DepotDownloader
{
    // Deliberately restricted to repair of the exact installed build and manifests.
    // A different build requires independently established Steam overlay precedence.
    internal static class LabOverlay
    {
        internal record Choice(uint Depot, DepotManifest.FileData File);
        internal record Selection(Choice[] Files, bool Overlay, int Identical, int Conflicting, ulong Bytes);
        static StringComparer Comparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        static string PathKey(string root, string name) => Path.GetFullPath(Path.Combine(root, name));
        internal static DepotManifest ReadCached(string meta, uint id, ulong gid)
        {
            string path = Path.Combine(meta, $"{id}_{gid}.manifest");
            LowSpacePatch.GuardMetadata(path);
            var hash = HandoffCommit.ReadProtected(path + ".sha");
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            LowSpacePatch.RequireSingleLink(stream);
            if (stream.Length > 128L * 1024 * 1024 || hash.Length != 20 || !SHA1.HashData(stream).AsSpan().SequenceEqual(hash))
                throw new InvalidDataException("Cached manifest checksum or size invalid.");
            stream.Position = 0;
            var manifest = DepotManifest.Deserialize(stream);
            PatchPlanning.ValidateManifest(manifest, id, gid);
            return manifest;
        }

        static bool IsDirectory(Choice c) => c.File.Flags.HasFlag(EDepotFileFlag.Directory);
        static bool Equivalent(Choice a, Choice b) => a.File.TotalSize == b.File.TotalSize && a.File.Flags == b.File.Flags &&
            a.File.FileHash.AsSpan().SequenceEqual(b.File.FileHash);
        internal static Selection Resolve(string root, uint app, ulong build, byte[] original, IReadOnlyDictionary<uint, DepotManifest> manifests, bool allowOverlay)
        {
            foreach (var (id, m) in manifests)
            {
                PatchPlanning.ValidateManifest(m, id, m.ManifestGID);
                PatchPlanning.ValidatePaths(root, m.Files);
            }
            var groups = manifests.SelectMany(m => m.Value.Files.Select(f => new Choice(m.Key, f)))
                .GroupBy(c => PathKey(root, c.File.FileName), Comparer).OrderBy(g => g.Key, Comparer).ToArray();
            bool overlap = groups.Any(g => g.Count() > 1 && g.Any(c => !IsDirectory(c)));
            string source = null, sourceAcf = null;
            var prior = new KeyValue();
            if (overlap)
            {
                if (!allowOverlay || original == null) throw new InvalidDataException("Overlapping depot files require exact installed repair evidence.");
                using (var input = new MemoryStream(original, false))
                    if (!prior.ReadAsText(input) || prior["appid"].AsUnsignedInteger() != app ||
                       !ulong.TryParse(prior["buildid"].Value, out var oldBuild) || oldBuild != build)
                        throw new InvalidDataException("Overlay repair requires the unchanged installed build.");
                var entries = prior["InstalledDepots"].Children;
                if (entries.Count != manifests.Count || entries.Select(e => e.Name).Distinct().Count() != entries.Count ||
                    entries.Any(e => !uint.TryParse(e.Name, out var id) || !manifests.TryGetValue(id, out var m) ||
                    !ulong.TryParse(e["manifest"].Value, out var gid) || gid != m.ManifestGID ||
                    !ulong.TryParse(e["size"].Value, out var size) || size != FullSize(m)))
                    throw new InvalidDataException("Overlay repair requires exact original depot manifests and sizes.");
                var games = SteamLibrary.Discover(SteamLibrary.DefaultRoot()).Where(g => g.AppId == app && Directory.Exists(g.Directory)).ToArray();
                if (games.Length != 1) throw new InvalidDataException("Unique intact source installation required.");
                source = Path.GetFullPath(games[0].Directory);
                sourceAcf = Path.Combine(games[0].Library, "steamapps", $"appmanifest_{app}.acf");
                if (Comparer.Equals(Path.TrimEndingDirectorySeparator(source), Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))) ||
                    !HandoffCommit.ReadProtected(sourceAcf).AsSpan().SequenceEqual(original))
                    throw new InvalidDataException("Original Steam installation differs from repair binding.");
            }
            var chosen = new List<Choice>(); int identical = 0, conflicting = 0; ulong total = 0;
            foreach (var group in groups)
            {
                var candidates = group.OrderBy(c => c.Depot).ToArray();
                if (candidates.All(IsDirectory)) { chosen.Add(candidates[0]); continue; }
                if (candidates.Any(IsDirectory)) throw new InvalidDataException("File/directory overlay conflict.");
                Choice winner = candidates[0];
                if (overlap)
                {
                    LowSpacePatch.GuardPath(source, winner.File.FileName);
                    using var file = File.Open(Path.Combine(source, winner.File.FileName), FileMode.Open, FileAccess.Read, FileShare.Read);
                    LowSpacePatch.RequireSingleLink(file);
                    var hash = SHA1.HashData(file);
                    var matches = candidates.Where(c => c.File.TotalSize == (ulong)file.Length && c.File.FileHash.AsSpan().SequenceEqual(hash)).ToArray();
                    if (matches.Length == 0 || matches.Any(c => !Equivalent(matches[0], c)))
                        throw new InvalidDataException("Unproven installed overlay content: " + winner.File.FileName);
                    winner = matches[0];
                    if (candidates.Length > 1)
                    {
                        if (candidates.All(c => Equivalent(candidates[0], c))) identical++;
                        else conflicting++;
                    }
                }
                chosen.Add(winner); total = checked(total + winner.File.TotalSize);
            }
            PatchPlanning.ValidatePaths(root, chosen.Select(c => c.File));
            if (overlap && (!ulong.TryParse(prior["SizeOnDisk"].Value, out var sizeOnDisk) || sizeOnDisk != total ||
                !HandoffCommit.ReadProtected(sourceAcf).AsSpan().SequenceEqual(original)))
                throw new InvalidDataException("Installed overlay size or original ACF changed.");
            return new Selection(chosen.ToArray(), overlap, identical, conflicting, total);
        }

        internal static ulong FullSize(DepotManifest m)
        {
            ulong size = 0;
            foreach (var f in m.Files.Where(f => !f.Flags.HasFlag(EDepotFileFlag.Directory))) size = checked(size + f.TotalSize);
            return size;
        }

        // Bind the selected winners across retries. The record is a cooperative local receipt.
        internal static void RequireAbsent(string meta)
        {
            string path = Path.Combine(meta, "overlay-selection.json");
            LowSpacePatch.GuardMetadata(path);
            if (File.Exists(path) || Directory.Exists(path)) throw new InvalidDataException("Overlay repair receipt exists; use exact repair or offline audit.");
        }
        internal static void Bind(string meta, Selection selection, bool create)
        {
            string path = Path.Combine(meta, "overlay-selection.json");
            LowSpacePatch.GuardMetadata(path);
            if (!selection.Overlay)
            {
                if (File.Exists(path) || Directory.Exists(path)) throw new InvalidDataException("Unexpected overlay receipt.");
                return;
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(selection.Files.Select(c => new { c.Depot, c.File.FileName, c.File.TotalSize, Flags = (uint)c.File.Flags, Hash = Convert.ToHexString(c.File.FileHash ?? []) }));
            var digest = Convert.ToHexString(SHA256.HashData(bytes));
            var receipt = System.Text.Encoding.ASCII.GetBytes(digest);
            if (File.Exists(path))
            {
                if (!HandoffCommit.ReadProtected(path).AsSpan().SequenceEqual(receipt)) throw new InvalidDataException("Overlay ownership changed.");
                return;
            }
            if (!create) throw new InvalidDataException("Missing overlay selection receipt.");
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { using (var f = File.Open(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { f.Write(receipt); f.Flush(true); } File.Move(tmp, path); }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        internal static int Inspect(string root, uint app, string expected)
        {
            root = Path.GetFullPath(root);
            if (!File.Exists(Path.Combine(root, ".steampatch-lab")) || root.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p.Equals("steamapps", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Marked isolated lab required.");
            LowSpacePatch.GuardPath(root, "probe");
            string meta = Path.Combine(root, ".DepotDownloader");
            var original = HandoffCommit.ReadProtected(Path.Combine(meta, $"appmanifest_{app}.acf"));
            if (!Convert.ToHexString(SHA256.HashData(original)).Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Original ACF digest mismatch.");
            var state = new KeyValue();
            using (var input = new MemoryStream(original, false)) if (!state.ReadAsText(input) || state["appid"].AsUnsignedInteger() != app) throw new InvalidDataException("Invalid original ACF.");
            var manifests = state["InstalledDepots"].Children.ToDictionary(e => uint.Parse(e.Name), e => ReadCached(meta, uint.Parse(e.Name), ulong.Parse(e["manifest"].Value)));
            var selection = Resolve(root, app, ulong.Parse(state["buildid"].Value), original, manifests, true);
            Report(selection);
            return 0;
        }
        internal static void Report(Selection s) => Console.WriteLine("STEAMPATCH_OVERLAY " + JsonSerializer.Serialize(new { s.Overlay, s.Identical, s.Conflicting, s.Bytes, Files = s.Files.Count(c => !IsDirectory(c)) }));
    }
}

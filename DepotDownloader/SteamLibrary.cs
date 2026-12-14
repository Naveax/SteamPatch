// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SteamKit2;
using Microsoft.Win32;

namespace DepotDownloader
{
    internal static class SteamLibrary
    {
        internal record InstalledGame(uint AppId, string Name, string Library, string Directory, ulong BuildId, Dictionary<uint, ulong> Depots,
            ulong StateFlags, ulong TargetBuildId, ulong BytesToDownload, ulong BytesDownloaded, string Branch, ulong BytesToStage = 0, ulong BytesStaged = 0, ulong StagingSize = 0)
        {
            // Local ACF observation only; it is not a fresh Steam server version query.
            public bool UpdateHint => (StateFlags & 2) != 0 || (TargetBuildId != 0 && TargetBuildId != BuildId) || BytesToDownload > BytesDownloaded;
        }

        static string Value(KeyValue node, string key) => node[key].Value ?? "";
        static ulong Number(KeyValue node, string key) => ulong.TryParse(Value(node, key), out var n) ? n : 0;

        static ulong Counter(KeyValue node, string key)
            => node[key].Value == null ? 0 : ulong.TryParse(node[key].Value, out var n) ? n : ulong.MaxValue;
        internal static List<InstalledGame> Discover(string root)
        {
            var result = new List<InstalledGame>();
            var libraries = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) { Path.GetFullPath(root) };
            var index = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (File.Exists(index))
            {
                var vdf = KeyValue.LoadAsText(index);
                if (vdf != null)
                    foreach (var entry in vdf.Children)
                    {
                        if (!uint.TryParse(entry.Name, out _)) continue;
                        var path = Value(entry, "path");
                        if (string.IsNullOrEmpty(path)) path = entry.Value;
                        if (!string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path)) libraries.Add(Path.GetFullPath(path));
                    }
            }
            foreach (var library in libraries)
            {
                var apps = Path.Combine(library, "steamapps");
                if (!Directory.Exists(apps)) continue;
                foreach (var file in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
                {
                    var state = KeyValue.LoadAsText(file);
                    if (state == null || !uint.TryParse(Value(state, "appid"), out var id) || id == 0 ||
                        !Path.GetFileName(file).Equals($"appmanifest_{id}.acf", StringComparison.OrdinalIgnoreCase)) continue;
                    var folder = Value(state, "installdir");
                    if (string.IsNullOrWhiteSpace(folder) || folder is "." or ".." || folder.IndexOfAny(new[] { '/', '\\', ':' }) >= 0) continue;
                    var dir = Path.Combine(apps, "common", folder);
                    var depots = new Dictionary<uint, ulong>();
                    foreach (var depot in state["InstalledDepots"].Children)
                        if (uint.TryParse(depot.Name, out var depotId) && Number(depot, "manifest") is var gid && gid != 0)
                            depots[depotId] = gid;
                    var branch = Value(state["UserConfig"], "BetaKey");
                    if (string.IsNullOrEmpty(branch)) branch = "public";
                    result.Add(new(id, Value(state, "name"), library, dir, Number(state, "buildid"), depots,
                        Number(state, "StateFlags"), Number(state, "TargetBuildID"), Counter(state, "BytesToDownload"),
                        Counter(state, "BytesDownloaded"), branch, Counter(state, "BytesToStage"), Counter(state, "BytesStaged"), Counter(state, "StagingSize")));
                }
            }
            return result.OrderByDescending(x => x.UpdateHint).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.AppId).ToList();
        }

        internal static string DefaultRoot()
        {
            if (OperatingSystem.IsWindows())
                return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string ??
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "Steam");
        }

        internal static DepotManifest ImportCached(uint app, uint depot, byte[] key, string destination)
        {
            var root = DefaultRoot();
            var candidates = Discover(root).Where(g => g.AppId == app && Directory.Exists(g.Directory) && g.Depots.ContainsKey(depot)).ToArray();
            if (candidates.Length != 1)
            {
                Console.WriteLine("Steam source depot not unique or absent; verifying target positions instead.");
                return null;
            }
            var game = candidates[0];
            var gid = game.Depots[depot];
            foreach (var cache in new[] { Path.Combine(root, "depotcache"), Path.Combine(game.Library, "depotcache"), Path.Combine(game.Library, "steamapps", "depotcache") }.Distinct())
            {
                var path = Path.Combine(cache, $"{depot}_{gid}.manifest");
                if (!File.Exists(path)) continue;
                LowSpacePatch.GuardMetadata(path);
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                LowSpacePatch.RequireSingleLink(stream);
                if (stream.Length <= 0 || stream.Length > 128L * 1024 * 1024) throw new InvalidDataException("Steam cache manifest size invalid.");
                var manifest = DepotManifest.Deserialize(stream);
                if (manifest.DepotID != depot || manifest.ManifestGID != gid) throw new InvalidDataException("Steam cache identity mismatch.");
                if (manifest.FilenamesEncrypted && !manifest.DecryptFilenames(key))
                    throw new InvalidDataException("Steam cache filename decryption failed.");
                if (!Util.SaveManifestToFile(destination, manifest)) throw new IOException("Could not save imported manifest.");
                Console.WriteLine("Imported cached Steam depot {0} manifest {1}", depot, gid);
                return manifest;
            }
            Console.WriteLine("Steam source manifest not cached; verifying target positions instead.");
            return null;
        }

        internal static int List(string root)
        {
            Console.WriteLine(JsonSerializer.Serialize(Discover(root), new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
    }
}

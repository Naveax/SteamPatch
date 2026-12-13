// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using SteamKit2;

namespace DepotDownloader
{
    // Read-only readiness observation. It cannot reserve the Steam client's lifecycle.
    internal static class LivePreflight
    {
        static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        static string Canonical(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        static bool Overlap(string a, string b) => a.Equals(b, Comparison) || a.StartsWith(b + Path.DirectorySeparatorChar, Comparison) || b.StartsWith(a + Path.DirectorySeparatorChar, Comparison);

        static bool ClientActive()
        {
            foreach (string name in new[] { "steam", "steamwebhelper", "steam_osx", "steamcmd" })
            {
                var processes = Process.GetProcessesByName(name);
                try { if (processes.Length != 0) return true; }
                finally { foreach (var process in processes) process.Dispose(); }
            }
            return false;
        }

        static void RequireIdle()
        {
            if (ClientActive()) throw new InvalidDataException("Steam client is active; close it normally first.");
        }

        static void DenyEntry(string path)
        {
            LowSpacePatch.GuardMetadata(path);
            if (File.Exists(path) || Directory.Exists(path))
                throw new InvalidDataException("Existing Steam staging or recovery entry: " + Path.GetFileName(path));
        }

        static ulong Number(KeyValue node, string key, bool optional = false)
        {
            string value = node[key].Value;
            if (optional && value == null) return 0;
            if (!ulong.TryParse(value, out var number)) throw new InvalidDataException("Invalid ACF field: " + key);
            return number;
        }

        internal static int Inspect(uint app, string steamRoot)
        {
            if (app == 0) throw new InvalidDataException("App ID required.");
            RequireIdle();
            LowSpacePatch.GuardMetadata(steamRoot);
            LowSpacePatch.GuardMetadata(Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"));
            var inventory = SteamLibrary.Discover(steamRoot);
            var matches = inventory.Where(g => g.AppId == app && Directory.Exists(g.Directory)).ToArray();
            if (matches.Length != 1) throw new InvalidDataException("Unique existing Steam installation required.");
            var game = matches[0];
            string root = Canonical(game.Directory);
            string apps = Canonical(Path.Combine(game.Library, "steamapps"));
            string common = Canonical(Path.Combine(apps, "common"));
            if (!string.Equals(Path.GetDirectoryName(root), common, Comparison))
                throw new InvalidDataException("Installation must be a direct child of steamapps/common.");
            LowSpacePatch.GuardPath(common, Path.GetFileName(root));
            if (inventory.Any(g => !ReferenceEquals(g, game) && Directory.Exists(g.Directory) && Overlap(root, Canonical(g.Directory))))
                throw new InvalidDataException("Another Steam installation overlaps this directory.");
            string acf = Path.Combine(apps, $"appmanifest_{app}.acf");
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Live readiness file-use check requires Windows.");
            LowSpacePatch.GuardMetadata(acf);
            using var acfLock = File.Open(acf, FileMode.Open, FileAccess.Read, FileShare.None);
            LowSpacePatch.RequireSingleLink(acfLock);
            if (acfLock.Length > 4 * 1024 * 1024) throw new InvalidDataException("ACF exceeds supported size.");
            byte[] original = new byte[checked((int)acfLock.Length)];
            acfLock.ReadExactly(original);
            var state = new KeyValue();
            using (var input = new MemoryStream(original, false))
                if (!state.ReadAsText(input)) throw new InvalidDataException("Invalid Steam ACF.");
            if (!string.Equals(state.Name, "AppState", StringComparison.OrdinalIgnoreCase) ||
                state.Children.GroupBy(k => k.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
                Number(state, "appid") != app ||
                !string.Equals(state["installdir"].Value, Path.GetFileName(root), Comparison))
                throw new InvalidDataException("Ambiguous Steam ACF identity.");
            ulong flags = Number(state, "StateFlags"), build = Number(state, "buildid");
            ulong target = Number(state, "TargetBuildID", true);
            if ((flags != 4 && flags != 6) || build == 0 ||
                Number(state, "BytesDownloaded", true) != Number(state, "BytesToDownload", true) ||
                Number(state, "BytesStaged", true) != Number(state, "BytesToStage", true) ||
                Number(state, "StagingSize", true) != 0 || Number(state, "UpdateResult", true) != 0 ||
                (flags == 4 && target != 0 && target != build))
                throw new InvalidDataException("Steam installation has incomplete or unsupported state.");
            var beta = state["UserConfig"]["BetaKey"].Value;
            if (!string.IsNullOrEmpty(beta) && !beta.Equals("public", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Only the public branch is eligible.");
            var depots = new Dictionary<uint, ulong>();
            foreach (var entry in state["InstalledDepots"].Children)
                if (!uint.TryParse(entry.Name, out var id) || id == 0 ||
                    entry.Children.GroupBy(k => k.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
                    !ulong.TryParse(entry["manifest"].Value, out var gid) || gid == 0 || gid == ulong.MaxValue ||
                    !depots.TryAdd(id, gid))
                    throw new InvalidDataException("Invalid installed depot identity.");
            if (depots.Count == 0 || depots.Count != game.Depots.Count || depots.Any(d => !game.Depots.TryGetValue(d.Key, out var gid) || gid != d.Value))
                throw new InvalidDataException("Installed depot set differs.");
            foreach (string parent in new[] { "downloading", "temp", "staging" })
                DenyEntry(Path.Combine(apps, parent, app.ToString()));
            foreach (string name in new[] { ".DepotDownloader", ".steampatch-lab", ".steampatch-lock" })
                DenyEntry(Path.Combine(root, name));
            var probe = LiveUseProbe.Inspect(root, RequireIdle);
            var volume = DiskBudget.Query(root);
            acfLock.Position = 0;
            if (acfLock.Length != original.Length || !SHA256.HashData(acfLock).AsSpan().SequenceEqual(SHA256.HashData(original)))
                throw new InvalidDataException("Steam ACF changed during inspection.");
            RequireIdle();
            Console.WriteLine("STEAMPATCH_LIVE_PREFLIGHT " + JsonSerializer.Serialize(new
            {
                AppId = app,
                Build = build,
                StateFlags = flags,
                AcfSHA256 = Convert.ToHexString(SHA256.HashData(original)),
                Depots = depots.OrderBy(d => d.Key).Select(d => new { DepotId = d.Key, ManifestId = d.Value.ToString() }).ToArray(),
                FreeBytes = volume.FreeBytes,
                AllocationUnit = volume.AllocationUnit,
                ProbedFiles = probe.Files,
                ProbedDirectories = probe.Directories,
                ProbedBytes = probe.Bytes,
                ReadOnly = true,
                MutationAuthorized = false
            }));
            return 0;
        }
    }
}

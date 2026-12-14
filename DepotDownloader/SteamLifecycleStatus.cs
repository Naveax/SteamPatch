// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using SteamKit2;

namespace DepotDownloader
{
    // Read-only global admission snapshot. Never grants mutation ownership.
    internal static class SteamLifecycleStatus
    {
        internal record Result(bool ClientRunning, int Libraries, int Installations, int PendingTransfers,
            int StagingEntries, int RecoveryEntries, int UnreadableEntries, bool InventoryCertain, bool MayRequestShutdown, bool MutationAuthorized,
            Blocker[] Blockers, int QueuedUpdates, int ActiveOrUncertainTransfers, int MissingPayloadRecords, int DuplicateInstalledApps);
        internal record InventoryRecord(uint App, string Payload, bool Exists, bool Pending, bool Recovery);
        internal record Blocker(uint? App, string Kind, ulong? Flags = null, ulong? DownloadRemaining = null, ulong? StageRemaining = null);
        static StringComparer Comparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        static bool Present(string path)
        {
            LowSpacePatch.GuardMetadata(path);
            return File.Exists(path) || Directory.Exists(path);
        }
        static bool Running()
        {
            foreach (var name in new[] { "steam", "steamwebhelper", "steam_osx", "steamcmd" })
            {
                var ps = Process.GetProcessesByName(name);
                try { if (ps.Length != 0) return true; } finally { foreach (var p in ps) p.Dispose(); }
            }
            return false;
        }
        internal static bool Pending(ulong flags, ulong download, ulong downloaded, ulong stage, ulong staged, ulong stagingSize)
            => (flags & 0x1FC0UL) != 0 || download != downloaded || stage != staged || stagingSize != 0;
        static ulong Number(KeyValue state, string name, bool optional = false)
        {
            var value = state[name].Value;
            if (optional && value == null) return 0;
            if (!ulong.TryParse(value, out var n)) throw new InvalidDataException("Invalid Steam lifecycle counter.");
            return n;
        }
        static int CountEntries(string path)
        {
            if (!Present(path)) return 0;
            if (!Directory.Exists(path)) throw new InvalidDataException("Invalid Steam staging directory.");
            return Directory.EnumerateFileSystemEntries(path).Take(100001).Count();
        }
        internal static Result Inspect(string steamRoot, Func<bool> clientRunning = null)
        {
            clientRunning ??= Running;
            bool active = clientRunning(), certain = true;
            int transfers = 0, staging = 0, recovery = 0, installations = 0, unreadable = 0;
            var blockers = new List<Blocker>();
            var records = new List<InventoryRecord>();
            int queued = 0, missing = 0, duplicateInstalled = 0;
            void Note(Blocker b) { if (blockers.Count < 1000) blockers.Add(b); }
            var libs = new HashSet<string>(Comparer) { Path.GetFullPath(steamRoot) };
            var index = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            try
            {
                byte[] indexSnapshot = Present(index) ? HandoffCommit.ReadProtected(index) : null;
                if (indexSnapshot != null)
                {
                    var vdf = new KeyValue();
                    using var input = new MemoryStream(indexSnapshot, false);
                    if (!vdf.ReadAsText(input)) throw new InvalidDataException("Invalid library index.");
                    foreach (var e in vdf.Children)
                    {
                        if (!uint.TryParse(e.Name, out _)) continue;
                        string p = e["path"].Value ?? e.Value;
                        if (string.IsNullOrEmpty(p) || !Path.IsPathFullyQualified(p)) throw new InvalidDataException("Invalid library path.");
                        libs.Add(Path.GetFullPath(p));
                    }
                }

                foreach (string lib in libs)
                {
                    var apps = Path.Combine(lib, "steamapps");
                    if (!Present(apps) || !Directory.Exists(apps)) { certain = false; continue; }
                    foreach (string name in new[] { "downloading", "temp", "staging" })
                    {
                        var count = CountEntries(Path.Combine(apps, name));
                        staging = checked(staging + count);
                        if (count > 0) Note(new(null, "staging-" + name));
                    }
                    foreach (string file in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
                    {
                        if (++installations > 100000) throw new InvalidDataException("Inventory limit.");
                        try
                        {
                            var data = HandoffCommit.ReadProtected(file);
                            var state = new KeyValue();
                            using (var input = new MemoryStream(data, false))
                                if (!state.ReadAsText(input)) throw new InvalidDataException("Invalid ACF.");
                            if (!string.Equals(state.Name, "AppState", StringComparison.OrdinalIgnoreCase) ||
                                state.Children.GroupBy(k => k.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
                                !uint.TryParse(state["appid"].Value, out var app) || app == 0 ||
                                !Path.GetFileName(file).Equals($"appmanifest_{app}.acf", StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("Ambiguous installed app.");
                            ulong flags = Number(state, "StateFlags"), download = Number(state, "BytesToDownload", true),
                                downloaded = Number(state, "BytesDownloaded", true), stage = Number(state, "BytesToStage", true),
                                staged = Number(state, "BytesStaged", true), stagingSize = Number(state, "StagingSize", true);
                            bool pending = Pending(flags, download, downloaded, stage, staged, stagingSize);
                            if (pending)
                            {
                                transfers++;
                                if (flags == 6 && downloaded <= download && stage == staged && stagingSize == 0 && download != ulong.MaxValue && stage != ulong.MaxValue) queued++;
                                Note(new(app, "pending", flags, download >= downloaded ? download - downloaded : null, stage >= staged ? stage - staged : null));
                            }
                            string folder = state["installdir"].Value;
                            if (string.IsNullOrWhiteSpace(folder) || folder is "." or ".." || folder.IndexOfAny(new[] { '/', '\\', ':' }) >= 0)
                                throw new InvalidDataException("Invalid installed folder.");
                            string root = Path.Combine(apps, "common", folder);
                            LowSpacePatch.GuardPath(Path.Combine(apps, "common"), folder);
                            bool exists = Directory.Exists(root);
                            bool pendingRecovery = Present(Path.Combine(root, ".steampatch-lab")) ||
                                Present(Path.Combine(root, ".steampatch-lock")) || Present(Path.Combine(root, ".DepotDownloader"));
                            if (pendingRecovery) recovery++;
                            if (!exists) { missing++; Note(new(app, "missing-payload")); }
                            records.Add(new(app, root, exists, pending, pendingRecovery));
                            if (!HandoffCommit.ReadProtected(file).AsSpan().SequenceEqual(data)) certain = false;
                        }
                        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
                        {
                            certain = false; unreadable++;
                            string name = Path.GetFileNameWithoutExtension(file);
                            uint? app = uint.TryParse(name["appmanifest_".Length..], out var parsed) ? parsed : null;
                            Note(new(app, e is InvalidDataException ? "invalid-manifest" : e is UnauthorizedAccessException ? "access-denied" : "read-error"));
                        }
                    }
                }
                foreach (var group in records.GroupBy(r => r.App).Where(g => g.Count() > 1))
                {
                    var live = group.Count(r => r.Exists);
                    if (live > 1) { duplicateInstalled++; Note(new(group.Key, "duplicate-installed")); }
                    else if (live == 1 && group.All(r => r.Exists || (!r.Pending && !r.Recovery)))
                        Note(new(group.Key, "historical-duplicate"));
                    else Note(new(group.Key, "ambiguous-duplicate"));
                    // This is diagnostic classification, not permission to ignore Steam records.
                    certain = false;
                }
                if (records.Where(r => r.Exists).GroupBy(r => r.Payload, Comparer).Any(g => g.Count() > 1)) certain = false;
                if ((indexSnapshot == null) != !Present(index) ||
                    (indexSnapshot != null && !HandoffCommit.ReadProtected(index).AsSpan().SequenceEqual(indexSnapshot))) certain = false;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or OverflowException) { certain = false; }
            bool finalActive = clientRunning();
            if (active != finalActive) certain = false;
            return new(finalActive, libs.Count, installations, transfers, staging, recovery, unreadable, certain,
                finalActive && certain && transfers == 0 && staging == 0 && recovery == 0 && missing == 0, false, blockers.ToArray(), queued, transfers - queued, missing, duplicateInstalled);
        }
        internal static int Report(string root)
        {
            Console.WriteLine("STEAMPATCH_LIFECYCLE " + JsonSerializer.Serialize(Inspect(root)));
            return 0;
        }
    }
}

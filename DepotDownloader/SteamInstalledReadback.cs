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
    // Local metadata readback only. This neither changes Steam's state nor proves
    // that its running UI has accepted the installation or that payload bytes match.
    internal static class SteamInstalledReadback
    {
        internal record Result(uint AppId, uint Build, int Depots, string AcfSHA256, bool LocalMetadataMatches, bool PayloadVerified, bool ClientRecognitionVerified);
        static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        static string Canonical(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        static ulong Number(KeyValue node, string name, bool optional = false)
        {
            string value = node[name].Value;
            if (optional && value == null) return 0;
            if (!ulong.TryParse(value, out var n)) throw new InvalidDataException("Invalid installed metadata field: " + name);
            return n;
        }
        static bool Present(string path)
        {
            LowSpacePatch.GuardMetadata(path);
            return File.Exists(path) || Directory.Exists(path);
        }
        static void RequireNoStaging(string apps, string payload, uint app)
        {
            foreach (var p in new[] { "downloading", "temp", "staging" })
                if (Present(Path.Combine(apps, p, app.ToString()))) throw new InvalidDataException("Steam target staging still present.");
            var meta = Path.Combine(payload, ".DepotDownloader");
            if (Present(meta))
            {
                if (!Directory.Exists(meta)) throw new InvalidDataException("Invalid local recovery metadata.");
                HandoffCommit.RequireNoPending(meta);
                CurrentUpdateReceipt.RequireAbsent(meta);
                if (HandoffWitness.IsPresent(meta)) throw new InvalidDataException("Pending handoff witness.");
            }
        }
        internal static Result Verify(string steamRoot, PublicBuildBinding target)
        {
            steamRoot = Canonical(steamRoot);
            LowSpacePatch.GuardMetadata(steamRoot);
            LowSpacePatch.GuardMetadata(Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"));
            var inventory = SteamLibrary.Discover(steamRoot);
            var matches = inventory.Where(g => g.AppId == target.App && Directory.Exists(g.Directory)).ToArray();
            if (matches.Length != 1) throw new InvalidDataException("Unique installed game required.");
            var game = matches[0];
            string payload = Canonical(game.Directory), apps = Canonical(Path.Combine(game.Library, "steamapps")), common = Canonical(Path.Combine(apps, "common"));
            if (!string.Equals(Path.GetDirectoryName(payload), common, Comparison)) throw new InvalidDataException("Invalid installed game root.");
            LowSpacePatch.GuardPath(common, Path.GetFileName(payload));
            if (inventory.Any(g => !ReferenceEquals(g, game) && Directory.Exists(g.Directory) &&
               (Canonical(g.Directory).Equals(payload, Comparison) || Canonical(g.Directory).StartsWith(payload + Path.DirectorySeparatorChar, Comparison) ||
               payload.StartsWith(Canonical(g.Directory) + Path.DirectorySeparatorChar, Comparison))))
                throw new InvalidDataException("Overlapping installation.");
            string acf = Path.Combine(apps, $"appmanifest_{target.App}.acf");
            byte[] original = HandoffCommit.ReadProtected(acf);
            var state = new KeyValue();
            using (var stream = new MemoryStream(original, false))
                if (!state.ReadAsText(stream)) throw new InvalidDataException("Invalid installed ACF.");
            if (!string.Equals(state.Name, "AppState", StringComparison.OrdinalIgnoreCase) ||
               state.Children.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
               Number(state, "appid") != target.App || !string.Equals(state["installdir"].Value, Path.GetFileName(payload), Comparison))
                throw new InvalidDataException("Installed ACF identity differs.");
            if (Number(state, "buildid") != target.Build || Number(state, "StateFlags") != 4 ||
               (Number(state, "TargetBuildID", true) is var b && b != 0 && b != target.Build) ||
               Number(state, "BytesToDownload", true) != Number(state, "BytesDownloaded", true) ||
               Number(state, "BytesToStage", true) != Number(state, "BytesStaged", true) ||
               Number(state, "StagingSize", true) != 0 || Number(state, "UpdateResult", true) != 0)
                throw new InvalidDataException("Steam installation is not in the exact completed target state.");
            var beta = state["UserConfig"]["BetaKey"].Value;
            if (!string.IsNullOrEmpty(beta) && !string.Equals(beta, "public", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Non-public Steam branch.");
            var depots = new Dictionary<uint, ulong>();
            foreach (var e in state["InstalledDepots"].Children)
                if (e.Children.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
                   !uint.TryParse(e.Name, out var id) || id == 0 || !ulong.TryParse(e["manifest"].Value, out var gid) ||
                   gid == 0 || gid == ulong.MaxValue || !depots.TryAdd(id, gid))
                    throw new InvalidDataException("Invalid installed depot identity.");
            target.RequireManifests(depots);
            RequireNoStaging(apps, payload, target.App);
            if (!HandoffCommit.ReadProtected(acf).AsSpan().SequenceEqual(original)) throw new InvalidDataException("Installed ACF changed during readback.");
            RequireNoStaging(apps, payload, target.App);
            return new(target.App, target.Build, depots.Count, Convert.ToHexString(SHA256.HashData(original)), true, false, false);
        }
        internal static int ObserveClient(string[] args, bool historical)
        {
            // Caller supplies a previously authenticated target. Historical evidence
            // is diagnostic only, never a fresh client acknowledgement.
            int first = historical ? 2 : 3;
            if (args.Length < first + 3 || !uint.TryParse(args[first], out var app) || !uint.TryParse(args[first + 1], out var build)) return 1;
            var depots = new Dictionary<uint, ulong>();
            foreach (string arg in args.Skip(first + 2))
            {
                var pair = arg.Split(':');
                if (pair.Length != 2 || !uint.TryParse(pair[0], out var id) || !ulong.TryParse(pair[1], out var gid) || !depots.TryAdd(id, gid)) return 1;
            }
            var target = new PublicBuildBinding(app, build, depots);
            string log = Path.Combine(args[1], "logs", "content_log.txt");
            var state = historical ? SteamClientEvidence.InspectHistory(log, target) :
                SteamClientEvidence.Observe(log, JsonSerializer.Deserialize<SteamClientEvidence.Cursor>(args[2]), target);
            if (state != SteamClientEvidence.Observation.Completed)
            {
                Console.WriteLine("STEAMPATCH_CLIENT_EVIDENCE " + state);
                return 2;
            }
            var metadata = Verify(args[1], target);
            Console.WriteLine("STEAMPATCH_CLIENT_EVIDENCE_PASS " + JsonSerializer.Serialize(new
            {
                metadata.AppId,
                metadata.Build,
                metadata.Depots,
                metadata.AcfSHA256,
                metadata.LocalMetadataMatches,
                NativeCompletionObserved = true,
                Historical = historical,
                FreshClientCompletion = !historical,
                PayloadVerified = false
            }));
            return 0;
        }

        internal static int Inspect(string[] args)
        {
            if (args.Length < 5 || !uint.TryParse(args[2], out var app) || !uint.TryParse(args[3], out var build)) return 1;
            var depots = new Dictionary<uint, ulong>();
            foreach (string arg in args.Skip(4))
            {
                var pair = arg.Split(':');
                if (pair.Length != 2 || !uint.TryParse(pair[0], out var id) || !ulong.TryParse(pair[1], out var gid) || !depots.TryAdd(id, gid)) return 1;
            }
            var result = Verify(args[1], new PublicBuildBinding(app, build, depots));
            Console.WriteLine("STEAMPATCH_INSTALLED_METADATA_PASS " + JsonSerializer.Serialize(result));
            return 0;
        }
    }
}

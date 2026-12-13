// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using SteamKit2;

namespace DepotDownloader
{
    internal static class LabAudit
    {
        static KeyValue Parse(byte[] bytes, uint app)
        {
            var state = new KeyValue();
            using var input = new MemoryStream(bytes, false);
            if (!state.ReadAsText(input) || !string.Equals(state.Name, "AppState", StringComparison.OrdinalIgnoreCase) ||
                state["appid"].AsUnsignedInteger() != app ||
                state.Children.GroupBy(k => k.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1))
                throw new InvalidDataException("Invalid copied ACF.");
            return state;
        }

        static Dictionary<uint, (ulong Manifest, ulong Size)> Depots(KeyValue state)
        {
            var result = new Dictionary<uint, (ulong, ulong)>();
            foreach (var entry in state["InstalledDepots"].Children)
                if (!uint.TryParse(entry.Name, out var id) || id == 0 ||
                    entry.Children.GroupBy(k => k.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
                    !ulong.TryParse(entry["manifest"].Value, out var gid) || gid == 0 || gid == ulong.MaxValue ||
                    !ulong.TryParse(entry["size"].Value, out var size) || !result.TryAdd(id, (gid, size)))
                    throw new InvalidDataException("Invalid copied depot record.");
            if (result.Count == 0) throw new InvalidDataException("Missing copied depot set.");
            return result;
        }

        static ulong Number(KeyValue state, string name)
        {
            if (!ulong.TryParse(state[name].Value, out var value))
                throw new InvalidDataException("Invalid ACF numeric field: " + name);
            return value;
        }

        internal static int Verify(string root, uint app, string originalDigest)
        {
            root = Path.GetFullPath(root);
            if (app == 0 || originalDigest == null || originalDigest.Length != 64 || !originalDigest.All(Uri.IsHexDigit) ||
                root.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p.Equals("steamapps", StringComparison.OrdinalIgnoreCase)) ||
                !File.Exists(Path.Combine(root, ".steampatch-lab")))
                throw new InvalidDataException("Marked isolated lab and original digest required.");
            LowSpacePatch.GuardPath(root, "probe");
            string meta = Path.Combine(root, ".DepotDownloader");
            string lockPath = Path.Combine(root, ".steampatch-lock");
            LowSpacePatch.GuardMetadata(lockPath);
            // No OpenOrCreate: an audit must not create or change any file.
            using var held = File.Open(lockPath, FileMode.Open, FileAccess.Read, FileShare.None);
            LowSpacePatch.RequireSingleLink(held);
            return VerifyLocked(root, app, originalDigest);
        }

        // Caller holds the same workspace lock through verification and external delivery.
        internal static int VerifyLocked(string root, uint app, string originalDigest)
        {
            string meta = Path.Combine(root, ".DepotDownloader");
            HandoffCommit.RequireNoPending(meta);
            CurrentUpdateReceipt.RequireAbsent(meta);
            if (HandoffWitness.IsPresent(meta)) throw new InvalidDataException("Pending handoff witness.");
            string acf = Path.Combine(meta, $"appmanifest_{app}.acf");
            string backup = acf + "." + originalDigest.ToUpperInvariant() + ".bak";
            byte[] old = HandoffCommit.ReadProtected(backup), current = HandoffCommit.ReadProtected(acf);
            if (!Convert.ToHexString(SHA256.HashData(old)).Equals(originalDigest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Original backup digest mismatch.");
            var prior = Depots(Parse(old, app));
            var state = Parse(current, app);
            var depots = Depots(state);
            ulong build = Number(state, "buildid");
            if (build == 0 || Number(state, "TargetBuildID") != build || Number(state, "StateFlags") != 4 ||
                !prior.Keys.ToHashSet().SetEquals(depots.Keys))
                throw new InvalidDataException("Invalid completed ACF binding.");
            foreach (var key in new[] { "BytesToDownload", "BytesDownloaded", "BytesToStage", "BytesStaged", "StagingSize", "UpdateResult" })
                if (Number(state, key) != 0) throw new InvalidDataException("Incomplete ACF counters.");
            string configPath = Path.Combine(meta, "depot.config");
            byte[] config = HandoffCommit.ReadProtected(configPath);
            using var configInput = new MemoryStream(config, false);
            using var decompressed = new DeflateStream(configInput, CompressionMode.Decompress);
            var installed = ProtobufModel.Instance.Deserialize<DepotConfigStore>(decompressed)?.InstalledManifestIDs;
            if (installed == null || !depots.Keys.ToHashSet().SetEquals(installed.Keys) ||
                depots.Any(d => installed[d.Key] != d.Value.Manifest))
                throw new InvalidDataException("ACF and installed depot config mismatch.");
            var manifests = new Dictionary<uint, DepotManifest>();
            foreach (var (id, info) in depots)
            {
                var manifest = LabOverlay.ReadCached(meta, id, info.Manifest);
                if (LabOverlay.FullSize(manifest) != info.Size) throw new InvalidDataException("ACF depot size mismatch.");
                manifests.Add(id, manifest);
            }
            var selection = LabOverlay.Resolve(root, app, build, old, manifests, true);
            LabOverlay.Bind(meta, selection, false);
            var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            ulong total = selection.Bytes;
            foreach (var choice in selection.Files)
            {
                var file = choice.File;
                if (file.Flags.HasFlag(EDepotFileFlag.Directory)) continue;
                var path = Path.GetFullPath(Path.Combine(root, file.FileName));
                if (!paths.Add(path)) throw new InvalidDataException("Overlapping selected payload.");
                using var payload = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                LowSpacePatch.RequireSingleLink(payload);
                if ((ulong)payload.Length != file.TotalSize || !SHA1.HashData(payload).AsSpan().SequenceEqual(file.FileHash))
                    throw new InvalidDataException("Audit payload mismatch: " + file.FileName);
            }
            if (total != Number(state, "SizeOnDisk") ||
                !HandoffCommit.ReadProtected(acf).AsSpan().SequenceEqual(current) ||
                !HandoffCommit.ReadProtected(configPath).AsSpan().SequenceEqual(config) ||
                !HandoffCommit.ReadProtected(backup).AsSpan().SequenceEqual(old))
                throw new InvalidDataException("Audit metadata changed or total size differs.");
            HandoffCommit.RequireNoPending(meta);
            CurrentUpdateReceipt.RequireAbsent(meta);
            if (HandoffWitness.IsPresent(meta)) throw new InvalidDataException("Pending handoff witness.");
            Console.WriteLine("LAB_AUDIT_PASS " + JsonSerializer.Serialize(new { AppId = app, Build = build, Depots = depots.Count, Files = paths.Count, Bytes = total }));
            return 0;
        }
    }
}

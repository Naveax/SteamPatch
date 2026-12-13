// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using SteamKit2;

namespace DepotDownloader
{
    internal static class LabHandoff
    {
        static byte[] ReadProtected(string path)
        {
            LowSpacePatch.GuardMetadata(path);
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            LowSpacePatch.RequireSingleLink(stream);
            if (stream.Length > 4 * 1024 * 1024) throw new InvalidDataException("ACF exceeds supported size.");
            var data = new byte[checked((int)stream.Length)]; stream.ReadExactly(data); return data;
        }

        // Intentionally only operates on a copied ACF in the isolated metadata directory.
        // The caller supplies a fixture build ID; this is not an authoritative Steam build receipt.
        internal static int Finalize(string root, uint app, ulong build, string expected)
        {
            root = Path.GetFullPath(root);
            if (app == 0 || build == 0 || !File.Exists(Path.Combine(root, ".steampatch-lab")) ||
                root.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p.Equals("steamapps", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Only an isolated marked lab is supported.");
            LowSpacePatch.GuardPath(root, "probe");
            var meta = Path.Combine(root, ".DepotDownloader");
            LowSpacePatch.GuardMetadata(meta);
            LowSpacePatch.GuardMetadata(Path.Combine(root, ".steampatch-lock"));
            using var patchLock = File.Open(Path.Combine(root, ".steampatch-lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            LowSpacePatch.RequireSingleLink(patchLock);
            return FinalizeLockedAsync(root, app, build, expected, null, null).GetAwaiter().GetResult();
        }

        // Caller holds the existing isolated workspace lock throughout the live session.
        internal static async Task<int> FinalizeLockedAsync(string root, uint app, ulong build, string expected,
            IReadOnlyDictionary<uint, DepotManifest> fresh, Func<Task> recheck)
        {
            var meta = Path.Combine(root, ".DepotDownloader");
            LowSpacePatch.GuardMetadata(meta);
            if (build == 0 || (fresh != null && recheck == null))
                throw new InvalidDataException("Missing build correspondence.");
            if (Directory.EnumerateFiles(meta, "pending-*.json").Any() ||
                Directory.EnumerateFileSystemEntries(meta, "global-stash-*").Any())
                throw new InvalidDataException("Pending transaction; complete recovery first.");
            var acf = Path.Combine(meta, $"appmanifest_{app}.acf");
            LowSpacePatch.GuardMetadata(acf);
            var original = ReadProtected(acf);
            var digest = Convert.ToHexString(SHA256.HashData(original));
            if (!digest.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Original ACF hash mismatch.");
            var state = new KeyValue();
            using (var input = new MemoryStream(original, false))
                if (!state.ReadAsText(input)) throw new InvalidDataException("Cannot parse copied ACF.");
            if (!string.Equals(state.Name, "AppState", StringComparison.OrdinalIgnoreCase) ||
                state.Children.GroupBy(k => k.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
                state["InstalledDepots"].Children.Any(e => e.Children.GroupBy(k => k.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1)))
                throw new InvalidDataException("Ambiguous copied ACF fields.");
            if (state == null || state["appid"].AsUnsignedInteger() != app || state["InstalledDepots"].Children.Count == 0)
                throw new InvalidDataException("Invalid copied appmanifest.");
            LowSpacePatch.GuardMetadata(Path.Combine(meta, "depot.config"));
            if (fresh == null) DepotConfigStore.LoadFromFile(Path.Combine(meta, "depot.config"));
            var installed = DepotConfigStore.Instance.InstalledManifestIDs;
            var requested = new HashSet<uint>();
            foreach (var entry in state["InstalledDepots"].Children)
                if (!uint.TryParse(entry.Name, out var id) || !requested.Add(id))
                    throw new InvalidDataException("Invalid or duplicate installed depot.");
            if (!requested.SetEquals(installed.Keys) || (fresh != null && !requested.SetEquals(fresh.Keys)))
                throw new InvalidDataException("Complete exact depot set required.");
            var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            ulong total = 0;
            foreach (var entry in state["InstalledDepots"].Children)
            {
                uint id = uint.Parse(entry.Name);
                ulong gid = installed[id];
                if (gid == 0 || gid == ulong.MaxValue) throw new InvalidDataException("Invalid target manifest.");
                LowSpacePatch.GuardMetadata(Path.Combine(meta, $"{id}_{gid}.manifest"));
                LowSpacePatch.GuardMetadata(Path.Combine(meta, $"{id}_{gid}.manifest.sha"));
                if (entry["manifest"] == KeyValue.Invalid || entry["size"] == KeyValue.Invalid)
                    throw new InvalidDataException("Incomplete original depot metadata.");
                var manifest = fresh == null ? Util.LoadManifestFromFile(meta, id, gid, true) : fresh[id];
                if (manifest == null || manifest.DepotID != id || manifest.ManifestGID != gid || manifest.FilenamesEncrypted)
                    throw new InvalidDataException("Target manifest unavailable or mismatched.");
                ulong size = 0;
                foreach (var f in manifest.Files)
                {
                    if (f.Flags.HasFlag(EDepotFileFlag.Directory)) continue;
                    LowSpacePatch.GuardPath(root, f.FileName);
                    if (!paths.Add(Path.GetFullPath(Path.Combine(root, f.FileName))))
                        throw new InvalidDataException("Overlapping depot files require explicit ownership resolution.");
                    using var stream = File.Open(Path.Combine(root, f.FileName), FileMode.Open, FileAccess.Read, FileShare.Read);
                    LowSpacePatch.RequireSingleLink(stream);
                    if ((ulong)stream.Length != f.TotalSize || !SHA1.HashData(stream).AsSpan().SequenceEqual(f.FileHash))
                        throw new InvalidDataException("Final file verification failed: " + f.FileName);
                    size = checked(size + f.TotalSize);
                }
                total = checked(total + size);
                entry["manifest"].Value = gid.ToString(System.Globalization.CultureInfo.InvariantCulture);
                entry["size"].Value = size.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            void Set(string name, string value)
            {
                if (state[name] == KeyValue.Invalid) state.Children.Add(new KeyValue(name, value));
                else state[name].Value = value;
            }
            Set("buildid", build.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Set("TargetBuildID", build.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Set("SizeOnDisk", total.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var name in new[] { "BytesToDownload", "BytesDownloaded", "BytesToStage", "BytesStaged", "StagingSize", "UpdateResult" }) Set(name, "0");
            Set("StateFlags", "4");
            var temp = acf + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var backup = acf + "." + digest + ".bak";
            try
            {
                state.SaveToFile(temp, false);
                using (var stream = File.Open(temp, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) stream.Flush(true);
                if (recheck != null) await recheck().ConfigureAwait(false);
                if (!SHA256.HashData(ReadProtected(acf)).AsSpan().SequenceEqual(SHA256.HashData(original)))
                    throw new InvalidDataException("ACF changed during verification.");
                LowSpacePatch.GuardMetadata(backup);
                if (File.Exists(backup)) throw new IOException("Backup already exists; inspect before retry.");
                File.Replace(temp, acf, backup);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            Console.WriteLine(fresh == null ? "LAB_HANDOFF_PASS app={0} build={1} depots={2} bytes={3}" : "CURRENT_LAB_HANDOFF_PASS app={0} build={1} depots={2} bytes={3}", app, build, requested.Count, total);
            return 0;
        }
    }
}

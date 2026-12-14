// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace DepotDownloader
{
    // A local receipt records possible dispatch, not guaranteed Steam execution.
    // The caller holds the per-user native queue lock throughout.
    internal static class NativeSteamReceipt
    {
        internal record Entry(uint App, uint Build, SortedDictionary<uint, ulong> Depots, SteamClientEvidence.Cursor Cursor)
        {
            internal PublicBuildBinding Target() => new(App, Build, Depots);
        }
        static string PathFor(string root) => Path.Combine(root, "native-pending-v1.json");
        internal static string DefaultRoot() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SteamPatch");
        internal static bool PendingExists(string root)
        {
            try
            {
                string path = PathFor(root);
                LowSpacePatch.GuardMetadata(path);
                return File.Exists(path) || Directory.Exists(path);
            }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }
        internal static bool SameTarget(Entry pending, PublicBuildBinding target)
        {
            try { pending.Target().RequireSame(target); return true; }
            catch (InvalidDataException) { return false; }
        }
        static byte[] Bytes(Entry e) => JsonSerializer.SerializeToUtf8Bytes(e);
        internal static Entry Load(string root)
        {
            var path = PathFor(root);
            LowSpacePatch.GuardMetadata(path);
            if (Directory.Exists(path)) throw new InvalidDataException("Unexpected native receipt directory.");
            if (!File.Exists(path)) return null;
            var raw = HandoffCommit.ReadProtected(path);
            if (raw.Length > 256 * 1024) throw new InvalidDataException("Native receipt too large.");
            var e = JsonSerializer.Deserialize<Entry>(raw);
            if (e == null || e.Depots == null || e.Depots.Count > 4096 || e.Cursor == null ||
                e.Cursor.Offset < 0 || e.Cursor.AnchorLength != Math.Min(4096, e.Cursor.Offset) ||
                string.IsNullOrEmpty(e.Cursor.FileIdentity) || e.Cursor.AnchorSHA256?.Length != 64 ||
                !e.Cursor.AnchorSHA256.All(Uri.IsHexDigit) || !raw.AsSpan().SequenceEqual(Bytes(e)))
                throw new InvalidDataException("Invalid native update receipt.");
            _ = e.Target();
            return e;
        }
        internal static Entry Begin(string root, PublicBuildBinding target, SteamClientEvidence.Cursor cursor)
        {
            if (Load(root) != null) throw new InvalidDataException("Prior native update requires reconciliation.");
            var e = new Entry(target.App, target.Build, new SortedDictionary<uint, ulong>(
                target.DepotIds().ToDictionary(id => id, id => target.ManifestFor(id))), cursor);
            string path = PathFor(root), temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var f = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { f.Write(Bytes(e)); f.Flush(true); }
                File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return Load(root) ?? throw new InvalidDataException("Native receipt missing after commit.");
        }
        internal static void Complete(string root, Entry expected)
        {
            var current = Load(root);
            if (current == null || !Bytes(current).AsSpan().SequenceEqual(Bytes(expected)))
                throw new InvalidDataException("Native receipt changed before completion.");
            File.Delete(PathFor(root));
        }
    }
}

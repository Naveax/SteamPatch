// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace DepotDownloader
{
    // Canonical intent persists across the gap between completed depot writes and ACF handoff.
    // Caller owns the cooperative lab lock. It is not an authenticated receipt.
    internal static class CurrentUpdateReceipt
    {
        static string PathFor(string meta) => Path.Combine(meta, "current-update.json");
        static bool Exists(string path)
        {
            LowSpacePatch.GuardMetadata(path);
            if (Directory.Exists(path)) throw new InvalidDataException("Invalid current-update receipt path.");
            return File.Exists(path);
        }
        static byte[] Encode(PublicBuildBinding binding, string digest)
        {
            if (digest == null || digest.Length != 64 || !digest.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid original ACF digest.");
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                Schema = 1,
                binding.App,
                binding.Build,
                OriginalAcfSHA256 = digest.ToUpperInvariant(),
                Depots = binding.DepotIds().Select(id => new { DepotId = id, ManifestId = binding.ManifestFor(id) }).ToArray()
            });
        }
        internal static void RequireAbsent(string meta)
        {
            if (Exists(PathFor(meta))) throw new InvalidDataException("Pending current update; resume the exact original operation.");
        }
        internal static void RequireCompatible(string meta, PublicBuildBinding binding, string digest)
        {
            string path = PathFor(meta);
            if (Exists(path) && !HandoffCommit.ReadProtected(path).AsSpan().SequenceEqual(Encode(binding, digest)))
                throw new InvalidDataException("Pending current-update binding differs; preserve the original transaction.");
        }
        internal static void Begin(string meta, PublicBuildBinding binding, string digest)
        {
            RequireCompatible(meta, binding, digest);
            string path = PathFor(meta);
            if (Exists(path)) return;
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var f = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { f.Write(Encode(binding, digest)); f.Flush(true); }
                File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        internal static void RequirePresent(string meta, PublicBuildBinding binding, string digest)
        {
            if (!Exists(PathFor(meta))) throw new InvalidDataException("Missing current-update receipt.");
            RequireCompatible(meta, binding, digest);
        }
        internal static void Complete(string meta, PublicBuildBinding binding, string digest)
        {
            RequirePresent(meta, binding, digest);
            File.Delete(PathFor(meta));
        }
    }
}

// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace DepotDownloader
{
    internal sealed record PatchReceipt(uint App, uint Depot, ulong Target, ulong Previous);

    internal static class PatchJournal
    {
        static string Name(string root, uint depot) => Path.Combine(root, $"pending-{depot}.json");

        internal static PatchReceipt Read(string root, uint app, uint depot, ulong target)
        {
            var path = Name(root, depot);
            LowSpacePatch.GuardMetadata(path);
            if (!File.Exists(path)) return null;
            var receipt = JsonSerializer.Deserialize<PatchReceipt>(File.ReadAllText(path));
            if (receipt == null || receipt.App != app || receipt.Depot != depot || receipt.Target != target)
                throw new InvalidDataException("Pending low-space transaction targets a different manifest; resume its exact manifest first.");
            return receipt;
        }

        internal static void RequireCompatibleSet(string root, IEnumerable<PatchReceipt> targets)
        {
            var expected = targets.ToDictionary(t => t.Depot);
            foreach (var path in Directory.EnumerateFiles(root, "pending-*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (!uint.TryParse(name.AsSpan("pending-".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                    name != $"pending-{id}" || !expected.TryGetValue(id, out var target))
                    throw new InvalidDataException("Unresolved pending depot outside this update; resume it before starting another.");
                if (Read(root, target.App, target.Depot, target.Target) == null)
                    throw new InvalidDataException("Pending receipt disappeared during preflight.");
            }
        }

        internal static void Begin(string root, PatchReceipt receipt)
        {
            if (Read(root, receipt.App, receipt.Depot, receipt.Target) != null) return;
            var path = Name(root, receipt.Depot);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, receipt);
                    stream.Flush(true);
                }
                File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal static void Complete(string root, uint app, uint depot, ulong target)
        {
            if (Read(root, app, depot, target) == null)
                throw new InvalidDataException("No matching pending low-space transaction.");
            File.Delete(Name(root, depot));
        }
    }
}

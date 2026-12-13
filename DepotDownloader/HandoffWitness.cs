// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace DepotDownloader
{
    // An exact-byte witness for cleanup of a completed copied-ACF replacement.
    // Not a new payload verification or a signed receipt.
    internal static class HandoffWitness
    {
        internal record Proof(uint App, string Original, string Prepared, string Intent);
        static string PathFor(string meta) => Path.Combine(meta, "handoff-witness.json");
        static string Hash(string path) => Convert.ToHexString(SHA256.HashData(HandoffCommit.ReadProtected(path)));
        static bool Exists(string path)
        {
            LowSpacePatch.GuardMetadata(path);
            if (Directory.Exists(path)) throw new InvalidDataException("Invalid witness path.");
            return File.Exists(path);
        }
        internal static bool IsPresent(string meta) => Exists(PathFor(meta));
        static Proof Read(string meta)
        {
            var p = JsonSerializer.Deserialize<Proof>(HandoffCommit.ReadProtected(PathFor(meta)));
            if (p == null || p.App == 0 || new[] { p.Original, p.Prepared, p.Intent }.Any(s => s == null || s.Length != 64 || !s.All(Uri.IsHexDigit)))
                throw new InvalidDataException("Invalid handoff witness.");
            return p;
        }
        internal static void Prepare(string meta, uint app, string acf, string temp)
        {
            var proof = new Proof(app, Hash(acf), Hash(temp), Hash(Path.Combine(meta, "current-update.json")));

            var path = PathFor(meta);
            if (Exists(path))
            {
                if (Read(meta) != proof) throw new InvalidDataException("Existing handoff witness differs.");
                return;
            }
            var scratch = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = File.Open(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { JsonSerializer.Serialize(stream, proof); stream.Flush(true); }
                File.Move(scratch, path);
            }
            finally { if (File.Exists(scratch)) File.Delete(scratch); }
        }
        internal static void RecoverCommitted(string meta, uint app, string expectedOriginal)
        {
            var p = Read(meta);
            if (p.App != app || !string.Equals(p.Original, expectedOriginal, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Handoff witness identity mismatch.");
            HandoffCommit.RequireNoPending(meta);
            var acf = Path.Combine(meta, $"appmanifest_{app}.acf");
            var backup = acf + "." + p.Original + ".bak";
            if (Hash(acf) != p.Prepared || Hash(backup) != p.Original)
                throw new InvalidDataException("Committed ACF or original backup differs.");
            var intent = Path.Combine(meta, "current-update.json");
            if (Exists(intent))
            {
                if (Hash(intent) != p.Intent) throw new InvalidDataException("Current-update intent differs.");
                File.Delete(intent);
            }
            File.Delete(PathFor(meta));
        }
    }
}

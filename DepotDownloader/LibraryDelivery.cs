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
    // External ACF transaction. This entry point is exercised only in a marked
    // disposable library; production lifecycle ownership is not yet established.
    internal static class LibraryDelivery
    {
        internal record Proof(uint App, string Original, string Prepared, ulong Build);
        static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
        static byte[] Read(string path) => HandoffCommit.ReadProtected(path);
        static string Hash(string path) => Digest(Read(path));
        static bool Exists(string path)
        {
            LowSpacePatch.GuardMetadata(path);
            if (Directory.Exists(path)) throw new InvalidDataException("Unexpected directory in delivery.");
            return File.Exists(path);
        }
        static void Create(string path, byte[] bytes)
        {
            LowSpacePatch.GuardMetadata(path);
            string scratch = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = File.Open(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { stream.Write(bytes); stream.Flush(true); }
                File.Move(scratch, path);
            }
            finally { if (File.Exists(scratch)) File.Delete(scratch); }
        }
        static KeyValue Parse(byte[] bytes, uint app, string folder)
        {
            var state = new KeyValue();
            using var stream = new MemoryStream(bytes, false);
            if (!state.ReadAsText(stream) || state.Name != "AppState" || state["appid"].AsUnsignedInteger() != app ||
               state["installdir"].Value != folder || state.Children.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1))
                throw new InvalidDataException("Delivery ACF identity mismatch.");
            return state;
        }
        static Dictionary<uint, ulong> Depots(KeyValue state)
        {
            var result = new Dictionary<uint, ulong>();
            foreach (var e in state["InstalledDepots"].Children)
                if (e.Children.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
                   !uint.TryParse(e.Name, out var id) || id == 0 || !ulong.TryParse(e["manifest"].Value, out var gid) || gid == 0 || gid == ulong.MaxValue ||
                   !result.TryAdd(id, gid)) throw new InvalidDataException("Invalid delivery depot set.");
            if (result.Count == 0) throw new InvalidDataException("Empty delivery depot set.");
            return result;
        }

        internal static string RequireFixture(string library, uint app, string digest)
        {
            library = Path.TrimEndingDirectorySeparator(Path.GetFullPath(library));
            if (app == 0 || digest == null || digest.Length != 64 || !digest.All(Uri.IsHexDigit) ||
               library.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p.Equals("steamapps", StringComparison.OrdinalIgnoreCase)) ||
               !File.Exists(Path.Combine(library, ".steampatch-delivery-fixture")))
                throw new InvalidDataException("Marked disposable library required; actual Steam delivery disabled.");
            LowSpacePatch.GuardMetadata(library);
            var marker = Read(Path.Combine(library, ".steampatch-delivery-fixture"));
            if (!marker.AsSpan().SequenceEqual(System.Text.Encoding.ASCII.GetBytes("SteamPatch-library-fixture-v1")))
                throw new InvalidDataException("Fixture marker invalid.");
            return library;
        }

        internal static bool ValidateBeforeUpdate(string library, string install, uint app, string digest)
        {
            library = RequireFixture(library, app, digest);
            string root = Path.Combine(library, "common", "Fixture");
            if (!Path.TrimEndingDirectorySeparator(Path.GetFullPath(install)).Equals(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("Fixture payload path differs.");
            string meta = Path.Combine(root, ".DepotDownloader");
            string prepared = Path.Combine(meta, $"appmanifest_{app}.acf");
            string backup = prepared + "." + digest.ToUpperInvariant() + ".bak";
            var external = Read(Path.Combine(library, $"appmanifest_{app}.acf"));

            if (Exists(backup))
            {
                // A completed internal replacement has a durable old-byte backup.
                // The full payload and external delivery evidence are checked later,
                // only after fresh authenticated target resolution.
                if (Hash(backup) != digest.ToUpperInvariant()) throw new InvalidDataException("Internal original backup differs.");
                var current = Read(prepared);
                Parse(current, app, "Fixture");
                if (Digest(external) != digest.ToUpperInvariant() && Digest(external) != Digest(current))
                    throw new InvalidDataException("External delivery state differs.");
                return true;
            }
            if (Digest(external) != digest.ToUpperInvariant()) throw new InvalidDataException("External original ACF differs.");
            Parse(external, app, "Fixture");
            return false;
        }

        internal static void ResumeFixture(string library, string install, uint app, string digest, PublicBuildBinding binding, Action recheck)
        {
            if (!ValidateBeforeUpdate(library, install, app, digest) || binding == null || recheck == null || binding.App != app)
                throw new InvalidDataException("Completed internal delivery required.");
            string meta = Path.Combine(install, ".DepotDownloader");
            var state = Parse(Read(Path.Combine(meta, $"appmanifest_{app}.acf")), app, "Fixture");
            if (!ulong.TryParse(state["buildid"].Value, out var build) || build != binding.Build)
                throw new InvalidDataException("Completed internal build differs from fresh target.");
            binding.RequireManifests(Depots(state));
            recheck();
            if (HandoffWitness.IsPresent(meta)) HandoffWitness.RecoverCommitted(meta, app, digest);
            DeliverFixture(library, app, digest, true, binding, recheck);
            Console.WriteLine("LIBRARY_DELIVERY_RESUME_PASS payloadDownloads=0");
        }

        internal static int DeliverFixture(string library, uint app, string digest, bool payloadAlreadyHeld = false, PublicBuildBinding binding = null, Action recheck = null, Action<string> fixtureCheckpoint = null)
        {
            library = RequireFixture(library, app, digest);
            if ((binding == null) != (recheck == null) || payloadAlreadyHeld != (binding != null)) throw new InvalidDataException("Missing automatic delivery authority.");
            // Fixed fixture paths; no arbitrary target accepted from a receipt.
            string folder = "Fixture", root = Path.Combine(library, "common", folder);
            string meta = Path.Combine(root, ".DepotDownloader"), acf = Path.Combine(library, $"appmanifest_{app}.acf");
            string prepared = Path.Combine(meta, $"appmanifest_{app}.acf");

            LowSpacePatch.GuardPath(root, "probe");
            if (!File.Exists(Path.Combine(root, ".steampatch-lab"))) throw new InvalidDataException("Marked payload required.");
            string payloadLock = Path.Combine(root, ".steampatch-lock");
            LowSpacePatch.GuardMetadata(payloadLock);
            using var payloadHeld = payloadAlreadyHeld ? null : File.Open(payloadLock, FileMode.Open, FileAccess.Read, FileShare.None);
            if (payloadHeld != null) LowSpacePatch.RequireSingleLink(payloadHeld);
            string workspace = Path.Combine(library, ".steampatch-delivery");
            LowSpacePatch.GuardMetadata(workspace); Directory.CreateDirectory(workspace);
            string lockPath = Path.Combine(workspace, "delivery.lock");
            LowSpacePatch.GuardMetadata(lockPath);
            using var held = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            LowSpacePatch.RequireSingleLink(held);
            // Independent full payload verification also binds prepared ACF to original backup.
            LabAudit.VerifyLocked(root, app, digest);
            var original = Read(prepared + "." + digest.ToUpperInvariant() + ".bak");
            var current = Read(prepared);
            if (Digest(original) != digest.ToUpperInvariant()) throw new InvalidDataException("Original delivery digest mismatch.");
            var oldState = Parse(original, app, folder); var newState = Parse(current, app, folder);
            if (!Depots(oldState).Keys.ToHashSet().SetEquals(Depots(newState).Keys) ||
                !ulong.TryParse(newState["buildid"].Value, out var build) || build == 0)
                throw new InvalidDataException("Delivery target binding invalid.");
            if (binding != null)
            {
                if (binding.App != app || binding.Build != build) throw new InvalidDataException("Fresh delivery build differs.");
                binding.RequireManifests(Depots(newState));
                recheck();
            }
            var proof = new Proof(app, Digest(original), Digest(current), build);
            byte[] proofBytes = JsonSerializer.SerializeToUtf8Bytes(proof);
            string intent = Path.Combine(workspace, "intent.json"), backup = Path.Combine(workspace, "original.acf"),
                stage = Path.Combine(workspace, "prepared.acf"), complete = Path.Combine(workspace, "complete.json");
            foreach (var path in new[] { intent, backup, stage, complete, acf }) LowSpacePatch.GuardMetadata(path);
            bool hasIntent = Exists(intent), hasBackup = Exists(backup), hasStage = Exists(stage), hasComplete = Exists(complete);
            string observed = Hash(acf);
            if (hasIntent && !Read(intent).AsSpan().SequenceEqual(proofBytes)) throw new InvalidDataException("Delivery intent differs.");
            if (hasComplete)
            {
                if (!hasIntent || !hasBackup || hasStage || observed != proof.Prepared || Hash(backup) != proof.Original ||
                   !Read(complete).AsSpan().SequenceEqual(proofBytes)) throw new InvalidDataException("Completed delivery evidence differs.");
                Console.WriteLine("LIBRARY_DELIVERY_ALREADY_COMMITTED"); return 0;
            }
            if (!hasIntent)
            {
                if (hasBackup || hasStage || observed != proof.Original) throw new InvalidDataException("Unbound library state.");
                Create(intent, proofBytes); hasIntent = true;
            }
            if (hasBackup)
            {
                if (hasStage || observed != proof.Prepared || Hash(backup) != proof.Original)
                    throw new InvalidDataException("Ambiguous committed delivery.");
            }
            else
            {
                if (observed != proof.Original) throw new InvalidDataException("Original library ACF changed.");
                if (!hasStage) Create(stage, current);
                if (Hash(stage) != proof.Prepared) throw new InvalidDataException("Prepared delivery bytes changed.");
                // Revalidate all content immediately before marking the external library current.
                LabAudit.VerifyLocked(root, app, digest);
                recheck?.Invoke();
                if (Hash(acf) != proof.Original || Hash(prepared) != proof.Prepared ||
                   Hash(stage) != proof.Prepared || Exists(backup) || !Read(intent).AsSpan().SequenceEqual(proofBytes))
                    throw new InvalidDataException("Delivery changed at commit boundary.");
                fixtureCheckpoint?.Invoke("before-replace");
                File.Replace(stage, acf, backup);
                fixtureCheckpoint?.Invoke("after-replace");
                if (Hash(acf) != proof.Prepared || Hash(backup) != proof.Original || Exists(stage))
                    throw new InvalidDataException("Delivery readback mismatch.");
            }
            // Durable completion follows replacement. A crash before this is recoverable
            // from exact intent + backup + installed ACF, not by reapplying a stale target.
            Create(complete, proofBytes);
            Console.WriteLine("LIBRARY_DELIVERY_FIXTURE_PASS " + JsonSerializer.Serialize(new { AppId = app, Build = build, OriginalSHA256 = proof.Original, PreparedSHA256 = proof.Prepared, StateFlags = 4 }));
            return 0;
        }
    }
}

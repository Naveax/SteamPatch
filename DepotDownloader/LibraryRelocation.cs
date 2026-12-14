// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
using System;
using System.IO;
using System.Diagnostics;
using System.Collections.Generic;
using System.Threading.Tasks;
using SteamKit2;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace DepotDownloader
{
    // The directory rename is same-volume: payload objects are retained, not copied.
    // The outer lock serializes relocation. The inner lock pins the moved directory
    // by a stable file identity and excludes another SteamPatch payload writer.
    internal sealed class LibraryRelocation : IDisposable
    {
        internal record Intent(uint App, string Original, string Identity);
        internal record Ready(Intent Binding, string Prepared);
        readonly string library, source, parked, workspace, acf, intentPath, readyPath, digest;
        readonly uint app;
        readonly FileStream held;

        static bool Exists(string path)
        {
            LowSpacePatch.GuardMetadata(path);
            return File.Exists(path) || Directory.Exists(path);
        }
        static bool DirectoryPresent(string path)
        {
            if (!Exists(path)) return false;
            if (!Directory.Exists(path)) throw new InvalidDataException("Unexpected relocation file.");
            return true;
        }
        static string Hash(string path) => Convert.ToHexString(SHA256.HashData(HandoffCommit.ReadProtected(path)));
        static void Create(string path, byte[] bytes)
        {
            LowSpacePatch.GuardMetadata(path);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var f = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { f.Write(bytes); f.Flush(true); }
                File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        internal LibraryRelocation(string library, uint app, string digest)
        {
            this.library = LibraryDelivery.RequireFixture(library, app, digest);
            this.app = app; this.digest = digest.ToUpperInvariant();
            source = Path.Combine(this.library, "common", "Fixture");
            workspace = Path.Combine(this.library, ".steampatch-relocation");
            parked = Path.Combine(workspace, "payload");
            acf = Path.Combine(this.library, $"appmanifest_{app}.acf");
            intentPath = Path.Combine(workspace, "intent.json");
            readyPath = Path.Combine(workspace, "ready.json");
            LowSpacePatch.GuardMetadata(workspace);
            Directory.CreateDirectory(workspace);
            string gate = Path.Combine(workspace, "relocation.lock");
            LowSpacePatch.GuardMetadata(gate);
            held = File.Open(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try { LowSpacePatch.RequireSingleLink(held); } catch { held.Dispose(); throw; }
        }
        string Locate()
        {
            bool a = DirectoryPresent(source), b = DirectoryPresent(parked);
            if (a == b) throw new InvalidDataException("Ambiguous relocation paths.");
            return a ? source : parked;
        }
        FileStream LockPayload(string root)
        {
            LowSpacePatch.GuardPath(root, "probe");
            string marker = Path.Combine(root, ".steampatch-lab");
            if (!File.Exists(marker)) throw new InvalidDataException("Marked fixture payload required.");
            LowSpacePatch.GuardMetadata(marker);
            string path = Path.Combine(root, ".steampatch-lock");
            LowSpacePatch.GuardMetadata(path);
            var f = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            try { LowSpacePatch.RequireSingleLink(f); return f; } catch { f.Dispose(); throw; }
        }
        Intent Bound(FileStream payload)
        {
            var expected = new Intent(app, digest, LowSpacePatch.HandleIdentity(payload));
            if (!HandoffCommit.ReadProtected(intentPath).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(expected)))
                throw new InvalidDataException("Relocation intent or payload identity differs.");
            return expected;
        }
        void RequireOriginal()
        {
            if (Hash(acf) != digest) throw new InvalidDataException("Original external ACF changed.");
        }
        internal void Park()
        {
            RequireOriginal();
            string root = Locate();
            if (Exists(readyPath)) throw new InvalidDataException("Relocation already ready for restoration.");
            using (var payload = LockPayload(root))
            {
                if (!Exists(intentPath))
                {
                    if (root != source) throw new InvalidDataException("Unbound parked directory.");
                    string internalAcf = Path.Combine(root, ".DepotDownloader", $"appmanifest_{app}.acf");
                    if (Hash(internalAcf) != digest) throw new InvalidDataException("Original internal ACF differs.");
                    Create(intentPath, JsonSerializer.SerializeToUtf8Bytes(new Intent(app, digest, LowSpacePatch.HandleIdentity(payload))));
                }
                Bound(payload);
            }
            RequireOriginal();
            if (root == source) Directory.Move(source, parked);
            if (Locate() != parked) throw new InvalidDataException("Parked path readback differs.");
            using (var payload = LockPayload(parked)) Bound(payload);
            Console.WriteLine("LIBRARY_RELOCATION_PARKED");
        }
        internal void Restore()
        {
            RequireOriginal();
            string root = Locate();
            using (var payload = LockPayload(root))
            {
                var binding = Bound(payload);
                if (root == source && !Exists(readyPath)) throw new InvalidDataException("Unbound restored path.");
                LabAudit.VerifyLocked(root, app, digest);
                var prepared = Hash(Path.Combine(root, ".DepotDownloader", $"appmanifest_{app}.acf"));
                var proof = JsonSerializer.SerializeToUtf8Bytes(new Ready(binding, prepared));
                if (Exists(readyPath))
                {
                    if (!HandoffCommit.ReadProtected(readyPath).AsSpan().SequenceEqual(proof))
                        throw new InvalidDataException("Relocation ready evidence differs.");
                }
                else Create(readyPath, proof);
            }
            RequireOriginal();
            if (root == parked) Directory.Move(parked, source);
            if (Locate() != source) throw new InvalidDataException("Restored path readback differs.");
            using (var payload = LockPayload(source))
            {
                Bound(payload);
                LabAudit.VerifyLocked(source, app, digest);
            }
            Console.WriteLine("LIBRARY_RELOCATION_RESTORED");
        }
        void RequirePrepared(string root, PublicBuildBinding target)
        {
            using var payload = LockPayload(root);
            var bound = Bound(payload);
            var meta = Path.Combine(root, ".DepotDownloader");
            if (HandoffWitness.IsPresent(meta)) HandoffWitness.RecoverCommitted(meta, app, digest);
            LabAudit.VerifyLocked(root, app, digest);
            var state = new KeyValue();
            using var input = new MemoryStream(HandoffCommit.ReadProtected(Path.Combine(meta, $"appmanifest_{app}.acf")), false);
            if (!state.ReadAsText(input) || !uint.TryParse(state["buildid"].Value, out var build) || build != target.Build)
                throw new InvalidDataException("Prepared target differs.");
            var map = new Dictionary<uint, ulong>();
            foreach (var e in state["InstalledDepots"].Children)
                if (!uint.TryParse(e.Name, out var id) || !ulong.TryParse(e["manifest"].Value, out var gid) || !map.TryAdd(id, gid))
                    throw new InvalidDataException("Prepared depot identity differs.");
            target.RequireManifests(map);
            if (Exists(readyPath))
            {
                var ready = new Ready(bound, Hash(Path.Combine(meta, $"appmanifest_{app}.acf")));
                if (!HandoffCommit.ReadProtected(readyPath).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(ready)))
                    throw new InvalidDataException("Relocation ready evidence differs.");
            }
        }
        async Task Worker(string root, FixtureBatch.Entry entry, bool deliver)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Process path unavailable"))
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "SteamPatch.dll"));
            foreach (var arg in new[] { "-app", app.ToString(), "-dir", root, "-lab-update-current", digest, "-fixture-expected-target", JsonSerializer.Serialize(entry) })
                start.ArgumentList.Add(arg);
            if (deliver) { start.ArgumentList.Add("-fixture-library-delivery"); start.ArgumentList.Add(library); }
            if (entry.SpaceLimitMiB.HasValue)
            {
                start.ArgumentList.Add("-space-limit-mib");
                start.ArgumentList.Add(entry.SpaceLimitMiB.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            start.ArgumentList.Add("-depot");
            foreach (var id in entry.Depots.Keys.Order()) start.ArgumentList.Add(id.ToString());
            using var child = Process.Start(start) ?? throw new IOException("Relocation worker unavailable.");
            child.StandardInput.Close();
            bool done = false;
            bool resumed = false;
            string spaceEvidence = null;
            async Task Pump(StreamReader reader, bool stdout)
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is string line)
                {
                    if (!stdout) continue;
                    if (line.StartsWith("CURRENT_LAB_UPDATE_PASS", StringComparison.Ordinal)) done = true;
                    if (line == "LIBRARY_DELIVERY_RESUME_PASS payloadDownloads=0") { done = true; resumed = true; }
                    if (line.StartsWith("STEAMPATCH_SPACE ", StringComparison.Ordinal))
                        spaceEvidence = line["STEAMPATCH_SPACE ".Length..];
                }
            }
            await Task.WhenAll(Pump(child.StandardOutput, true), Pump(child.StandardError, false), child.WaitForExitAsync()).ConfigureAwait(false);
            if (spaceEvidence != null)
            {
                using var doc = JsonDocument.Parse(spaceEvidence);
                var v = doc.RootElement;
                long free = v.GetProperty("EffectiveFreeBytes").GetInt64(), growth = v.GetProperty("AllocationGrowthBytes").GetInt64();
                bool fits = v.GetProperty("Fits").GetBoolean();
                if (free < 0 || growth < 0 || (entry.SpaceLimitMiB.HasValue && free > checked(entry.SpaceLimitMiB.Value * 1024 * 1024)) ||
                    fits != DiskBudget.Fits(free, growth))
                    throw new InvalidDataException("Relocation worker space evidence differs.");
                Console.WriteLine("LIBRARY_RELOCATION_SPACE " + JsonSerializer.Serialize(new { App = app, EffectiveFreeBytes = free, AllocationGrowthBytes = growth, Fits = fits }));
                if (!fits) throw new InvalidDataException("Insufficient relocation space; workspace retained.");
            }
            if (child.ExitCode != 0 || !done || (entry.SpaceLimitMiB.HasValue && spaceEvidence == null && !resumed))
                throw new InvalidDataException("Relocation worker did not complete; workspace retained.");
        }
        internal async Task RunFixture(FixtureBatch.Entry entry)
        {
            if (entry.SpaceLimitMiB < 0 || entry.SpaceLimitMiB > long.MaxValue / (1024 * 1024))
                throw new InvalidDataException("Invalid relocation space limit.");
            var target = new PublicBuildBinding(entry.App, entry.Build, entry.Depots);
            if (target.App != app || !string.Equals(entry.Original, digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Relocation target identity differs.");
            var targetPath = Path.Combine(workspace, "target.json");
            var targetBytes = JsonSerializer.SerializeToUtf8Bytes(new { App = app, Build = target.Build, Original = digest, Depots = target.DepotIds().Select(id => new { Id = id, Manifest = target.ManifestFor(id) }).ToArray() });
            if (Exists(targetPath))
            {
                if (!HandoffCommit.ReadProtected(targetPath).AsSpan().SequenceEqual(targetBytes))
                    throw new InvalidDataException("Relocation target changed.");
            }
            else Create(targetPath, targetBytes);
            if (!Exists(readyPath))
            {
                Park();
                var internalAcf = Path.Combine(parked, ".DepotDownloader", $"appmanifest_{app}.acf");
                if (!Exists(internalAcf + "." + digest + ".bak"))
                    await Worker(parked, entry, false).ConfigureAwait(false);
                RequirePrepared(parked, target);
                Restore();
            }
            else if (Locate() == parked)
            {
                RequirePrepared(parked, target);
                Restore();
            }
            RequirePrepared(source, target);
            await Worker(source, entry, true).ConfigureAwait(false);
            Console.WriteLine("LIBRARY_RELOCATION_RUN_PASS payloadCopies=0");
        }
        public void Dispose() => held.Dispose();
    }
}

// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DepotDownloader
{
    // Integration harness for the sequential scheduler, not a live update backend.
    internal static class FixtureBatch
    {
        internal record Entry(string Library, uint App, uint Build, string Original, Dictionary<uint, ulong> Depots);
        internal static PublicBuildBinding ReadTarget(string json)
        {
            var entry = JsonSerializer.Deserialize<Entry>(json);
            if (entry == null || entry.Depots == null) throw new InvalidDataException("Missing fixture target.");
            return new PublicBuildBinding(entry.App, entry.Build, entry.Depots);
        }
        internal static async Task<int> Run(string request)
        {
            var entries = JsonSerializer.Deserialize<Entry[]>(HandoffCommit.ReadProtected(request));
            if (entries == null || entries.Length == 0 || entries.Length > 16 || entries.Any(e => e == null || e.Depots == null))
                throw new InvalidDataException("Invalid fixture batch.");
            var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var paths = new HashSet<string>(comparer);
            var byApp = new Dictionary<uint, Entry>();
            var jobs = new List<UpdateBatch.Job>();
            foreach (var e in entries)
            {
                var lib = LibraryDelivery.RequireFixture(e.Library, e.App, e.Original);
                if (!string.Equals(Path.GetDirectoryName(lib), temp, comparison) || !Path.GetFileName(lib).StartsWith("SteamPatch-library-delivery-", StringComparison.Ordinal) ||
                    !paths.Add(lib) || !byApp.TryAdd(e.App, e with { Library = lib }))
                    throw new InvalidDataException("Ambiguous or non-temporary fixture batch.");
                LibraryDelivery.ValidateBeforeUpdate(lib, Path.Combine(lib, "common", "Fixture"), e.App, e.Original);
                jobs.Add(new(e.App, new PublicBuildBinding(e.App, e.Build, e.Depots)));
            }
            var results = await UpdateBatch.RunAsync(jobs, async (job, token) =>
            {
                var e = byApp[job.AppId];
                var root = Path.Combine(e.Library, "common", "Fixture");
                var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Process path unavailable"))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = root,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true
                };
                if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
                foreach (string arg in new[]{"-app",e.App.ToString(),"-dir",root,"-lab-update-current",e.Original,
                    "-fixture-library-delivery",e.Library,"-fixture-expected-target",JsonSerializer.Serialize(e),"-depot"})
                    start.ArgumentList.Add(arg);
                foreach (uint id in job.Target.DepotIds()) start.ArgumentList.Add(id.ToString());
                Console.WriteLine("FIXTURE_BATCH_START " + e.App);
                using var child = Process.Start(start) ?? throw new IOException("Fixture child failed.");
                child.StandardInput.Close();
                // Retain only non-sensitive outcome markers; this fixture uses anonymous access.
                bool delivered = false;
                async Task Pump(StreamReader reader, bool output)
                {
                    while (await reader.ReadLineAsync().ConfigureAwait(false) is string line)
                    {
                        if (output && (line.StartsWith("LIBRARY_DELIVERY_FIXTURE_PASS ", StringComparison.Ordinal) || line == "LIBRARY_DELIVERY_ALREADY_COMMITTED"))
                            delivered = true;
                    }
                }
                await Task.WhenAll(Pump(child.StandardOutput, true), Pump(child.StandardError, false), child.WaitForExitAsync()).ConfigureAwait(false);
                if (child.ExitCode != 0 || !delivered) return UpdateBatch.Outcome.RecoveryRequired;
                LibraryDelivery.DeliverFixture(e.Library, e.App, e.Original);
                Console.WriteLine("FIXTURE_BATCH_VERIFIED " + e.App);
                return UpdateBatch.Outcome.Verified;
            }, CancellationToken.None).ConfigureAwait(false);
            Console.WriteLine("FIXTURE_BATCH_RESULT " + JsonSerializer.Serialize(results.Select(r => new { r.AppId, Status = r.Status.ToString() })));
            return results.Length == jobs.Count && results.All(r => r.Status == UpdateBatch.Outcome.Verified) ? 0 : 1;
        }
    }
}

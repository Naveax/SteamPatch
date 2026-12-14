// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DepotDownloader
{
    // Integration harness for the sequential scheduler, not a live update backend.
    internal static class FixtureBatch
    {
        internal record Entry(string Library, uint App, uint Build, string Original, Dictionary<uint, ulong> Depots, long? SpaceLimitMiB = null);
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
                if (e.SpaceLimitMiB < 0 || e.SpaceLimitMiB > long.MaxValue / (1024 * 1024))
                    throw new InvalidDataException("Invalid batch space limit.");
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
                    start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "SteamPatch.dll"));
                foreach (string arg in new[]{"-app",e.App.ToString(),"-dir",root,"-lab-update-current",e.Original,
                    "-fixture-library-delivery",e.Library,"-fixture-expected-target",JsonSerializer.Serialize(e),"-depot"})
                    start.ArgumentList.Add(arg);
                foreach (uint id in job.Target.DepotIds()) start.ArgumentList.Add(id.ToString());
                if (e.SpaceLimitMiB.HasValue)
                {
                    start.ArgumentList.Add("-space-limit-mib");
                    start.ArgumentList.Add(e.SpaceLimitMiB.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                Console.WriteLine("FIXTURE_BATCH_START " + e.App);
                using var child = Process.Start(start) ?? throw new IOException("Fixture child failed.");
                child.StandardInput.Close();
                // Retain only non-sensitive outcome markers; this fixture uses anonymous access.
                bool delivered = false;
                string spaceEvidence = null;
                bool resumed = false;
                async Task Pump(StreamReader reader, bool output)
                {
                    while (await reader.ReadLineAsync().ConfigureAwait(false) is string line)
                    {
                        if (output && (line.StartsWith("LIBRARY_DELIVERY_FIXTURE_PASS ", StringComparison.Ordinal) || line == "LIBRARY_DELIVERY_ALREADY_COMMITTED"))
                            delivered = true;
                        if (output && line.StartsWith("STEAMPATCH_SPACE ", StringComparison.Ordinal))
                            spaceEvidence = line["STEAMPATCH_SPACE ".Length..];
                        if (output && line == "LIBRARY_DELIVERY_RESUME_PASS payloadDownloads=0")
                            resumed = true;
                    }
                }
                await Task.WhenAll(Pump(child.StandardOutput, true), Pump(child.StandardError, false), child.WaitForExitAsync()).ConfigureAwait(false);
                if (spaceEvidence != null)
                {
                    using var doc = JsonDocument.Parse(spaceEvidence);
                    var v = doc.RootElement;
                    var free = v.GetProperty("EffectiveFreeBytes").GetInt64();
                    var growth = v.GetProperty("AllocationGrowthBytes").GetInt64();
                    var fits = v.GetProperty("Fits").GetBoolean();
                    if (free < 0 || growth < 0 || (e.SpaceLimitMiB.HasValue && free > checked(e.SpaceLimitMiB.Value * 1024 * 1024)) ||
                       fits != DiskBudget.Fits(free, growth))
                        throw new InvalidDataException("Worker space evidence differs.");
                    Console.WriteLine("FIXTURE_BATCH_SPACE " + JsonSerializer.Serialize(new { App = e.App, EffectiveFreeBytes = free, AllocationGrowthBytes = growth, Fits = fits }));
                    if (!fits) return UpdateBatch.Outcome.RecoveryRequired;
                }
                if (child.ExitCode != 0 || !delivered || (e.SpaceLimitMiB.HasValue && spaceEvidence == null && !resumed))
                    return UpdateBatch.Outcome.RecoveryRequired;
                LibraryDelivery.DeliverFixture(e.Library, e.App, e.Original);
                Console.WriteLine("FIXTURE_BATCH_VERIFIED " + e.App);
                return UpdateBatch.Outcome.Verified;
            }, CancellationToken.None).ConfigureAwait(false);
            Console.WriteLine("FIXTURE_BATCH_RESULT " + JsonSerializer.Serialize(results.Select(r => new { r.AppId, Status = r.Status.ToString() })));
            return results.Length == jobs.Count && results.All(r => r.Status == UpdateBatch.Outcome.Verified) ? 0 : 1;
        }
    }
}

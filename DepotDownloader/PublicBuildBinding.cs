// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
namespace DepotDownloader
{
    internal sealed class PublicBuildBinding
    {
        internal uint App { get; }
        internal uint Build { get; }
        readonly Dictionary<uint, ulong> depots;
        internal PublicBuildBinding(uint app, uint build, IEnumerable<KeyValuePair<uint, ulong>> manifests)
        {
            if (app == 0 || build == 0) throw new InvalidDataException("Public build unavailable.");
            App = app; Build = build; depots = new();
            foreach (var pair in manifests)
                if (pair.Key == 0 || pair.Value == 0 || pair.Value == ulong.MaxValue || !depots.TryAdd(pair.Key, pair.Value))
                    throw new InvalidDataException("Invalid or ambiguous public depot binding.");
            if (depots.Count == 0) throw new InvalidDataException("Empty public depot binding.");
        }
        internal void RequireSame(PublicBuildBinding current)
        {
            if (current == null || App != current.App || Build != current.Build)
                throw new InvalidDataException("Public build changed; no handoff.");
            RequireManifests(current.depots);
        }
        internal void RequireManifests(IReadOnlyDictionary<uint, ulong> actual)
        {
            if (actual == null || actual.Count != depots.Count || depots.Any(p => !actual.TryGetValue(p.Key, out var gid) || gid != p.Value))
                throw new InvalidDataException("Public depot set or manifest changed; no handoff.");
        }
        internal uint[] DepotIds() => depots.Keys.Order().ToArray();
        internal ulong ManifestFor(uint id) => depots[id];
    }
    internal static class DesktopUpdateStatus
    {
        internal static string Classify(ulong installedBuild, IReadOnlyDictionary<uint, ulong> installed, PublicBuildBinding target, bool localPending)
        {
            if (installedBuild == 0 || installed == null || target == null || installed.Count == 0 ||
                installed.Count != target.DepotIds().Length || target.DepotIds().Any(id => !installed.ContainsKey(id)))
                return "unknown";
            if (installedBuild != target.Build || installed.Any(d => target.ManifestFor(d.Key) != d.Value)) return "available";
            return localPending ? "local-pending" : "current";
        }
    }
    internal static class ManifestComparison
    {
        internal record Result(string ManifestId, string InstalledManifestId, string ResolvedBranch, string BranchBuild, bool ExplicitManifest, string Status);
        internal static Result Describe(ulong target, ulong? installed, string branch, uint build, bool explicitManifest)
        {
            string S(ulong n) => n.ToString(CultureInfo.InvariantCulture);
            return new(S(target), installed.HasValue ? S(installed.Value) : null, branch,
                build == 0 ? null : S(build), explicitManifest,
                !installed.HasValue ? "unknown" : installed.Value == target ? "same" : "different");
        }
    }
}

// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SteamKit2;

namespace DepotDownloader
{
    internal static class InstalledPlanBinding
    {
        internal static void Validate(byte[] original, SteamLibrary.InstalledGame game)
        {
            var state = new KeyValue();
            using var input = new MemoryStream(original, false);
            if (!state.ReadAsText(input) || state.Name != "AppState" ||
                state.Children.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
                !uint.TryParse(state["appid"].Value, out var app) || app != game.AppId ||
                !ulong.TryParse(state["buildid"].Value, out var build) || build == 0 || build != game.BuildId ||
                !string.Equals(state["installdir"].Value, Path.GetFileName(game.Directory), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("Installed plan source identity differs.");
            var depots = new Dictionary<uint, ulong>();
            foreach (var e in state["InstalledDepots"].Children)
            {
                if (e.Children.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
                    !uint.TryParse(e.Name, out var id) || id == 0 || !ulong.TryParse(e["manifest"].Value, out var gid) || gid == 0 || gid == ulong.MaxValue || !depots.TryAdd(id, gid))
                    throw new InvalidDataException("Invalid installed plan depot.");
            }
            if (depots.Count == 0 || depots.Count != game.Depots.Count || depots.Any(d => !game.Depots.TryGetValue(d.Key, out var gid) || gid != d.Value))
                throw new InvalidDataException("Installed plan source depot set differs.");
            if (!string.IsNullOrEmpty(state["UserConfig"]["BetaKey"].Value) && state["UserConfig"]["BetaKey"].Value != "public")
                throw new InvalidDataException("Only the public branch is supported.");
        }
        internal static void Recheck(string path, byte[] original)
        {
            if (original == null || !HandoffCommit.ReadProtected(path).AsSpan().SequenceEqual(original))
                throw new InvalidDataException("Installed Steam metadata changed during planning.");
        }
    }
}

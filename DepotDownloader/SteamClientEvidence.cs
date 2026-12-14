// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DepotDownloader
{
    // Steam's own content log is independent of our ACF writer. A completed
    // target event is necessary for this acceptance path; old log lines and
    // a successful process launch alone cannot satisfy it.
    internal static partial class SteamClientEvidence
    {
        internal record Cursor(long Offset, string FileIdentity, int AnchorLength, string AnchorSHA256);
        internal enum Observation { Pending, Completed, Failed, Unknown }
        const int MaximumTail = 8 * 1024 * 1024;
        [GeneratedRegex(@"^\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\] AppID (?<app>\d+) (?<event>.*)$", RegexOptions.CultureInvariant)]
        private static partial Regex EventPattern();
        [GeneratedRegex(@"^finished update, (?<count>\d+) mounted depots \(BuildID (?<build>\d+)\) : (?<depots>.*)$", RegexOptions.CultureInvariant)]
        private static partial Regex FinishedPattern();
        [GeneratedRegex(@"^(?<id>\d+) \((?<manifest>\d+)\)$", RegexOptions.CultureInvariant)]
        private static partial Regex DepotPattern();

        static FileStream Open(string path)
        {
            LowSpacePatch.GuardMetadata(path);
            var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            try { LowSpacePatch.RequireSingleLink(stream); return stream; } catch { stream.Dispose(); throw; }
        }
        static string Anchor(FileStream stream, long offset, int count)
        {
            stream.Position = offset - count;
            var bytes = new byte[count]; stream.ReadExactly(bytes);
            return Convert.ToHexString(SHA256.HashData(bytes));
        }
        internal static Cursor Capture(string path)
        {
            using var stream = Open(path);
            long offset = stream.Length;
            if (offset > 0)
            {
                stream.Position = offset - 1;
                if (stream.ReadByte() != 10) throw new InvalidDataException("Steam log has an incomplete final record.");
            }
            int n = (int)Math.Min(4096, offset);
            return new(offset, LowSpacePatch.HandleIdentity(stream), n, Anchor(stream, offset, n));
        }
        internal static Observation Observe(string path, Cursor cursor, PublicBuildBinding target)
        {
            using var stream = Open(path);
            long end = stream.Length;
            if (cursor == null || cursor.Offset < 0 || cursor.AnchorLength != Math.Min(4096, cursor.Offset) ||
                cursor.Offset > end || end - cursor.Offset > MaximumTail || LowSpacePatch.HandleIdentity(stream) != cursor.FileIdentity ||
                !string.Equals(Anchor(stream, cursor.Offset, cursor.AnchorLength), cursor.AnchorSHA256, StringComparison.Ordinal))
                return Observation.Unknown;
            var bytes = new byte[(int)(end - cursor.Offset)];
            stream.Position = cursor.Offset; stream.ReadExactly(bytes);
            int last = Array.LastIndexOf(bytes, (byte)10);
            if (last < 0 || last != bytes.Length - 1) return Observation.Pending;
            // Recheck original boundary even if the writer rotated or rewrote the log mid-read.
            using var current = Open(path);
            if (LowSpacePatch.HandleIdentity(current) != cursor.FileIdentity || current.Length != end || stream.Length != end ||
                Anchor(stream, cursor.Offset, cursor.AnchorLength) != cursor.AnchorSHA256 ||
                Anchor(current, cursor.Offset, cursor.AnchorLength) != cursor.AnchorSHA256) return Observation.Unknown;
            return Parse(Encoding.UTF8.GetString(bytes, 0, last + 1).Split('\n'), target);
        }
        internal static Observation InspectHistory(string path, PublicBuildBinding target)
        {
            using var stream = Open(path);
            long offset = Math.Max(0, stream.Length - MaximumTail);
            stream.Position = offset;
            byte[] bytes = new byte[(int)(stream.Length - offset)];
            stream.ReadExactly(bytes);
            int start = offset == 0 ? 0 : Array.IndexOf(bytes, (byte)10) + 1;
            int end = Array.LastIndexOf(bytes, (byte)10);
            if (end < start) return Observation.Pending;
            return Parse(Encoding.UTF8.GetString(bytes, start, end - start + 1).Split('\n'), target);
        }

        internal static Observation Parse(IEnumerable<string> lines, PublicBuildBinding target)
        {
            bool finished = false, installed = false;
            Observation result = Observation.Pending;
            foreach (string raw in lines)
            {
                var m = EventPattern().Match(raw.TrimEnd('\r'));
                if (!m.Success || !uint.TryParse(m.Groups["app"].Value, out var app) || app != target.App) continue;
                string evt = m.Groups["event"].Value.Trim();
                if (evt.StartsWith("update canceled", StringComparison.Ordinal) || evt.StartsWith("update cancelled", StringComparison.Ordinal) ||
                    evt.StartsWith("update failed", StringComparison.Ordinal))
                { finished = false; installed = false; result = Observation.Failed; continue; }
                if (evt.StartsWith("update started", StringComparison.Ordinal) || evt.StartsWith("scheduler update :", StringComparison.Ordinal))
                { finished = false; installed = false; result = Observation.Pending; continue; }
                if (evt.StartsWith("finished update,", StringComparison.Ordinal))
                {
                    finished = false; installed = false; result = Observation.Unknown;
                    var f = FinishedPattern().Match(evt);
                    if (!f.Success || !uint.TryParse(f.Groups["build"].Value, out var build) || build != target.Build ||
                        !int.TryParse(f.Groups["count"].Value, out var count)) continue;
                    var depots = new Dictionary<uint, ulong>();
                    bool valid = true;
                    foreach (string piece in f.Groups["depots"].Value.Trim().TrimEnd(',').Split(','))
                    {
                        var dm = DepotPattern().Match(piece.Trim());
                        if (!dm.Success || !uint.TryParse(dm.Groups["id"].Value, out var id) || !ulong.TryParse(dm.Groups["manifest"].Value, out var gid) || !depots.TryAdd(id, gid))
                        { valid = false; break; }
                    }
                    if (!valid || count != depots.Count) continue;
                    try { target.RequireManifests(depots); } catch (InvalidDataException) { continue; }
                    finished = true; result = Observation.Pending; continue;
                }
                if (evt.StartsWith("state changed :", StringComparison.Ordinal))
                {
                    installed = finished && evt == "state changed : Fully Installed,";
                    if (result == Observation.Completed && !installed) result = Observation.Unknown;
                    continue;
                }
                if (evt.StartsWith("scheduler finished :", StringComparison.Ordinal))
                {
                    if (!evt.Contains("(result No Error, state ", StringComparison.Ordinal))
                    { finished = false; installed = false; result = Observation.Failed; }
                    else if (finished && installed) result = Observation.Completed;
                }
            }
            return result;
        }
    }
}

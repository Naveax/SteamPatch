// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Collections.Generic;
using System.IO;

namespace DepotDownloader
{
    internal static class LiveUseProbe
    {
        internal record Result(int Files, int Directories, long Bytes);
        // Sequential exclusive read probes, not a persistent lock on every game file.
        internal static Result Inspect(string root, Action checkpoint, int maxEntries = 250000)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Exclusive Windows file-use probe required.");
            if (maxEntries < 1 || maxEntries > 250000) throw new ArgumentOutOfRangeException(nameof(maxEntries));
            root = Path.GetFullPath(root);
            LowSpacePatch.GuardMetadata(root);
            var pending = new Stack<string>(); pending.Push(root);
            int files = 0, dirs = 0, entries = 0; long bytes = 0;
            checkpoint();
            while (pending.Count != 0)
            {
                string directory = pending.Pop();
                LowSpacePatch.GuardMetadata(directory);
                dirs++;
                foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++entries > maxEntries) throw new InvalidDataException("File-use probe entry limit exceeded.");
                    if (entries % 128 == 0) checkpoint();
                    LowSpacePatch.GuardPath(root, Path.GetRelativePath(root, entry));
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Reparse entry in installation.");
                    if ((attributes & FileAttributes.Directory) != 0) { pending.Push(entry); continue; }
                    using var file = File.Open(entry, FileMode.Open, FileAccess.Read, FileShare.None);
                    LowSpacePatch.RequireSingleLink(file);
                    bytes = checked(bytes + file.Length); files++;
                }
            }
            checkpoint();
            return new Result(files, dirs, bytes);
        }
    }
}

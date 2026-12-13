// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DepotDownloader
{
    internal static class DiskBudget
    {
        internal const long Reserve = 64L * 1024 * 1024;
        internal record Volume(long FreeBytes, long AllocationUnit);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetDiskFreeSpaceExW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool FreeWin(string path, out ulong free, out ulong total, out ulong totalFree);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetDiskFreeSpaceW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool UnitWin(string path, out uint sectors, out uint bytes, out uint free, out uint total);
        [StructLayout(LayoutKind.Sequential)]
        struct StandardInfo
        {
            public long AllocationSize, EndOfFile;
            public uint NumberOfLinks;
            public byte DeletePending, Directory;
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int type, out StandardInfo info, uint size);
        [StructLayout(LayoutKind.Explicit, Size = 256)]
        struct Statx
        {
            [FieldOffset(0)] public uint Mask;
            [FieldOffset(48)] public ulong Blocks;
        }
        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        static extern int StatxLinux(int fd, string path, int flags, uint mask, out Statx data);
        [DllImport("libc", EntryPoint = "statvfs", SetLastError = true)]
        static extern int StatVfs(string path, IntPtr buffer);

        internal static Volume Query(string root)
        {
            root = Path.GetFullPath(root);
            LowSpacePatch.GuardMetadata(root);
            if (OperatingSystem.IsWindows())
            {
                if (!FreeWin(root, out ulong free, out _, out _) ||
                    !UnitWin(Path.GetPathRoot(root), out uint sectors, out uint bytes, out _, out _))
                    throw new IOException("Volume allocation information unavailable.");
                return Validate(checked((long)free), checked((long)sectors * bytes));
            }
            if (OperatingSystem.IsLinux() && IntPtr.Size == 8)
            {
                // Linux 64-bit statvfs ABI: unsigned long bsize, frsize, blocks, bfree, bavail.
                IntPtr buffer = Marshal.AllocHGlobal(256);
                try
                {
                    if (StatVfs(root, buffer) != 0) throw new IOException("Volume allocation information unavailable.");
                    long unit = Marshal.ReadInt64(buffer, 8), available = Marshal.ReadInt64(buffer, 32);
                    return Validate(checked(unit * available), unit);
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            throw new PlatformNotSupportedException("Allocation query requires Windows or 64-bit Linux.");
        }
        static Volume Validate(long free, long unit)
        {
            if (free < 0 || unit <= 0 || unit > 16 * 1024 * 1024) throw new InvalidDataException("Invalid volume allocation information.");
            return new(free, unit);
        }
        internal static long? Allocated(FileStream f)
        {
            if (OperatingSystem.IsWindows())
            {
                if (GetFileInformationByHandleEx(f.SafeFileHandle, 1, out var info, (uint)Marshal.SizeOf<StandardInfo>()) && info.AllocationSize >= 0)
                    return info.AllocationSize;
                return null;
            }
            if (OperatingSystem.IsLinux() && StatxLinux(f.SafeFileHandle.DangerousGetHandle().ToInt32(), "", 0x1000, 0x400, out var stat) == 0 && (stat.Mask & 0x400) != 0)
                return checked((long)stat.Blocks * 512);
            return null;
        }
        internal static long Round(long size, long unit)
        {
            if (size < 0 || unit <= 0) throw new InvalidDataException("Invalid allocation length.");
            long rem = size % unit;
            return rem == 0 ? size : checked(size + (unit - rem));
        }
        internal static long Growth(long existing, long target, long? allocated, bool special, long unit)
        {
            if (existing < 0 || target < 0 || allocated < 0) throw new InvalidDataException("Invalid file allocation.");
            long desired = Round(target, unit);
            if (special || allocated == null || (existing >= unit && allocated.Value < existing)) return desired;
            long credit = Math.Min(Round(existing, unit), allocated.Value);
            // Only whole allocation units are credited.
            credit -= credit % unit;
            return Math.Max(0, desired - credit);
        }
        internal static long EffectiveFree(long actual, long? cap)
        {
            if (actual < 0 || cap < 0) throw new InvalidDataException("Invalid free-space limit.");
            return cap.HasValue ? Math.Min(actual, cap.Value) : actual;
        }
        internal static bool Fits(long free, long growth)
        {
            if (free < 0 || growth < 0) throw new InvalidDataException("Invalid space estimate.");
            return free >= Reserve && growth <= free - Reserve;
        }
    }
}

// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Security.Cryptography;
using System.Text;

namespace DepotDownloader
{
    internal static class CredentialProtection
    {
        static readonly byte[] Context = Encoding.UTF8.GetBytes("SteamPatch/account/v1");

        internal static byte[] Protect(byte[] value)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Persistent sessions require Windows DPAPI.");
            return ProtectedData.Protect(value, Context, DataProtectionScope.CurrentUser);
        }

        internal static byte[] Unprotect(byte[] value)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Persistent sessions require Windows DPAPI.");
            return ProtectedData.Unprotect(value, Context, DataProtectionScope.CurrentUser);
        }
    }
}

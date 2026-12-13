// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
#if STEAMPATCH_DESKTOP
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace DepotDownloader
{
    internal static class DesktopSession
    {
        internal record Session(string Account, string Token);
        static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SteamPatch", "Account");
        static string Store => Path.Combine(Root, "session-v1.dpapi");
        internal static bool Exists => File.Exists(Store);
        internal static FileStream Lock()
        {
            LowSpacePatch.GuardMetadata(Root);
            Directory.CreateDirectory(Root);
            string path = Path.Combine(Root, "session.lock");
            LowSpacePatch.GuardMetadata(path);
            var f = File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try { LowSpacePatch.RequireSingleLink(f); return f; } catch { f.Dispose(); throw; }
        }
        static Session Read(string path)
        {
            var cipher = HandoffCommit.ReadProtected(path);
            if (cipher.Length > 65536) throw new InvalidDataException("Session size invalid.");
            var plain = CredentialProtection.Unprotect(cipher);
            try
            {
                var value = JsonSerializer.Deserialize<Session>(plain);
                if (value == null || string.IsNullOrWhiteSpace(value.Account) || string.IsNullOrWhiteSpace(value.Token) ||
                   value.Account.Length > 256 || value.Token.Length > 32000) throw new InvalidDataException("Session invalid.");
                return value;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        static void Save(string path, Session session)
        {
            LowSpacePatch.GuardMetadata(path);
            var plain = JsonSerializer.SerializeToUtf8Bytes(session);
            byte[] cipher;
            try { cipher = CredentialProtection.Protect(plain); } finally { CryptographicOperations.ZeroMemory(plain); }
            if (cipher.Length > 65536) throw new InvalidDataException("Session size invalid.");
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var f = File.Open(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { f.Write(cipher); f.Flush(true); }
                LowSpacePatch.GuardMetadata(path);
                File.Move(tmp, path, true);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
        internal static void Forget()
        {
            LowSpacePatch.GuardMetadata(Store);
            if (File.Exists(Store)) File.Delete(Store);
        }
        internal static bool Connect(bool allowQr)
        {
            // Caller holds the account lock. Never put account names or tokens on the child command line.
            ContentDownloader.Config.RememberPassword = true;
            string account = null;
            if (Exists)
            {
                try
                {
                    var saved = Read(Store);
                    account = saved.Account;
                    AccountSettingsStore.Instance.LoginTokens[account] = saved.Token;
                }
                catch (Exception e) when (e is IOException or InvalidDataException or CryptographicException or JsonException)
                {
                    Console.WriteLine("STEAMPATCH_UI_RELOGIN_REQUIRED");
                    return false;
                }
            }
            if (account == null && !allowQr)
            {
                Console.WriteLine("STEAMPATCH_UI_RELOGIN_REQUIRED");
                return false;
            }
            ContentDownloader.Config.UseQrCode = account == null;
            if (!ContentDownloader.InitializeSteam3(account, null))
            {
                if (account != null && !AccountSettingsStore.Instance.LoginTokens.ContainsKey(account))
                {
                    Forget();
                    Console.WriteLine("STEAMPATCH_UI_RELOGIN_REQUIRED");
                }
                return false;
            }
            var tokens = AccountSettingsStore.Instance.LoginTokens;
            if (tokens.Count != 1) throw new InvalidDataException("Unexpected saved account set.");
            var pair = tokens.Single();
            Save(Store, new Session(pair.Key, pair.Value));
            Console.WriteLine("STEAMPATCH_UI_AUTH_OK");
            return true;
        }
        internal static int SelfTest()
        {
            string root = Path.Combine(Path.GetTempPath(), "SteamPatch-session-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                string file = Path.Combine(root, "session.dpapi");
                var a = new Session("fixture-user", "synthetic-token-first");
                Save(file, a);
                if (Read(file) != a || System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains(a.Token)) return 1;
                var b = a with { Token = "synthetic-token-second" };
                Save(file, b);
                if (Read(file) != b || Directory.GetFiles(root).Length != 1) return 1;
                byte[] bad = File.ReadAllBytes(file); bad[bad.Length / 2] ^= 1; File.WriteAllBytes(file, bad);
                try { Read(file); return 1; } catch (CryptographicException) { }
                Console.WriteLine("DESKTOP_SESSION_DPAPI_ATOMIC_TAMPER_PASS");
                return 0;
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
#endif

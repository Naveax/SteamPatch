// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.IO.IsolatedStorage;
using System.Security.Cryptography;
using ProtoBuf;

namespace DepotDownloader
{
    [ProtoContract]
    public class AccountSettingsStore
    {
        // Member 1 was a Dictionary<string, byte[]> for SentryData.

        [ProtoMember(2, IsRequired = false)]
        public ConcurrentDictionary<string, int> ContentServerPenalty { get; private set; }

        // Member 3 was a Dictionary<string, string> for LoginKeys.

        [ProtoMember(4, IsRequired = false)]
        public Dictionary<string, string> LoginTokens { get; private set; }

        [ProtoMember(5, IsRequired = false)]
        public Dictionary<string, string> GuardData { get; private set; }

        string FileName;
        bool Persist;

        AccountSettingsStore()
        {
            ContentServerPenalty = new ConcurrentDictionary<string, int>();
            LoginTokens = new(StringComparer.OrdinalIgnoreCase);
            GuardData = new(StringComparer.OrdinalIgnoreCase);
        }

        static bool Loaded
        {
            get { return Instance != null; }
        }

        public static AccountSettingsStore Instance;
        static readonly IsolatedStorageFile IsolatedStorage = IsolatedStorageFile.GetUserStoreForAssembly();

        public static void LoadFromFile(string filename, bool persist)
        {
            if (Loaded)
                throw new Exception("Config already loaded");

            if (persist && IsolatedStorage.FileExists(filename))
            {
                try
                {
                    using var fs = IsolatedStorage.OpenFile(filename, FileMode.Open, FileAccess.Read);
                    using var ciphertext = new MemoryStream();
                    fs.CopyTo(ciphertext);
                    var plaintext = CredentialProtection.Unprotect(ciphertext.ToArray());
                    try
                    {
                        using var input = new MemoryStream(plaintext);
                        using var ds = new DeflateStream(input, CompressionMode.Decompress);
                        Instance = ProtobufModel.Instance.Deserialize<AccountSettingsStore>(ds);
                    }
                    finally { CryptographicOperations.ZeroMemory(plaintext); }
                }
                catch (Exception ex) when (ex is IOException or CryptographicException)
                {
                    Console.WriteLine("Failed to load account settings: {0}", ex.Message);
                    Instance = new AccountSettingsStore();
                }
            }
            else
            {
                Instance = new AccountSettingsStore();
            }

            Instance.FileName = filename;
            Instance.Persist = persist;
        }

        public static void Save()
        {
            if (!Loaded)
                throw new Exception("Saved config before loading");

            if (!Instance.Persist) return;
            try
            {
                using var plaintext = new MemoryStream();
                using (var ds = new DeflateStream(plaintext, CompressionMode.Compress, leaveOpen: true))
                    ProtobufModel.Instance.Serialize(ds, Instance);
                var bytes = plaintext.ToArray();
                try
                {
                    var encrypted = CredentialProtection.Protect(bytes);
                    using var fs = IsolatedStorage.OpenFile(Instance.FileName, FileMode.Create, FileAccess.Write);
                    fs.Write(encrypted);
                    fs.Flush();
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bytes);
                    if (plaintext.TryGetBuffer(out var buffer)) CryptographicOperations.ZeroMemory(buffer.AsSpan());
                }
            }
            catch (Exception ex) when (ex is IOException or CryptographicException)
            {
                Console.WriteLine("Failed to save account settings: {0}", ex.Message);
            }
        }
    }
}

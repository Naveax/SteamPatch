// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using ProtoBuf;

namespace DepotDownloader
{
    [ProtoContract]
    public class DepotConfigStore
    {
        [ProtoMember(1)]
        public Dictionary<uint, ulong> InstalledManifestIDs { get; private set; }

        string FileName;

        DepotConfigStore()
        {
            InstalledManifestIDs = [];
        }

        static bool Loaded
        {
            get { return Instance != null; }
        }

        public static DepotConfigStore Instance;

        public static void LoadFromFile(string filename)
        {
            if (Loaded)
                throw new Exception("Config already loaded");

            if (File.Exists(filename))
            {
                using var fs = File.Open(filename, FileMode.Open);
                using var ds = new DeflateStream(fs, CompressionMode.Decompress);
                Instance = ProtobufModel.Instance.Deserialize<DepotConfigStore>(ds);
            }
            else
            {
                Instance = new DepotConfigStore();
            }

            Instance.FileName = filename;
        }

        public static void Save()
        {
            if (!Loaded)
                throw new Exception("Saved config before loading");

            if (ContentDownloader.Config.LowSpace)
            {
                var temp = Instance.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var stream = File.Open(temp, FileMode.CreateNew))
                    {
                        using (var compressed = new DeflateStream(stream, CompressionMode.Compress, leaveOpen: true))
                            ProtobufModel.Instance.Serialize(compressed, Instance);
                        stream.Flush(true);
                    }
                    File.Move(temp, Instance.FileName, overwrite: true);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
                return;
            }
            using var fs = File.Open(Instance.FileName, FileMode.Create);
            using var ds = new DeflateStream(fs, CompressionMode.Compress);
            ProtobufModel.Instance.Serialize(ds, Instance);
        }
    }
}

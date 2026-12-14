// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace DepotDownloader
{
    class DownloadConfig
    {
        public int CellID { get; set; }
        public bool DownloadAllPlatforms { get; set; }
        public bool DownloadAllArchs { get; set; }
        public bool DownloadAllLanguages { get; set; }
        public bool DownloadManifestOnly { get; set; }
        public string InstallDirectory { get; set; }

        public bool UsingFileList { get; set; }
        public HashSet<string> FilesToDownload { get; set; }
        public List<Regex> FilesToDownloadRegex { get; set; }

        public string BetaPassword { get; set; }

        public bool VerifyAll { get; set; }
        public bool LowSpace { get; set; }
        public bool PlanOnly { get; set; }
        public string CurrentHandoffDigest { get; set; }
        public bool UpdateCurrentLab { get; set; }
        public string DeliveryFixtureLibrary { get; set; }
        public bool DeliveryFixtureResume { get; set; }
        public PublicBuildBinding FixtureExpectedTarget { get; set; }
        public uint CurrentHandoffApp { get; set; }
        public PublicBuildBinding CurrentHandoffBinding { get; set; }
        public IReadOnlyDictionary<uint, ulong> PlanInstalledDepots { get; set; }
        public string PlanSourceDirectory { get; set; }
        public ulong PlanInstalledBuild { get; set; }
        public string PlanSourceAcf { get; set; }
        public byte[] PlanOriginalAcf { get; set; }
        public PublicBuildBinding PlanExpectedTarget { get; set; }
        public PublicBuildBinding PlanResolvedTarget { get; set; }
        public uint SteamSource { get; set; }

        public int MaxDownloads { get; set; }
        public int MemoryBudgetMiB { get; set; }
        public long? FreeSpaceCapBytes { get; set; }
        public TransferBudget.Plan TransferPlan { get; set; }

        public bool RememberPassword { get; set; }

        // A Steam LoginID to allow multiple concurrent connections
        public uint? LoginID { get; set; }

        public bool UseQrCode { get; set; }
        public bool SkipAppConfirmation { get; set; }
    }
}

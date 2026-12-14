// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;
using SteamKit2.CDN;

namespace DepotDownloader
{
    class ContentDownloaderException(string value) : Exception(value)
    {
    }

    static class ContentDownloader
    {
        public const uint INVALID_APP_ID = uint.MaxValue;
        public const uint INVALID_DEPOT_ID = uint.MaxValue;
        public const ulong INVALID_MANIFEST_ID = ulong.MaxValue;
        public const string DEFAULT_BRANCH = "public";

        public static DownloadConfig Config = new();

        private static Steam3Session steam3;
        private static CDNClientPool cdnPool;

        private const string DEFAULT_DOWNLOAD_DIR = "depots";
        private const string CONFIG_DIR = ".DepotDownloader";
        private static readonly string STAGING_DIR = Path.Combine(CONFIG_DIR, "staging");

        private static readonly FrozenSet<EWorkshopFileType> SupportedWorkshopFileTypes = FrozenSet.ToFrozenSet(new[]
        {
            EWorkshopFileType.Community,
            EWorkshopFileType.Art,
            EWorkshopFileType.Screenshot,
            EWorkshopFileType.Merch,
            EWorkshopFileType.IntegratedGuide,
            EWorkshopFileType.ControllerBinding,
        });

        private sealed class DepotDownloadInfo(
            uint depotid, uint appId, ulong manifestId, string branch,
            string installDir, byte[] depotKey, uint branchBuild, bool explicitManifest)
        {
            public uint DepotId { get; } = depotid;
            public uint AppId { get; } = appId;
            public ulong ManifestId { get; } = manifestId;
            public string Branch { get; } = branch;
            public string InstallDir { get; } = installDir;
            public byte[] DepotKey { get; } = depotKey;
            public uint BranchBuild { get; } = branchBuild;
            public bool ExplicitManifest { get; } = explicitManifest;
        }

        static bool CreateDirectories(uint depotId, uint depotVersion, out string installDir)
        {
            installDir = null;
            try
            {
                if (string.IsNullOrWhiteSpace(Config.InstallDirectory))
                {
                    Directory.CreateDirectory(DEFAULT_DOWNLOAD_DIR);

                    var depotPath = Path.Combine(DEFAULT_DOWNLOAD_DIR, depotId.ToString());
                    Directory.CreateDirectory(depotPath);

                    installDir = Path.Combine(depotPath, depotVersion.ToString());
                    Directory.CreateDirectory(installDir);

                    Directory.CreateDirectory(Path.Combine(installDir, CONFIG_DIR));
                    Directory.CreateDirectory(Path.Combine(installDir, STAGING_DIR));
                }
                else
                {
                    Directory.CreateDirectory(Config.InstallDirectory);

                    installDir = Config.InstallDirectory;

                    Directory.CreateDirectory(Path.Combine(installDir, CONFIG_DIR));
                    Directory.CreateDirectory(Path.Combine(installDir, STAGING_DIR));
                }
            }
            catch
            {
                return false;
            }

            return true;
        }

        static bool TestIsFileIncluded(string filename)
        {
            if (!Config.UsingFileList)
                return true;

            filename = filename.Replace('\\', '/');

            if (Config.FilesToDownload.Contains(filename))
            {
                return true;
            }

            foreach (var rgx in Config.FilesToDownloadRegex)
            {
                var m = rgx.Match(filename);

                if (m.Success)
                    return true;
            }

            return false;
        }

        static async Task<bool> AccountHasAccess(uint appId, uint depotId)
        {
            if (steam3 == null || steam3.steamUser.SteamID == null || (steam3.Licenses == null && steam3.steamUser.SteamID.AccountType != EAccountType.AnonUser))
                return false;

            IEnumerable<uint> licenseQuery;
            if (steam3.steamUser.SteamID.AccountType == EAccountType.AnonUser)
            {
                licenseQuery = [17906];
            }
            else
            {
                licenseQuery = steam3.Licenses.Select(x => x.PackageID).Distinct();
            }

            await steam3.RequestPackageInfo(licenseQuery);

            foreach (var license in licenseQuery)
            {
                if (steam3.PackageInfo.TryGetValue(license, out var package) && package != null)
                {
                    if (package.KeyValues["appids"].Children.Any(child => child.AsUnsignedInteger() == depotId))
                        return true;

                    if (package.KeyValues["depotids"].Children.Any(child => child.AsUnsignedInteger() == depotId))
                        return true;
                }
            }

            // Check if this app is free to download without a license
            var info = GetSteam3AppSection(appId, EAppInfoSection.Common);
            if (info != null && info["FreeToDownload"].AsBoolean())
                return true;

            return false;
        }

        internal static KeyValue GetSteam3AppSection(uint appId, EAppInfoSection section)
        {
            if (steam3 == null || steam3.AppInfo == null)
            {
                return null;
            }

            if (!steam3.AppInfo.TryGetValue(appId, out var app) || app == null)
            {
                return null;
            }

            var appinfo = app.KeyValues;
            var section_key = section switch
            {
                EAppInfoSection.Common => "common",
                EAppInfoSection.Extended => "extended",
                EAppInfoSection.Config => "config",
                EAppInfoSection.Depots => "depots",
                _ => throw new NotImplementedException(),
            };
            var section_kv = appinfo.Children.Where(c => c.Name == section_key).FirstOrDefault();
            return section_kv;
        }

        static uint GetSteam3AppBuildNumber(uint appId, string branch)
        {
            if (appId == INVALID_APP_ID)
                return 0;


            var depots = GetSteam3AppSection(appId, EAppInfoSection.Depots);
            var branches = depots["branches"];
            var node = branches[branch];

            if (node == KeyValue.Invalid)
                return 0;

            var buildid = node["buildid"];

            if (buildid == KeyValue.Invalid)
                return 0;

            return uint.Parse(buildid.Value);
        }

        static uint GetSteam3DepotProxyAppId(uint depotId, uint appId)
        {
            var depots = GetSteam3AppSection(appId, EAppInfoSection.Depots);
            var depotChild = depots[depotId.ToString()];

            if (depotChild == KeyValue.Invalid)
                return INVALID_APP_ID;

            if (depotChild["depotfromapp"] == KeyValue.Invalid)
                return INVALID_APP_ID;

            return depotChild["depotfromapp"].AsUnsignedInteger();
        }

        static async Task<ulong> GetSteam3DepotManifest(uint depotId, uint appId, string branch)
        {
            var depots = GetSteam3AppSection(appId, EAppInfoSection.Depots);
            var depotChild = depots[depotId.ToString()];

            if (depotChild == KeyValue.Invalid)
                return INVALID_MANIFEST_ID;

            // Shared depots can either provide manifests, or leave you relying on their parent app.
            // It seems that with the latter, "sharedinstall" will exist (and equals 2 in the one existance I know of).
            // Rather than relay on the unknown sharedinstall key, just look for manifests. Test cases: 111710, 346680.
            if (depotChild["manifests"] == KeyValue.Invalid && depotChild["depotfromapp"] != KeyValue.Invalid)
            {
                var otherAppId = depotChild["depotfromapp"].AsUnsignedInteger();
                if (otherAppId == appId)
                {
                    // This shouldn't ever happen, but ya never know with Valve. Don't infinite loop.
                    Console.WriteLine("App {0}, Depot {1} has depotfromapp of {2}!",
                        appId, depotId, otherAppId);
                    return INVALID_MANIFEST_ID;
                }

                await steam3.RequestAppInfo(otherAppId);

                return await GetSteam3DepotManifest(depotId, otherAppId, branch);
            }

            var manifests = depotChild["manifests"];

            if (manifests.Children.Count == 0)
                return INVALID_MANIFEST_ID;

            var node = manifests[branch]["gid"];

            // Non passworded branch, found the manifest
            if (node.Value != null)
                return ulong.Parse(node.Value);

            // If we requested public branch and it had no manifest, nothing to do
            if (string.Equals(branch, DEFAULT_BRANCH, StringComparison.OrdinalIgnoreCase))
                return INVALID_MANIFEST_ID;

            // Either the branch just doesn't exist, or it has a password
            if (string.IsNullOrEmpty(Config.BetaPassword))
            {
                Console.WriteLine($"Branch {branch} for depot {depotId} was not found, either it does not exist or it has a password.");
                return INVALID_MANIFEST_ID;
            }

            if (!steam3.AppBetaPasswords.ContainsKey(branch))
            {
                // Submit the password to Steam now to get encryption keys
                await steam3.CheckAppBetaPassword(appId, Config.BetaPassword);

                if (!steam3.AppBetaPasswords.ContainsKey(branch))
                {
                    Console.WriteLine($"Error: Password was invalid for branch {branch} (or the branch does not exist)");
                    return INVALID_MANIFEST_ID;
                }
            }

            // Got the password, request private depot section
            // TODO: We're probably repeating this request for every depot?
            var privateDepotSection = await steam3.GetPrivateBetaDepotSection(appId, branch);

            // Now repeat the same code to get the manifest gid from depot section
            depotChild = privateDepotSection[depotId.ToString()];

            if (depotChild == KeyValue.Invalid)
                return INVALID_MANIFEST_ID;

            manifests = depotChild["manifests"];

            if (manifests.Children.Count == 0)
                return INVALID_MANIFEST_ID;

            node = manifests[branch]["gid"];

            if (node.Value == null)
                return INVALID_MANIFEST_ID;

            return ulong.Parse(node.Value);
        }

        static string GetAppName(uint appId)
        {
            var info = GetSteam3AppSection(appId, EAppInfoSection.Common);
            if (info == null)
                return string.Empty;

            return info["name"].AsString();
        }

        public static bool InitializeSteam3(string username, string password)
        {
            string loginToken = null;

            if (username != null && Config.RememberPassword)
            {
                _ = AccountSettingsStore.Instance.LoginTokens.TryGetValue(username, out loginToken);
            }

            steam3 = new Steam3Session(
                new SteamUser.LogOnDetails
                {
                    Username = username,
                    Password = loginToken == null ? password : null,
                    ShouldRememberPassword = Config.RememberPassword,
                    AccessToken = loginToken,
                    LoginID = Config.LoginID ?? 0x534B32, // "SK2"
                }
            );

            if (!steam3.WaitForCredentials())
            {
                Console.WriteLine("Unable to get steam3 credentials.");
                return false;
            }

            Task.Run(steam3.TickCallbacks);

            return true;
        }

        public static void ShutdownSteam3()
        {
            if (steam3 == null)
                return;

            steam3.Disconnect();
        }
        private static async Task ProcessPublishedFileAsync(uint appId, ulong publishedFileId, List<ValueTuple<string, string>> fileUrls, List<ulong> contentFileIds)
        {
            var details = await steam3.GetPublishedFileDetails(appId, publishedFileId);
            var fileType = (EWorkshopFileType)details.file_type;

            if (fileType == EWorkshopFileType.Collection)
            {
                foreach (var child in details.children)
                {
                    await ProcessPublishedFileAsync(appId, child.publishedfileid, fileUrls, contentFileIds);
                }
            }
            else if (SupportedWorkshopFileTypes.Contains(fileType))
            {
                if (!string.IsNullOrEmpty(details?.file_url))
                {
                    fileUrls.Add((details.filename, details.file_url));
                }
                else if (details?.hcontent_file > 0)
                {
                    contentFileIds.Add(details.hcontent_file);
                }
                else
                {
                    Console.WriteLine("Unable to locate manifest ID for published file {0}", publishedFileId);
                }
            }
            else
            {
                Console.WriteLine("Published file {0} has unsupported file type {1}. Skipping file", publishedFileId, fileType);
            }
        }

        public static async Task DownloadPubfileAsync(uint appId, ulong publishedFileId)
        {
            List<ValueTuple<string, string>> fileUrls = new();
            List<ulong> contentFileIds = new();

            await ProcessPublishedFileAsync(appId, publishedFileId, fileUrls, contentFileIds);

            foreach (var item in fileUrls)
            {
                await DownloadWebFile(appId, item.Item1, item.Item2);
            }

            if (contentFileIds.Count > 0)
            {
                var depotManifestIds = contentFileIds.Select(id => (appId, id)).ToList();
                await DownloadAppAsync(appId, depotManifestIds, DEFAULT_BRANCH, null, null, null, false, true);
            }
        }

        public static async Task DownloadUGCAsync(uint appId, ulong ugcId)
        {
            SteamCloud.UGCDetailsCallback details = null;

            if (steam3.steamUser.SteamID.AccountType != EAccountType.AnonUser)
            {
                details = await steam3.GetUGCDetails(ugcId);
            }
            else
            {
                Console.WriteLine($"Unable to query UGC details for {ugcId} from an anonymous account");
            }

            if (!string.IsNullOrEmpty(details?.URL))
            {
                await DownloadWebFile(appId, details.FileName, details.URL);
            }
            else
            {
                await DownloadAppAsync(appId, [(appId, ugcId)], DEFAULT_BRANCH, null, null, null, false, true);
            }
        }

        private static async Task DownloadWebFile(uint appId, string fileName, string url)
        {
            if (!CreateDirectories(appId, 0, out var installDir))
            {
                Console.WriteLine("Error: Unable to create install directories!");
                return;
            }

            var stagingDir = Path.Combine(installDir, STAGING_DIR);
            var fileStagingPath = Path.Combine(stagingDir, fileName);
            var fileFinalPath = Path.Combine(installDir, fileName);

            Directory.CreateDirectory(Path.GetDirectoryName(fileFinalPath));
            Directory.CreateDirectory(Path.GetDirectoryName(fileStagingPath));

            using (var file = File.OpenWrite(fileStagingPath))
            using (var client = HttpClientFactory.CreateHttpClient())
            {
                Console.WriteLine("Downloading {0}", fileName);
                var responseStream = await client.GetStreamAsync(url);
                await responseStream.CopyToAsync(file);
            }

            if (File.Exists(fileFinalPath))
            {
                File.Delete(fileFinalPath);
            }

            File.Move(fileStagingPath, fileFinalPath);
        }

        public static async Task DownloadAppAsync(uint appId, List<(uint depotId, ulong manifestId)> depotManifestIds, string branch, string os, string arch, string language, bool lv, bool isUgc)
        {
            cdnPool = new CDNClientPool(steam3, appId);

            // Load our configuration data containing the depots currently installed
            var configPath = Config.InstallDirectory;
            if (string.IsNullOrWhiteSpace(configPath))
            {
                configPath = DEFAULT_DOWNLOAD_DIR;
            }

            Directory.CreateDirectory(Path.Combine(configPath, CONFIG_DIR));
            if (!Config.UpdateCurrentLab)
            {
                var meta = Path.Combine(configPath, CONFIG_DIR);
                CurrentUpdateReceipt.RequireAbsent(meta);
                LabOverlay.RequireAbsent(meta);
                if (HandoffWitness.IsPresent(meta)) throw new InvalidDataException("Pending handoff witness; recover it first.");
            }
            DepotConfigStore.LoadFromFile(Path.Combine(configPath, CONFIG_DIR, "depot.config"));

            await steam3?.RequestAppInfo(appId);

            if (!await AccountHasAccess(appId, appId))
            {
                if (!Config.PlanOnly && steam3.steamUser.SteamID.AccountType != EAccountType.AnonUser && await steam3.RequestFreeAppLicense(appId))
                {
                    Console.WriteLine("Obtained FreeOnDemand license for app {0}", appId);

                    // Fetch app info again in case we didn't get it fully without a license.
                    await steam3.RequestAppInfo(appId, true);
                }
                else
                {
                    var contentName = GetAppName(appId);
                    throw new ContentDownloaderException(string.Format("App {0} ({1}) is not available from this account.", appId, contentName));
                }
            }

            var hasSpecificDepots = depotManifestIds.Count > 0;
            var depotIdsFound = new List<uint>();
            var depotIdsExpected = depotManifestIds.Select(x => x.depotId).ToList();
            var depots = GetSteam3AppSection(appId, EAppInfoSection.Depots);

            if (isUgc)
            {
                var workshopDepot = depots["workshopdepot"].AsUnsignedInteger();
                if (workshopDepot != 0 && !depotIdsExpected.Contains(workshopDepot))
                {
                    depotIdsExpected.Add(workshopDepot);
                    depotManifestIds = depotManifestIds.Select(pair => (workshopDepot, pair.manifestId)).ToList();
                }

                depotIdsFound.AddRange(depotIdsExpected);
            }
            else
            {
                Console.WriteLine("Using app branch: '{0}'.", branch);

                if (depots != null)
                {
                    foreach (var depotSection in depots.Children)
                    {
                        var id = INVALID_DEPOT_ID;
                        if (depotSection.Children.Count == 0)
                            continue;

                        if (!uint.TryParse(depotSection.Name, out id))
                            continue;

                        if (hasSpecificDepots && !depotIdsExpected.Contains(id))
                            continue;

                        if (!hasSpecificDepots)
                        {
                            var depotConfig = depotSection["config"];
                            if (depotConfig != KeyValue.Invalid)
                            {
                                if (!Config.DownloadAllPlatforms &&
                                    depotConfig["oslist"] != KeyValue.Invalid &&
                                    !string.IsNullOrWhiteSpace(depotConfig["oslist"].Value))
                                {
                                    var oslist = depotConfig["oslist"].Value.Split(',');
                                    if (Array.IndexOf(oslist, os ?? Util.GetSteamOS()) == -1)
                                        continue;
                                }

                                if (!Config.DownloadAllArchs &&
                                    depotConfig["osarch"] != KeyValue.Invalid &&
                                    !string.IsNullOrWhiteSpace(depotConfig["osarch"].Value))
                                {
                                    var depotArch = depotConfig["osarch"].Value;
                                    if (depotArch != (arch ?? Util.GetSteamArch()))
                                        continue;
                                }

                                if (!Config.DownloadAllLanguages &&
                                    depotConfig["language"] != KeyValue.Invalid &&
                                    !string.IsNullOrWhiteSpace(depotConfig["language"].Value))
                                {
                                    var depotLang = depotConfig["language"].Value;
                                    if (depotLang != (language ?? "english"))
                                        continue;
                                }

                                if (!lv &&
                                    depotConfig["lowviolence"] != KeyValue.Invalid &&
                                    depotConfig["lowviolence"].AsBoolean())
                                    continue;
                            }
                        }

                        depotIdsFound.Add(id);

                        if (!hasSpecificDepots)
                            depotManifestIds.Add((id, INVALID_MANIFEST_ID));
                    }
                }

                if (depotManifestIds.Count == 0 && !hasSpecificDepots)
                {
                    throw new ContentDownloaderException(string.Format("Couldn't find any depots to download for app {0}", appId));
                }

                if (depotIdsFound.Count < depotIdsExpected.Count)
                {
                    var remainingDepotIds = depotIdsExpected.Except(depotIdsFound);
                    throw new ContentDownloaderException(string.Format("Depot {0} not listed for app {1}", string.Join(", ", remainingDepotIds), appId));
                }
            }

            if (Config.CurrentHandoffDigest != null)
            {
                Config.CurrentHandoffApp = appId;
                Config.CurrentHandoffBinding = await RefreshCurrentPublicBuild(appId, depotManifestIds.Select(d => d.depotId));
                Config.FixtureExpectedTarget?.RequireSame(Config.CurrentHandoffBinding);
                if (Config.UpdateCurrentLab)
                    CurrentUpdateReceipt.RequireCompatible(Path.Combine(configPath, CONFIG_DIR), Config.CurrentHandoffBinding, Config.CurrentHandoffDigest);
            }
            if (Config.PlanSourceDirectory != null)
            {
                Config.PlanResolvedTarget = await RefreshCurrentPublicBuild(appId, depotManifestIds.Select(d => d.depotId));
                Config.PlanExpectedTarget?.RequireSame(Config.PlanResolvedTarget);
            }
            var infos = new List<DepotDownloadInfo>();

            foreach (var (depotId, manifestId) in depotManifestIds)
            {
                var info = await GetDepotInfo(depotId, appId, manifestId, branch);
                if (info != null)
                {
                    infos.Add(info);
                }
                else if (Config.LowSpace && hasSpecificDepots)
                    throw new ContentDownloaderException("Explicit depot unavailable: " + depotId);
            }

            Console.WriteLine();

            try
            {
                if (Config.LowSpace && infos.Count == 0) throw new ContentDownloaderException("No accessible depots to plan or update.");
                if (Config.DeliveryFixtureResume)
                {
                    var binding = Config.CurrentHandoffBinding;
                    if (infos.Count != depotManifestIds.Count || infos.Any(d => d.AppId != appId || !string.Equals(d.Branch, DEFAULT_BRANCH, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("Incomplete resume depot access.");
                    binding.RequireManifests(infos.ToDictionary(d => d.DepotId, d => d.ManifestId));
                    LibraryDelivery.ResumeFixture(Config.DeliveryFixtureLibrary, Config.InstallDirectory, appId, Config.CurrentHandoffDigest, binding,
                        () => binding.RequireSame(RefreshCurrentPublicBuild(appId, binding.DepotIds()).GetAwaiter().GetResult()));
                    return;
                }
                await DownloadSteam3Async(infos).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("App {0} was not completely downloaded.", appId);
                throw;
            }
        }

#if STEAMPATCH_DESKTOP
        internal static async Task ScanDesktopUpdates()
        {
            // The logon callback may precede the license list. Never label that transient state as no entitlement.
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (steam3.Licenses == null && DateTime.UtcNow < deadline) await Task.Delay(100).ConfigureAwait(false);
            if (steam3.Licenses == null) throw new ContentDownloaderException("Steam account license list unavailable.");
            var games = SteamLibrary.Discover(SteamLibrary.DefaultRoot()).Where(g => Directory.Exists(g.Directory)).GroupBy(g => g.AppId).ToArray();
            Console.WriteLine("STEAMPATCH_UI_SCAN_BEGIN " + games.Length);
            foreach (var group in games)
            {
                var game = group.First();
                string status = "unknown";
                ulong build = 0;
                Dictionary<uint, ulong> targetDepots = null;
                try
                {
                    if (group.Count() == 1 && game.Depots.Count > 0 && game.Branch == DEFAULT_BRANCH)
                    {
                        var target = await RefreshCurrentPublicBuild(game.AppId, game.Depots.Keys);
                        if (await AccountHasAccess(game.AppId, game.AppId))
                        {
                            build = target.Build;
                            targetDepots = target.DepotIds().ToDictionary(id => id, id => target.ManifestFor(id));
                            status = DesktopUpdateStatus.Classify(game.BuildId, game.Depots, target, game.UpdateHint);
                            if (status == "current")
                            {
                                try { SteamInstalledReadback.Verify(SteamLibrary.DefaultRoot(), target); }
                                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { status = "unknown"; }
                            }
                        }
                    }
                }
                catch (Exception e) when (e is ContentDownloaderException or InvalidDataException or OperationCanceledException or IOException) { }
                Console.WriteLine("STEAMPATCH_UI_UPDATE " + System.Text.Json.JsonSerializer.Serialize(new { game.AppId, InstalledBuild = game.BuildId, TargetBuild = build, TargetDepots = targetDepots, Status = status, game.UpdateHint }));
            }
            Console.WriteLine("STEAMPATCH_UI_SCAN_COMPLETE " + games.Length);
        }
#endif
        static async Task<PublicBuildBinding> RefreshCurrentPublicBuild(uint appId, IEnumerable<uint> selected)
        {
            // Remove any stale response first. A failed/aborted request cannot reuse it.
            steam3.AppInfo.Remove(appId);
            await steam3.RequestAppInfo(appId, true);
            var depots = GetSteam3AppSection(appId, EAppInfoSection.Depots);
            if (depots == null) throw new ContentDownloaderException("Fresh public app metadata unavailable.");
            uint build = GetSteam3AppBuildNumber(appId, DEFAULT_BRANCH);
            var manifests = new List<KeyValuePair<uint, ulong>>();
            foreach (uint id in selected)
            {
                var depot = depots[id.ToString(System.Globalization.CultureInfo.InvariantCulture)];
                if (depot == KeyValue.Invalid || depot["depotfromapp"] != KeyValue.Invalid ||
                    !ulong.TryParse(depot["manifests"][DEFAULT_BRANCH]["gid"].Value, out ulong gid) || gid == 0 || gid == INVALID_MANIFEST_ID)
                    throw new ContentDownloaderException("Direct public manifest correspondence unavailable; no handoff.");
                manifests.Add(new(id, gid));
            }
            return new PublicBuildBinding(appId, build, manifests);
        }

        static async Task<DepotDownloadInfo> GetDepotInfo(uint depotId, uint appId, ulong manifestId, string branch)
        {
            if (steam3 != null && appId != INVALID_APP_ID)
            {
                await steam3.RequestAppInfo(appId);
            }

            if (!await AccountHasAccess(appId, depotId))
            {
                Console.WriteLine("Depot {0} is not available from this account.", depotId);

                return null;
            }

            bool explicitManifest = manifestId != INVALID_MANIFEST_ID;
            if (manifestId == INVALID_MANIFEST_ID)
            {
                manifestId = await GetSteam3DepotManifest(depotId, appId, branch);
                if (manifestId == INVALID_MANIFEST_ID && !string.Equals(branch, DEFAULT_BRANCH, StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("Warning: Depot {0} does not have branch named \"{1}\". Trying {2} branch.", depotId, branch, DEFAULT_BRANCH);
                    branch = DEFAULT_BRANCH;
                    manifestId = await GetSteam3DepotManifest(depotId, appId, branch);
                }

                if (manifestId == INVALID_MANIFEST_ID)
                {
                    Console.WriteLine("Depot {0} missing public subsection or manifest section.", depotId);
                    return null;
                }
            }

            await steam3.RequestDepotKey(depotId, appId);
            if (!steam3.DepotKeys.TryGetValue(depotId, out var depotKey))
            {
                Console.WriteLine("No valid depot key for {0}, unable to download.", depotId);
                return null;
            }

            var uVersion = GetSteam3AppBuildNumber(appId, branch);

            if (!CreateDirectories(depotId, uVersion, out var installDir))
            {
                Console.WriteLine("Error: Unable to create install directories!");
                return null;
            }

            // For depots that are proxied through depotfromapp, we still need to resolve the proxy app id, unless the app is freetodownload
            var containingAppId = appId;
            var proxyAppId = GetSteam3DepotProxyAppId(depotId, appId);
            if (proxyAppId != INVALID_APP_ID)
            {
                var common = GetSteam3AppSection(appId, EAppInfoSection.Common);
                if (common == null || !common["FreeToDownload"].AsBoolean())
                {
                    containingAppId = proxyAppId;
                }
            }

            return new DepotDownloadInfo(depotId, containingAppId, manifestId, branch, installDir, depotKey, uVersion, explicitManifest);
        }

        private class ChunkMatch(DepotManifest.ChunkData oldChunk, DepotManifest.ChunkData newChunk)
        {
            public DepotManifest.ChunkData OldChunk { get; } = oldChunk;
            public DepotManifest.ChunkData NewChunk { get; } = newChunk;
        }

        private class DepotFilesData
        {
            public DepotDownloadInfo depotDownloadInfo;
            public DepotDownloadCounter depotCounter;
            public string stagingDir;
            public DepotManifest manifest;
            public DepotManifest previousManifest;
            public ulong previousId;
            public List<DepotManifest.FileData> filteredFiles;
            public HashSet<string> allFileNames;
        }

        private class FileStreamData
        {
            public FileStream fileStream;
            public SemaphoreSlim fileLock;
            public int chunksToDownload;
        }

        private class GlobalDownloadCounter
        {
            public ulong completeDownloadSize;
            public ulong totalBytesCompressed;
            public ulong totalBytesUncompressed;
        }

        private class DepotDownloadCounter
        {
            public ulong completeDownloadSize;
            public ulong sizeDownloaded;
            public ulong depotBytesCompressed;
            public ulong depotBytesUncompressed;
        }

        private static async Task DownloadSteam3Async(List<DepotDownloadInfo> depots)
        {
            Ansi.Progress(Ansi.ProgressState.Indeterminate);

            await cdnPool.UpdateServerList();

            var cts = new CancellationTokenSource();
            var downloadCounter = new GlobalDownloadCounter();
            var depotsToDownload = new List<DepotFilesData>(depots.Count);
            var allFileNamesAllDepots = new HashSet<string>();

            // First, fetch all the manifests for each depot (including previous manifests) and perform the initial setup
            foreach (var depot in depots)
            {
                var depotFileData = await ProcessDepotManifestAndFiles(cts, depot, downloadCounter);

                if (depotFileData != null)
                {
                    depotsToDownload.Add(depotFileData);
                    allFileNamesAllDepots.UnionWith(depotFileData.allFileNames);
                }

                cts.Token.ThrowIfCancellationRequested();
            }

            DurableStash durableStash = null;
            if (Config.LowSpace)
            {
                var root = Config.InstallDirectory;
                PatchJournal.RequireCompatibleSet(Path.Combine(root, CONFIG_DIR),
                    depotsToDownload.Select(d => new PatchReceipt(d.depotDownloadInfo.AppId, d.depotDownloadInfo.DepotId, d.depotDownloadInfo.ManifestId, d.previousId)));
                LabOverlay.Selection overlay = null;
                if (Config.UpdateCurrentLab)
                {
                    var binding = Config.CurrentHandoffBinding;
                    var original = HandoffCommit.ReadProtected(Path.Combine(root, CONFIG_DIR, $"appmanifest_{binding.App}.acf"));
                    if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original)).Equals(Config.CurrentHandoffDigest, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Original ACF digest mismatch.");
                    overlay = LabOverlay.Resolve(root, binding.App, binding.Build, original, depotsToDownload.ToDictionary(d => d.depotDownloadInfo.DepotId, d => d.manifest), true);
                }
                else if (Config.PlanOnly && Config.PlanSourceDirectory != null &&
                    depotsToDownload.SelectMany(d => d.filteredFiles).GroupBy(f => Path.GetFullPath(Path.Combine(root, f.FileName)),
                        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                        .Any(g => g.Count() > 1 && g.Any(f => !f.Flags.HasFlag(EDepotFileFlag.Directory))))
                {
                    var manifests = depotsToDownload.ToDictionary(d => d.depotDownloadInfo.DepotId, d => d.manifest);
                    var app = depotsToDownload[0].depotDownloadInfo.AppId;
                    if (depotsToDownload.Any(d => d.depotDownloadInfo.AppId != app || !string.Equals(d.depotDownloadInfo.Branch, DEFAULT_BRANCH, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("Overlay update requires independently established target ownership.");
                    var installed = SteamLibrary.Discover(SteamLibrary.DefaultRoot()).Where(g => g.AppId == app && Directory.Exists(g.Directory)).ToArray();
                    if (installed.Length != 1 || !string.Equals(installed[0].Directory, Config.PlanSourceDirectory, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        throw new InvalidDataException("Original Steam installation differs from plan.");
                    var original = HandoffCommit.ReadProtected(Path.Combine(installed[0].Library, "steamapps", $"appmanifest_{app}.acf"));
                    overlay = LabOverlay.Resolve(root, app, Config.PlanResolvedTarget.Build, original, manifests, true);
                }
                if (overlay?.Overlay == true)
                {
                    foreach (var d in depotsToDownload)
                    {
                        var selected = overlay.Files.Where(c => c.Depot == d.depotDownloadInfo.DepotId).Select(c => c.File).ToHashSet();
                        d.filteredFiles.RemoveAll(f => !selected.Contains(f));
                    }
                    LabOverlay.Report(overlay);
                }
                var all = depotsToDownload.SelectMany(d => d.filteredFiles).ToArray();
                var scanRoot = Config.PlanOnly && Config.PlanSourceDirectory != null ? Config.PlanSourceDirectory : root;
                PatchPlanning.ValidatePaths(scanRoot, all);
                Config.TransferPlan = TransferBudget.Calculate(Config.MemoryBudgetMiB, Config.MaxDownloads,
                    all.Where(f => !f.Flags.HasFlag(EDepotFileFlag.Directory)).SelectMany(f => f.Chunks)
                        .Select(c => new TransferBudget.ChunkSize(c.UncompressedLength, c.CompressedLength)));
                Console.WriteLine("STEAMPATCH_BUDGET " + System.Text.Json.JsonSerializer.Serialize(Config.TransferPlan));
                if (Config.CurrentHandoffDigest != null)
                {
                    if (depotsToDownload.Count != depots.Count || depotsToDownload.Any(d => d.depotDownloadInfo.AppId != Config.CurrentHandoffApp ||
                        !string.Equals(d.depotDownloadInfo.Branch, DEFAULT_BRANCH, StringComparison.OrdinalIgnoreCase)))
                        throw new ContentDownloaderException("Current handoff requires the exact direct public depot set.");
                    var fresh = depotsToDownload.ToDictionary(d => d.depotDownloadInfo.DepotId, d => d.manifest);
                    var expected = fresh.ToDictionary(d => d.Key, d => d.Value.ManifestGID);
                    var binding = Config.CurrentHandoffBinding;
                    binding.RequireManifests(expected);
                    if (Config.UpdateCurrentLab)
                    {
                        LabHandoff.ValidateOriginal(root, binding.App, Config.CurrentHandoffDigest, binding.DepotIds());
                        binding.RequireSame(await RefreshCurrentPublicBuild(binding.App, binding.DepotIds()));
                    }
                    else
                    {
                        await LabHandoff.FinalizeLockedAsync(root, binding.App, binding.Build,
                            Config.CurrentHandoffDigest, fresh, async () => binding.RequireSame(await RefreshCurrentPublicBuild(binding.App, binding.DepotIds())));
                        return;
                    }
                }
                if (Config.PlanSourceDirectory != null)
                {
                    var target = Config.PlanResolvedTarget;
                    if (depotsToDownload.Any(d => d.depotDownloadInfo.AppId != target.App || d.depotDownloadInfo.Branch != DEFAULT_BRANCH))
                        throw new InvalidDataException("Installed plan requires direct public depots.");
                    target.RequireManifests(depotsToDownload.ToDictionary(d => d.depotDownloadInfo.DepotId, d => d.manifest.ManifestGID));
                    InstalledPlanBinding.Recheck(Config.PlanSourceAcf, Config.PlanOriginalAcf);
                }
                var volume = DiskBudget.Query(scanRoot);
                CrossFileIndex donors = null;
                if (Config.PlanOnly && Config.PlanSourceDirectory != null)
                {
                    var donorSources = depotsToDownload.Where(d => d.previousManifest != null)
                        .SelectMany(d => d.previousManifest.Files)
                        .Where(f => !f.Flags.HasFlag(EDepotFileFlag.Directory) && string.IsNullOrEmpty(f.LinkTarget))
                        .SelectMany(f => f.Chunks.Select(c => new CrossFileIndex.Source(f.FileName,
                            new LowSpacePatch.Block(checked((long)c.Offset), checked((int)c.UncompressedLength), c.ChunkID))));
                    donors = new CrossFileIndex(scanRoot, donorSources, token: cts.Token);
                }
                var estimate = PatchPlanning.Measure(scanRoot, all, Config.PlanOnly, cts.Token, volume.AllocationUnit, donors,
                    Config.PlanSourceDirectory == null ? null : (done, total) => Console.WriteLine("STEAMPATCH_PLAN_PROGRESS " +
                        System.Text.Json.JsonSerializer.Serialize(new
                        {
                            AppId = Config.PlanResolvedTarget.App,
                            TargetBuild = Config.PlanResolvedTarget.Build,
                            ScannedBytes = done,
                            TotalBytes = total
                        })));
                ObsoletePlan.Result obsolete = null;
                int oldManifestCoverage = 0;
                if (Config.PlanOnly && Config.PlanSourceDirectory != null)
                {
                    var prior = new List<DepotManifest>();
                    foreach (var d in depotsToDownload)
                    {
                        if (!Config.PlanInstalledDepots.TryGetValue(d.depotDownloadInfo.DepotId, out var gid)) continue;
                        var manifest = d.manifest.ManifestGID == gid ? d.manifest : d.previousManifest;
                        if (manifest == null || manifest.ManifestGID != gid || manifest.DepotID != d.depotDownloadInfo.DepotId || manifest.FilenamesEncrypted) continue;
                        prior.Add(manifest);
                    }
                    oldManifestCoverage = prior.Count;
                    obsolete = ObsoletePlan.Measure(scanRoot,
                        depotsToDownload.SelectMany(d => d.manifest.Files).Select(f => f.FileName),
                        prior.SelectMany(m => m.Files).Where(f => !f.Flags.HasFlag(EDepotFileFlag.Directory) && string.IsNullOrEmpty(f.LinkTarget))
                            .Select(f => new ObsoletePlan.Candidate(f.FileName, checked((long)f.TotalSize), f.FileHash)), cts.Token);
                }
                long free = DiskBudget.EffectiveFree(volume.FreeBytes, Config.FreeSpaceCapBytes);
                const long reserve = DiskBudget.Reserve;
                bool fits = DiskBudget.Fits(free, estimate.AllocationGrowthBytes);
                Console.WriteLine("STEAMPATCH_SPACE " + System.Text.Json.JsonSerializer.Serialize(new
                { AllocationUnit = volume.AllocationUnit, PhysicalFreeBytes = volume.FreeBytes, EffectiveFreeBytes = free, estimate.AllocationGrowthBytes, ReserveBytes = reserve, Fits = fits }));
                if (Config.PlanOnly)
                {
                    if (Config.PlanSourceDirectory != null)
                    {
                        var target = Config.PlanResolvedTarget;
                        target.RequireSame(await RefreshCurrentPublicBuild(target.App, target.DepotIds()).ConfigureAwait(false));
                        InstalledPlanBinding.Recheck(Config.PlanSourceAcf, Config.PlanOriginalAcf);
                    }
                    Console.WriteLine("STEAMPATCH_PLAN " + System.Text.Json.JsonSerializer.Serialize(new
                    {
                        Depots = depotsToDownload.Select(d =>
                        {
                            var info = d.depotDownloadInfo;
                            ulong? installed = Config.PlanInstalledDepots != null && Config.PlanInstalledDepots.TryGetValue(info.DepotId, out ulong gid) ? gid : null;
                            var comparison = ManifestComparison.Describe(info.ManifestId, installed, info.Branch, info.BranchBuild, info.ExplicitManifest);
                            return new { info.DepotId, comparison.ManifestId, comparison.InstalledManifestId, comparison.ResolvedBranch, comparison.BranchBuild, comparison.ExplicitManifest, comparison.Status };
                        }).ToArray(),
                        InstalledScan = Config.PlanSourceDirectory != null,
                        AppId = Config.PlanResolvedTarget?.App,
                        TargetBuild = Config.PlanResolvedTarget?.Build,
                        SourceAcfSHA256 = Config.PlanOriginalAcf == null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Config.PlanOriginalAcf)),
                        ReadOnly = true,
                        MutationAuthorized = false,
                        InstalledBuild = Config.PlanInstalledBuild.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        estimate.TargetBytes,
                        estimate.ExistingBytes,
                        estimate.GrowthBytes,
                        estimate.AllocationGrowthBytes,
                        AllocationUnit = volume.AllocationUnit,
                        PhysicalFreeBytes = volume.FreeBytes,
                        estimate.SamePositionBytes,
                        estimate.DownloadUpperBytes,
                        estimate.DonorCandidateBytes,
                        estimate.DonorIndexTruncated,
                        ObsoleteFiles = obsolete,
                        OldManifestCoverage = oldManifestCoverage,
                        OldManifestRequired = Config.PlanInstalledDepots?.Count ?? 0,
                        ObsoleteSpaceCredited = 0,
                        estimate.CompressedUpperBytes,
                        estimate.Files,
                        estimate.Chunks,
                        ReserveBytes = reserve,
                        FreeBytes = free,
                        Fits = fits
                    }));
                    return;
                }
                if (!fits) throw new ContentDownloaderException("Insufficient aggregate free space for all depots.");
                durableStash = new DurableStash(Path.Combine(root, CONFIG_DIR),
                    depotsToDownload.Select(d => new PatchReceipt(d.depotDownloadInfo.AppId, d.depotDownloadInfo.DepotId, d.depotDownloadInfo.ManifestId, d.previousId)), 8 * 1024 * 1024);
                foreach (var d in depotsToDownload)
                    foreach (var f in d.filteredFiles.Where(f => !f.Flags.HasFlag(EDepotFileFlag.Directory)))
                    {
                        var staged = Path.Combine(d.stagingDir, f.FileName);
                        LowSpacePatch.GuardMetadata(staged);
                        if (File.Exists(staged)) throw new ContentDownloaderException("Existing staging copy must be recovered before low-space mode.");
                    }
                if (Config.UpdateCurrentLab)
                {
                    LabOverlay.Bind(Path.Combine(root, CONFIG_DIR), overlay, true);
                    CurrentUpdateReceipt.Begin(Path.Combine(root, CONFIG_DIR), Config.CurrentHandoffBinding, Config.CurrentHandoffDigest);
                }
                foreach (var d in depotsToDownload)
                {
                    var info = d.depotDownloadInfo;
                    PatchJournal.Begin(Path.Combine(root, CONFIG_DIR), new PatchReceipt(info.AppId, info.DepotId, info.ManifestId, d.previousId));
                    DepotConfigStore.Instance.InstalledManifestIDs[info.DepotId] = INVALID_MANIFEST_ID;
                }
                DepotConfigStore.Save();
                foreach (var f in all)
                {
                    var path = Path.Combine(root, f.FileName);
                    Directory.CreateDirectory(f.Flags.HasFlag(EDepotFileFlag.Directory) ? path : Path.GetDirectoryName(path));
                }
                var targets = all.Where(f => !f.Flags.HasFlag(EDepotFileFlag.Directory))
                    .Select(f => new GlobalPatch.Target(f.FileName, checked((long)f.TotalSize), f.Chunks.OrderBy(c => c.Offset)
                        .Select(c => new LowSpacePatch.Block(checked((long)c.Offset), checked((int)c.UncompressedLength), c.ChunkID)).ToArray())).ToArray();
                var sources = depotsToDownload.Where(d => d.previousManifest != null)
                    .SelectMany(d => d.previousManifest.Files)
                    .Where(f => !f.Flags.HasFlag(EDepotFileFlag.Directory) && string.IsNullOrEmpty(f.LinkTarget))
                    .SelectMany(f => f.Chunks.Select(c => new CrossFileIndex.Source(f.FileName,
                        new LowSpacePatch.Block(checked((long)c.Offset), checked((int)c.UncompressedLength), c.ChunkID))));
                var global = GlobalPatch.Apply(root, targets, sources, cts.Token, durable: durableStash);
                Console.WriteLine("STEAMPATCH_GLOBAL " + System.Text.Json.JsonSerializer.Serialize(global));
            }

            // If we're about to write all the files to the same directory, we will need to first de-duplicate any files by path
            // This is in last-depot-wins order, from Steam or the list of depots supplied by the user
            if (!Config.LowSpace && !string.IsNullOrWhiteSpace(Config.InstallDirectory) && depotsToDownload.Count > 0)
            {
                var claimedFileNames = new HashSet<string>();

                for (var i = depotsToDownload.Count - 1; i >= 0; i--)
                {
                    // For each depot, remove all files from the list that have been claimed by a later depot
                    depotsToDownload[i].filteredFiles.RemoveAll(file => claimedFileNames.Contains(file.FileName));

                    claimedFileNames.UnionWith(depotsToDownload[i].allFileNames);
                }
            }

            foreach (var depotFileData in depotsToDownload)
            {
                await DownloadSteam3AsyncDepotFiles(cts, downloadCounter, depotFileData, allFileNamesAllDepots, durableStash);
            }
            durableStash?.Complete();
            if (Config.UpdateCurrentLab)
            {
                var binding = Config.CurrentHandoffBinding;
                var fresh = depotsToDownload.ToDictionary(d => d.depotDownloadInfo.DepotId, d => d.manifest);
                var meta = Path.Combine(Config.InstallDirectory, CONFIG_DIR);
                CurrentUpdateReceipt.RequirePresent(meta, binding, Config.CurrentHandoffDigest);
                await LabHandoff.FinalizeLockedAsync(Config.InstallDirectory, binding.App, binding.Build,
                    Config.CurrentHandoffDigest, fresh, async () =>
                    {
                        binding.RequireSame(await RefreshCurrentPublicBuild(binding.App, binding.DepotIds()));
                        CurrentUpdateReceipt.RequirePresent(meta, binding, Config.CurrentHandoffDigest);
                    });
                HandoffWitness.RecoverCommitted(meta, binding.App, Config.CurrentHandoffDigest);
                if (Config.DeliveryFixtureLibrary != null)
                    LibraryDelivery.DeliverFixture(Config.DeliveryFixtureLibrary, binding.App, Config.CurrentHandoffDigest, true, binding,
                        () => binding.RequireSame(RefreshCurrentPublicBuild(binding.App, binding.DepotIds()).GetAwaiter().GetResult()));
                Console.WriteLine("CURRENT_LAB_UPDATE_PASS");
            }

            Ansi.Progress(Ansi.ProgressState.Hidden);

            Console.WriteLine("Total downloaded: {0} bytes ({1} bytes uncompressed) from {2} depots",
                downloadCounter.totalBytesCompressed, downloadCounter.totalBytesUncompressed, depots.Count);
        }

        private static async Task<DepotFilesData> ProcessDepotManifestAndFiles(CancellationTokenSource cts, DepotDownloadInfo depot, GlobalDownloadCounter downloadCounter)
        {
            var depotCounter = new DepotDownloadCounter();

            Console.WriteLine("Processing depot {0}", depot.DepotId);

            DepotManifest oldManifest = null;
            DepotManifest newManifest = null;
            var configDir = Path.Combine(depot.InstallDir, CONFIG_DIR);
            if (Config.LowSpace) LowSpacePatch.GuardMetadata(Path.Combine(configDir, "depot.config"));
            if (!Config.LowSpace && (Directory.EnumerateFiles(configDir, "pending-*.json").Any() ||
                Directory.EnumerateFileSystemEntries(configDir, "global-stash-*").Any()))
                throw new ContentDownloaderException("Resume the pending low-space transaction before changing modes.");

            var lastManifestId = INVALID_MANIFEST_ID;
            if (!DepotConfigStore.Instance.InstalledManifestIDs.TryGetValue(depot.DepotId, out lastManifestId))
                lastManifestId = INVALID_MANIFEST_ID;
            if (Config.LowSpace)
            {
                var pending = PatchJournal.Read(configDir, depot.AppId, depot.DepotId, depot.ManifestId);
                if (pending != null) lastManifestId = pending.Previous;
                else if (lastManifestId == INVALID_MANIFEST_ID && Config.SteamSource != 0)
                {
                    var imported = SteamLibrary.ImportCached(Config.SteamSource, depot.DepotId, depot.DepotKey, configDir);
                    if (imported != null) lastManifestId = imported.ManifestGID;
                }

            }

            // In case we have an early exit, this will force equiv of verifyall next run.
            if (!Config.LowSpace)
            {
                DepotConfigStore.Instance.InstalledManifestIDs[depot.DepotId] = INVALID_MANIFEST_ID;
                DepotConfigStore.Save();
            }

            if ((Config.CurrentHandoffDigest == null || Config.UpdateCurrentLab) && lastManifestId != INVALID_MANIFEST_ID)
            {
                // We only have to show this warning if the old manifest ID was different
                var badHashWarning = (lastManifestId != depot.ManifestId);
                oldManifest = Util.LoadManifestFromFile(configDir, depot.DepotId, lastManifestId, badHashWarning);
                if (Config.LowSpace && oldManifest != null) PatchPlanning.ValidateManifest(oldManifest, depot.DepotId, lastManifestId);
            }

            if (Config.PlanSourceDirectory != null && Config.PlanInstalledDepots.TryGetValue(depot.DepotId, out var installedId) && installedId != depot.ManifestId)
            {
                // Old Steam cache is a donor hint only. All candidate bytes are hashed
                // against the fresh target; missing cache never prevents planning.
                try
                {
                    var imported = SteamLibrary.ImportCached(depot.AppId, depot.DepotId, depot.DepotKey, configDir);
                    if (imported != null && imported.ManifestGID == installedId) oldManifest = imported;
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                { Console.WriteLine("Old donor manifest unavailable; conservative estimate retained."); }
            }
            if (Config.CurrentHandoffDigest == null && lastManifestId == depot.ManifestId && oldManifest != null)
            {
                newManifest = oldManifest;
                Console.WriteLine("Already have manifest {0} for depot {1}.", depot.ManifestId, depot.DepotId);
            }
            else
            {
                newManifest = Config.CurrentHandoffDigest == null ? Util.LoadManifestFromFile(configDir, depot.DepotId, depot.ManifestId, true) : null;

                if (newManifest != null)
                {
                    Console.WriteLine("Already have manifest {0} for depot {1}.", depot.ManifestId, depot.DepotId);
                }
                else
                {
                    Console.WriteLine($"Downloading depot {depot.DepotId} manifest");

                    ulong manifestRequestCode = 0;
                    var manifestRequestCodeExpiration = DateTime.MinValue;
                    var manifestRetry = new TransferRetryBudget();

                    do
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        if (Config.LowSpace && !await manifestRetry.NextAsync(cts.Token).ConfigureAwait(false))
                            throw new ContentDownloaderException("Manifest retry budget exhausted.");
                        Server connection = null;

                        try
                        {
                            connection = cdnPool.GetConnection();

                            string cdnToken = null;
                            if (steam3.CDNAuthTokens.TryGetValue((depot.DepotId, connection.Host), out var authTokenCallbackPromise))
                            {
                                var result = await authTokenCallbackPromise.Task;
                                cdnToken = result.Token;
                            }

                            var now = DateTime.Now;

                            // In order to download this manifest, we need the current manifest request code
                            // The manifest request code is only valid for a specific period in time
                            if (manifestRequestCode == 0 || now >= manifestRequestCodeExpiration)
                            {
                                manifestRequestCode = await steam3.GetDepotManifestRequestCodeAsync(
                                    depot.DepotId,
                                    depot.AppId,
                                    depot.ManifestId,
                                    depot.Branch);
                                // This code will hopefully be valid for one period following the issuing period
                                manifestRequestCodeExpiration = now.Add(TimeSpan.FromMinutes(5));

                                // If we could not get the manifest code, this is a fatal error
                                if (manifestRequestCode == 0)
                                {
                                    cts.Cancel();
                                }
                            }

                            DebugLog.WriteLine("ContentDownloader",
                                "Downloading manifest {0} from {1} with {2}",
                                depot.ManifestId,
                                connection,
                                cdnPool.ProxyServer != null ? cdnPool.ProxyServer : "no proxy");
                            newManifest = await cdnPool.CDNClient.DownloadManifestAsync(
                                depot.DepotId,
                                depot.ManifestId,
                                manifestRequestCode,
                                connection,
                                depot.DepotKey,
                                cdnPool.ProxyServer,
                                cdnToken).ConfigureAwait(false);

                            cdnPool.ReturnConnection(connection);
                        }
                        catch (TaskCanceledException)
                        {
                            cts.Token.ThrowIfCancellationRequested();
                            if (Config.LowSpace) cdnPool.ReturnBrokenConnection(connection);
                            Console.WriteLine("Connection timeout downloading depot manifest {0} {1}. Retrying.", depot.DepotId, depot.ManifestId);
                        }
                        catch (SteamKitWebRequestException e)
                        {
                            // If the CDN returned 403, attempt to get a cdn auth if we didn't yet
                            if (e.StatusCode == HttpStatusCode.Forbidden && !steam3.CDNAuthTokens.ContainsKey((depot.DepotId, connection.Host)))
                            {
                                await steam3.RequestCDNAuthToken(depot.AppId, depot.DepotId, connection);

                                cdnPool.ReturnConnection(connection);

                                continue;
                            }

                            cdnPool.ReturnBrokenConnection(connection);

                            if (e.StatusCode == HttpStatusCode.Unauthorized || e.StatusCode == HttpStatusCode.Forbidden)
                            {
                                Console.WriteLine("Encountered {2} for depot manifest {0} {1}. Aborting.", depot.DepotId, depot.ManifestId, (int)e.StatusCode);
                                break;
                            }

                            if (e.StatusCode == HttpStatusCode.NotFound)
                            {
                                Console.WriteLine("Encountered 404 for depot manifest {0} {1}. Aborting.", depot.DepotId, depot.ManifestId);
                                break;
                            }

                            Console.WriteLine("Encountered error downloading depot manifest {0} {1}: {2}", depot.DepotId, depot.ManifestId, e.StatusCode);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception e)
                        {
                            cdnPool.ReturnBrokenConnection(connection);
                            Console.WriteLine("Encountered error downloading manifest for depot {0} {1}: {2}", depot.DepotId, depot.ManifestId, e.Message);
                        }
                    } while (newManifest == null);

                    if (newManifest == null)
                    {
                        Console.WriteLine("\nUnable to download manifest {0} for depot {1}", depot.ManifestId, depot.DepotId);
                        cts.Cancel();
                    }

                    // Throw the cancellation exception if requested so that this task is marked failed
                    cts.Token.ThrowIfCancellationRequested();

                    if (Config.LowSpace) PatchPlanning.ValidateManifest(newManifest, depot.DepotId, depot.ManifestId);
                    if ((Config.CurrentHandoffDigest == null || Config.UpdateCurrentLab) && !Util.SaveManifestToFile(configDir, newManifest) && Config.LowSpace)
                        throw new IOException("Failed to persist target manifest.");
                }
            }

            if (Config.LowSpace) PatchPlanning.ValidateManifest(newManifest, depot.DepotId, depot.ManifestId);
            Console.WriteLine("Manifest {0} ({1})", depot.ManifestId, newManifest.CreationTime);

            if (Config.DownloadManifestOnly)
            {
                DumpManifestToTextFile(depot, newManifest);
                return null;
            }

            var stagingDir = Path.Combine(depot.InstallDir, STAGING_DIR);

            var filesAfterExclusions = newManifest.Files.AsParallel().Where(f => TestIsFileIncluded(f.FileName)).ToList();
            var allFileNames = new HashSet<string>(filesAfterExclusions.Count);

            if (Config.LowSpace)
                PatchPlanning.ValidatePaths(Config.PlanOnly && Config.PlanSourceDirectory != null ? Config.PlanSourceDirectory : depot.InstallDir, filesAfterExclusions);

            // Pre-process
            filesAfterExclusions.ForEach(file =>
            {
                allFileNames.Add(file.FileName);

                var fileFinalPath = Path.Combine(depot.InstallDir, file.FileName);
                var fileStagingPath = Path.Combine(stagingDir, file.FileName);

                if (file.Flags.HasFlag(EDepotFileFlag.Directory))
                {
                    if (!Config.LowSpace) Directory.CreateDirectory(fileFinalPath);
                    if (!Config.PlanOnly && !Config.LowSpace) Directory.CreateDirectory(fileStagingPath);
                }
                else
                {
                    // Some manifests don't explicitly include all necessary directories
                    if (!Config.LowSpace) Directory.CreateDirectory(Path.GetDirectoryName(fileFinalPath));
                    if (!Config.PlanOnly && !Config.LowSpace) Directory.CreateDirectory(Path.GetDirectoryName(fileStagingPath));

                    downloadCounter.completeDownloadSize += file.TotalSize;
                    depotCounter.completeDownloadSize += file.TotalSize;
                }
            });

            return new DepotFilesData
            {
                depotDownloadInfo = depot,
                depotCounter = depotCounter,
                stagingDir = stagingDir,
                manifest = newManifest,
                previousManifest = oldManifest,
                previousId = lastManifestId,
                filteredFiles = filesAfterExclusions,
                allFileNames = allFileNames
            };
        }

        private static async Task DownloadSteam3AsyncDepotFiles(CancellationTokenSource cts,
            GlobalDownloadCounter downloadCounter, DepotFilesData depotFilesData, HashSet<string> allFileNamesAllDepots, DurableStash durableStash)
        {
            var depot = depotFilesData.depotDownloadInfo;
            var depotCounter = depotFilesData.depotCounter;

            Console.WriteLine("Downloading depot {0}", depot.DepotId);

            var files = depotFilesData.filteredFiles.Where(f => !f.Flags.HasFlag(EDepotFileFlag.Directory)).ToArray();
            var networkChunkQueue = new ConcurrentQueue<(FileStreamData fileStreamData, DepotManifest.FileData fileData, DepotManifest.ChunkData chunk)>();

            if (Config.LowSpace)
            {
                long growth = 0;
                var volume = DiskBudget.Query(depot.InstallDir);
                foreach (var f in files)
                {
                    LowSpacePatch.GuardPath(depot.InstallDir, f.FileName);
                    var info = new FileInfo(Path.Combine(depot.InstallDir, f.FileName));
                    using var stream = info.Exists ? File.Open(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
                    if (stream != null) LowSpacePatch.RequireSingleLink(stream);
                    growth = checked(growth + DiskBudget.Growth(info.Exists ? info.Length : 0, checked((long)f.TotalSize),
                        stream == null ? 0 : DiskBudget.Allocated(stream), info.Exists && (info.Attributes & (FileAttributes.SparseFile | FileAttributes.Compressed)) != 0, volume.AllocationUnit));
                }
                const long reserve = DiskBudget.Reserve;
                long free = DiskBudget.EffectiveFree(volume.FreeBytes, Config.FreeSpaceCapBytes);
                Console.WriteLine("Low-space allocation preflight: growth {0} bytes, reserve {1}, free {2}", growth, reserve, free);
                if (!DiskBudget.Fits(free, growth)) throw new ContentDownloaderException("Insufficient free space for allocation growth and safety reserve.");
            }
            CrossFileIndex crossFile = null;
            if (Config.LowSpace && depotFilesData.previousManifest != null)
            {
                var protectedNames = allFileNamesAllDepots.Select(n => Path.GetFullPath(Path.Combine(depot.InstallDir, n)))
                    .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                crossFile = new CrossFileIndex(depot.InstallDir, depotFilesData.previousManifest.Files
                    .Where(f => !f.Flags.HasFlag(EDepotFileFlag.Directory) && string.IsNullOrEmpty(f.LinkTarget) && !protectedNames.Contains(Path.GetFullPath(Path.Combine(depot.InstallDir, f.FileName))))
                    .SelectMany(f => f.Chunks.Select(c => new CrossFileIndex.Source(f.FileName,
                        new LowSpacePatch.Block(checked((long)c.Offset), checked((int)c.UncompressedLength), c.ChunkID)))), token: cts.Token);
            }
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = Config.LowSpace ? Config.TransferPlan.Workers : Config.MaxDownloads,
                CancellationToken = cts.Token
            };

            // Share one bounded cache across all files; serialize local mutation, keep CDN concurrency.
            var localOptions = durableStash == null ? parallelOptions : new ParallelOptions
            {
                MaxDegreeOfParallelism = 1,
                CancellationToken = cts.Token
            };
            if (Config.LowSpace)
            {
                const int batchFiles = 16;
                var writer = new ScopedChunkWriter();
                int peakQueued = 0;
                foreach (var batch in files.Chunk(batchFiles))
                {
                    try
                    {
                        foreach (var file in batch)
                            DownloadSteam3AsyncDepotFile(cts, downloadCounter, depotFilesData, file, networkChunkQueue, crossFile, durableStash);
                        peakQueued = Math.Max(peakQueued, networkChunkQueue.Count);
                        await Parallel.ForEachAsync(networkChunkQueue, parallelOptions, async (q, cancellationToken) =>
                        {
                            await DownloadSteam3AsyncDepotFileChunk(cts, downloadCounter, depotFilesData,
                                q.fileData, q.fileStreamData, q.chunk, writer, cancellationToken);
                        });
                    }
                    finally
                    {
                        foreach (var data in networkChunkQueue.Select(q => q.fileStreamData).Distinct())
                            data.fileLock.Dispose();
                        networkChunkQueue.Clear();
                    }
                }
                Console.WriteLine("STEAMPATCH_IO " + System.Text.Json.JsonSerializer.Serialize(new
                { BatchFiles = batchFiles, PeakQueuedChunks = peakQueued, PeakWriteHandles = writer.Peak, ActiveWriteHandles = writer.Active }));
            }
            else
            {
                await Parallel.ForEachAsync(files, localOptions, async (file, cancellationToken) =>
                {
                    await Task.Yield();
                    DownloadSteam3AsyncDepotFile(cts, downloadCounter, depotFilesData, file, networkChunkQueue, crossFile, durableStash);
                });
                await Parallel.ForEachAsync(networkChunkQueue, parallelOptions, async (q, cancellationToken) =>
                {
                    await DownloadSteam3AsyncDepotFileChunk(cts, downloadCounter, depotFilesData,
                        q.fileData, q.fileStreamData, q.chunk);
                });
            }

            // Verify the complete target before recording a successful depot.
            if (Config.LowSpace)
            {
                foreach (var f in files)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    var targetPath = Path.Combine(depot.InstallDir, f.FileName);
                    LowSpacePatch.GuardPath(depot.InstallDir, f.FileName);
                    using var verified = File.Open(targetPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    LowSpacePatch.RequireSingleLink(verified);
                    if ((ulong)verified.Length != f.TotalSize || !System.Security.Cryptography.SHA1.HashData(verified).AsSpan().SequenceEqual(f.FileHash))
                        throw new ContentDownloaderException("Low-space final SHA-1 mismatch: " + targetPath);
                }
            }

            // In experimental mode preserve obsolete files until explicit cleanup.
            if (!Config.LowSpace && depotFilesData.previousManifest != null)
            {
                var previousFilteredFiles = depotFilesData.previousManifest.Files.AsParallel().Where(f => TestIsFileIncluded(f.FileName)).Select(f => f.FileName).ToHashSet();

                // Check if we are writing to a single output directory. If not, each depot folder is managed independently
                if (string.IsNullOrWhiteSpace(Config.InstallDirectory))
                {
                    // Of the list of files in the previous manifest, remove any file names that exist in the current set of all file names
                    previousFilteredFiles.ExceptWith(depotFilesData.allFileNames);
                }
                else
                {
                    // Of the list of files in the previous manifest, remove any file names that exist in the current set of all file names across all depots being downloaded
                    previousFilteredFiles.ExceptWith(allFileNamesAllDepots);
                }

                foreach (var existingFileName in previousFilteredFiles)
                {
                    var fileFinalPath = Path.Combine(depot.InstallDir, existingFileName);

                    if (!File.Exists(fileFinalPath))
                        continue;

                    File.Delete(fileFinalPath);
                    Console.WriteLine("Deleted {0}", fileFinalPath);
                }
            }

            DepotConfigStore.Instance.InstalledManifestIDs[depot.DepotId] = depot.ManifestId;
            DepotConfigStore.Save();
            if (Config.LowSpace)
                PatchJournal.Complete(Path.Combine(depot.InstallDir, CONFIG_DIR), depot.AppId, depot.DepotId, depot.ManifestId);

            Console.WriteLine("Depot {0} - Downloaded {1} bytes ({2} bytes uncompressed)", depot.DepotId, depotCounter.depotBytesCompressed, depotCounter.depotBytesUncompressed);
        }

        private static void DownloadSteam3AsyncDepotFile(
            CancellationTokenSource cts,
            GlobalDownloadCounter downloadCounter,
            DepotFilesData depotFilesData,
            DepotManifest.FileData file,
            ConcurrentQueue<(FileStreamData, DepotManifest.FileData, DepotManifest.ChunkData)> networkChunkQueue, CrossFileIndex crossFile, DurableStash durableStash)
        {
            cts.Token.ThrowIfCancellationRequested();

            var depot = depotFilesData.depotDownloadInfo;
            var stagingDir = depotFilesData.stagingDir;
            var depotDownloadCounter = depotFilesData.depotCounter;
            var oldProtoManifest = depotFilesData.previousManifest;
            DepotManifest.FileData oldManifestFile = null;
            if (oldProtoManifest != null)
            {
                oldManifestFile = oldProtoManifest.Files.SingleOrDefault(f => f.FileName == file.FileName);
            }

            var fileFinalPath = Path.Combine(depot.InstallDir, file.FileName);
            var fileStagingPath = Path.Combine(stagingDir, file.FileName);

            // This may still exist if the previous run exited before cleanup
            if (File.Exists(fileStagingPath))
            {
                if (Config.LowSpace)
                    throw new ContentDownloaderException("Existing staging copy must be recovered before low-space mode.");
                File.Delete(fileStagingPath);
            }

            List<DepotManifest.ChunkData> neededChunks;
            var fi = new FileInfo(fileFinalPath);
            var fileDidExist = fi.Exists;
            if (Config.LowSpace)
            {
                if (fileDidExist && (fi.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new ContentDownloaderException("Low-space mode refuses reparse-point files.");
                var chunks = file.Chunks.OrderBy(c => c.Offset).ToArray();
                var target = chunks.Select(c => new LowSpacePatch.Block(checked((long)c.Offset), checked((int)c.UncompressedLength), c.ChunkID)).ToArray();
                var previous = oldManifestFile == null ? [] : oldManifestFile.Chunks.Select(c => new LowSpacePatch.Block(checked((long)c.Offset), checked((int)c.UncompressedLength), c.ChunkID)).ToArray();
                LowSpacePatch.GuardPath(depot.InstallDir, file.FileName);
                using var stream = File.Open(fileFinalPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var missing = LowSpacePatch.Prepare(stream, checked((long)file.TotalSize), target, previous, cts.Token, durableStash);
                if (crossFile != null)
                {
                    var unresolved = new List<int>();
                    foreach (int i in missing)
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        var data = crossFile.TryRead(target[i]);
                        if (data == null) unresolved.Add(i);
                        else { stream.Position = target[i].Offset; stream.Write(data); }
                    }
                    stream.Flush(true);
                    missing = unresolved;
                }
                neededChunks = missing.Select(i => chunks[i]).ToList();
                var reused = file.TotalSize - (ulong)neededChunks.Sum(c => (long)c.UncompressedLength);
                lock (depotDownloadCounter) depotDownloadCounter.sizeDownloaded += reused;
                lock (downloadCounter) downloadCounter.completeDownloadSize -= reused;
                Console.WriteLine("Low-space: {0}, reused {1} bytes, fetch {2} chunks", fileFinalPath, reused, missing.Count);
            }
            else if (!fileDidExist)
            {
                Console.WriteLine("Pre-allocating {0}", fileFinalPath);

                // create new file. need all chunks
                using var fs = File.Create(fileFinalPath);
                try
                {
                    fs.SetLength((long)file.TotalSize);
                }
                catch (IOException ex)
                {
                    throw new ContentDownloaderException(string.Format("Failed to allocate file {0}: {1}", fileFinalPath, ex.Message));
                }

                neededChunks = new List<DepotManifest.ChunkData>(file.Chunks);
            }
            else
            {
                // open existing
                if (oldManifestFile != null)
                {
                    neededChunks = [];

                    var hashMatches = oldManifestFile.FileHash.SequenceEqual(file.FileHash);
                    if (Config.VerifyAll || !hashMatches)
                    {
                        // we have a version of this file, but it doesn't fully match what we want
                        if (Config.VerifyAll)
                        {
                            Console.WriteLine("Validating {0}", fileFinalPath);
                        }

                        var matchingChunks = new List<ChunkMatch>();

                        foreach (var chunk in file.Chunks)
                        {
                            var oldChunk = oldManifestFile.Chunks.FirstOrDefault(c => c.ChunkID.SequenceEqual(chunk.ChunkID));
                            if (oldChunk != null)
                            {
                                matchingChunks.Add(new ChunkMatch(oldChunk, chunk));
                            }
                            else
                            {
                                neededChunks.Add(chunk);
                            }
                        }

                        var orderedChunks = matchingChunks.OrderBy(x => x.OldChunk.Offset);

                        var copyChunks = new List<ChunkMatch>();

                        using (var fsOld = File.Open(fileFinalPath, FileMode.Open))
                        {
                            foreach (var match in orderedChunks)
                            {
                                fsOld.Seek((long)match.OldChunk.Offset, SeekOrigin.Begin);

                                if (Util.AdlerHash(fsOld, (int)match.OldChunk.UncompressedLength) != match.OldChunk.Checksum)
                                {
                                    neededChunks.Add(match.NewChunk);
                                }
                                else
                                {
                                    copyChunks.Add(match);
                                }
                            }
                        }

                        if (!hashMatches || neededChunks.Count > 0)
                        {
                            File.Move(fileFinalPath, fileStagingPath);

                            using (var fsOld = File.Open(fileStagingPath, FileMode.Open))
                            {
                                using var fs = File.Open(fileFinalPath, FileMode.Create);
                                try
                                {
                                    fs.SetLength((long)file.TotalSize);
                                }
                                catch (IOException ex)
                                {
                                    throw new ContentDownloaderException(string.Format("Failed to resize file to expected size {0}: {1}", fileFinalPath, ex.Message));
                                }

                                foreach (var match in copyChunks)
                                {
                                    fsOld.Seek((long)match.OldChunk.Offset, SeekOrigin.Begin);

                                    var tmp = new byte[match.OldChunk.UncompressedLength];
                                    fsOld.ReadExactly(tmp);

                                    fs.Seek((long)match.NewChunk.Offset, SeekOrigin.Begin);
                                    fs.Write(tmp, 0, tmp.Length);
                                }
                            }

                            File.Delete(fileStagingPath);
                        }
                    }
                }
                else
                {
                    // No old manifest or file not in old manifest. We must validate.

                    using var fs = File.Open(fileFinalPath, FileMode.Open);
                    if ((ulong)fi.Length != file.TotalSize)
                    {
                        try
                        {
                            fs.SetLength((long)file.TotalSize);
                        }
                        catch (IOException ex)
                        {
                            throw new ContentDownloaderException(string.Format("Failed to allocate file {0}: {1}", fileFinalPath, ex.Message));
                        }
                    }

                    Console.WriteLine("Validating {0}", fileFinalPath);
                    neededChunks = Util.ValidateSteam3FileChecksums(fs, [.. file.Chunks.OrderBy(x => x.Offset)]);
                }

                if (neededChunks.Count == 0)
                {
                    lock (depotDownloadCounter)
                    {
                        depotDownloadCounter.sizeDownloaded += file.TotalSize;
                        Console.WriteLine("{0,6:#00.00}% {1}", (depotDownloadCounter.sizeDownloaded / (float)depotDownloadCounter.completeDownloadSize) * 100.0f, fileFinalPath);
                    }

                    lock (downloadCounter)
                    {
                        downloadCounter.completeDownloadSize -= file.TotalSize;
                    }

                    return;
                }

                var sizeOnDisk = (file.TotalSize - (ulong)neededChunks.Select(x => (long)x.UncompressedLength).Sum());
                lock (depotDownloadCounter)
                {
                    depotDownloadCounter.sizeDownloaded += sizeOnDisk;
                }

                lock (downloadCounter)
                {
                    downloadCounter.completeDownloadSize -= sizeOnDisk;
                }
            }

            var fileIsExecutable = file.Flags.HasFlag(EDepotFileFlag.Executable);
            if (fileIsExecutable && (!fileDidExist || oldManifestFile == null || !oldManifestFile.Flags.HasFlag(EDepotFileFlag.Executable)))
            {
                PlatformUtilities.SetExecutable(fileFinalPath, true);
            }
            else if (!fileIsExecutable && oldManifestFile != null && oldManifestFile.Flags.HasFlag(EDepotFileFlag.Executable))
            {
                PlatformUtilities.SetExecutable(fileFinalPath, false);
            }

            if (neededChunks.Count == 0) return;
            var fileStreamData = new FileStreamData
            {
                fileStream = null,
                fileLock = new SemaphoreSlim(1),
                chunksToDownload = neededChunks.Count
            };

            foreach (var chunk in neededChunks)
            {
                networkChunkQueue.Enqueue((fileStreamData, file, chunk));
            }
        }

        private static async Task DownloadSteam3AsyncDepotFileChunk(
            CancellationTokenSource cts,
            GlobalDownloadCounter downloadCounter,
            DepotFilesData depotFilesData,
            DepotManifest.FileData file,
            FileStreamData fileStreamData,
            DepotManifest.ChunkData chunk, ScopedChunkWriter scopedWriter = null, CancellationToken batchToken = default)
        {
            using var linked = scopedWriter != null ? CancellationTokenSource.CreateLinkedTokenSource(cts.Token, batchToken) : null;
            var transferToken = linked?.Token ?? cts.Token;
            transferToken.ThrowIfCancellationRequested();

            var depot = depotFilesData.depotDownloadInfo;
            var depotDownloadCounter = depotFilesData.depotCounter;

            var chunkID = Convert.ToHexString(chunk.ChunkID).ToLowerInvariant();

            if (Config.LowSpace && TransferBudget.WorkerBytes(new(chunk.UncompressedLength, chunk.CompressedLength)) > Config.TransferPlan.EstimatedWorkerBytes)
                throw new ContentDownloaderException("Chunk exceeds preflight transfer budget.");
            var written = 0;
            var chunkBuffer = ArrayPool<byte>.Shared.Rent((int)chunk.UncompressedLength);
            var chunkRetry = new TransferRetryBudget();

            try
            {
                do
                {
                    transferToken.ThrowIfCancellationRequested();

                    if (Config.LowSpace && !await chunkRetry.NextAsync(transferToken).ConfigureAwait(false))
                        throw new ContentDownloaderException("Chunk retry budget exhausted; rerun to resume the pending transaction.");
                    Server connection = null;

                    try
                    {
                        connection = cdnPool.GetConnection();

                        string cdnToken = null;
                        if (steam3.CDNAuthTokens.TryGetValue((depot.DepotId, connection.Host), out var authTokenCallbackPromise))
                        {
                            var result = await authTokenCallbackPromise.Task;
                            cdnToken = result.Token;
                        }

                        DebugLog.WriteLine("ContentDownloader", "Downloading chunk {0} from {1} with {2}", chunkID, connection, cdnPool.ProxyServer != null ? cdnPool.ProxyServer : "no proxy");
                        written = await cdnPool.CDNClient.DownloadDepotChunkAsync(
                            depot.DepotId,
                            chunk,
                            connection,
                            chunkBuffer,
                            depot.DepotKey,
                            cdnPool.ProxyServer,
                            cdnToken).ConfigureAwait(false);

                        cdnPool.ReturnConnection(connection);

                        break;
                    }
                    catch (TaskCanceledException)
                    {
                        transferToken.ThrowIfCancellationRequested();
                        Console.WriteLine("Connection timeout downloading chunk {0}", chunkID);
                        cdnPool.ReturnBrokenConnection(connection);
                    }
                    catch (SteamKitWebRequestException e)
                    {
                        // If the CDN returned 403, attempt to get a cdn auth if we didn't yet,
                        // if auth task already exists, make sure it didn't complete yet, so that it gets awaited above
                        if (e.StatusCode == HttpStatusCode.Forbidden &&
                            (!steam3.CDNAuthTokens.TryGetValue((depot.DepotId, connection.Host), out var authTokenCallbackPromise) || !authTokenCallbackPromise.Task.IsCompleted))
                        {
                            await steam3.RequestCDNAuthToken(depot.AppId, depot.DepotId, connection);

                            cdnPool.ReturnConnection(connection);

                            continue;
                        }

                        cdnPool.ReturnBrokenConnection(connection);

                        if (e.StatusCode == HttpStatusCode.Unauthorized || e.StatusCode == HttpStatusCode.Forbidden)
                        {
                            Console.WriteLine("Encountered {1} for chunk {0}. Aborting.", chunkID, (int)e.StatusCode);
                            break;
                        }

                        Console.WriteLine("Encountered error downloading chunk {0}: {1}", chunkID, e.StatusCode);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception e)
                    {
                        cdnPool.ReturnBrokenConnection(connection);
                        Console.WriteLine("Encountered unexpected error downloading chunk {0}: {1}", chunkID, e.Message);
                    }
                } while (written == 0);

                if (written == 0)
                {
                    Console.WriteLine("Failed to find any server with chunk {0} for depot {1}. Aborting.", chunkID, depot.DepotId);
                    cts.Cancel();
                }

                // A failed sibling cancels queued writes even when SteamKit cannot cancel its active HTTP request.
                transferToken.ThrowIfCancellationRequested();
                if (Config.LowSpace && (written != chunk.UncompressedLength ||
                    !System.Security.Cryptography.SHA1.HashData(chunkBuffer.AsSpan(0, written)).AsSpan().SequenceEqual(chunk.ChunkID)))
                    throw new ContentDownloaderException("Low-space downloaded chunk hash or length mismatch.");

                if (scopedWriter != null)
                {
                    await scopedWriter.WriteAsync(depot.InstallDir, file.FileName, checked((long)file.TotalSize),
                        checked((long)chunk.Offset), chunkBuffer.AsMemory(0, written), fileStreamData.fileLock, transferToken);
                }
                else
                    try
                    {
                        await fileStreamData.fileLock.WaitAsync().ConfigureAwait(false);

                        if (fileStreamData.fileStream == null)
                        {
                            var fileFinalPath = Path.Combine(depot.InstallDir, file.FileName);
                            if (Config.LowSpace) LowSpacePatch.GuardPath(depot.InstallDir, file.FileName);
                            fileStreamData.fileStream = File.Open(fileFinalPath, FileMode.Open);
                            if (Config.LowSpace) LowSpacePatch.RequireSingleLink(fileStreamData.fileStream);
                        }

                        fileStreamData.fileStream.Seek((long)chunk.Offset, SeekOrigin.Begin);
                        await fileStreamData.fileStream.WriteAsync(chunkBuffer.AsMemory(0, written), cts.Token);
                    }
                    finally
                    {
                        fileStreamData.fileLock.Release();
                    }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunkBuffer);
            }

            var remainingChunks = Interlocked.Decrement(ref fileStreamData.chunksToDownload);
            if (remainingChunks == 0 && scopedWriter == null)
            {
                if (Config.LowSpace) fileStreamData.fileStream?.Flush(true);
                fileStreamData.fileStream?.Dispose();
                fileStreamData.fileLock.Dispose();
            }

            ulong sizeDownloaded = 0;
            lock (depotDownloadCounter)
            {
                sizeDownloaded = depotDownloadCounter.sizeDownloaded + (ulong)written;
                depotDownloadCounter.sizeDownloaded = sizeDownloaded;
                depotDownloadCounter.depotBytesCompressed += chunk.CompressedLength;
                depotDownloadCounter.depotBytesUncompressed += chunk.UncompressedLength;
            }

            lock (downloadCounter)
            {
                downloadCounter.totalBytesCompressed += chunk.CompressedLength;
                downloadCounter.totalBytesUncompressed += chunk.UncompressedLength;

                Ansi.Progress(downloadCounter.totalBytesUncompressed, downloadCounter.completeDownloadSize);
            }

            if (remainingChunks == 0)
            {
                var fileFinalPath = Path.Combine(depot.InstallDir, file.FileName);
                Console.WriteLine("{0,6:#00.00}% {1}", (sizeDownloaded / (float)depotDownloadCounter.completeDownloadSize) * 100.0f, fileFinalPath);
            }
        }

        class ChunkIdComparer : IEqualityComparer<byte[]>
        {
            public bool Equals(byte[] x, byte[] y)
            {
                if (ReferenceEquals(x, y)) return true;
                if (x == null || y == null) return false;
                return x.SequenceEqual(y);
            }

            public int GetHashCode(byte[] obj)
            {
                ArgumentNullException.ThrowIfNull(obj);

                // ChunkID is SHA-1, so we can just use the first 4 bytes
                return BitConverter.ToInt32(obj, 0);
            }
        }

        static void DumpManifestToTextFile(DepotDownloadInfo depot, DepotManifest manifest)
        {
            var txtManifest = Path.Combine(depot.InstallDir, $"manifest_{depot.DepotId}_{depot.ManifestId}.txt");
            using var sw = new StreamWriter(txtManifest);

            sw.WriteLine($"Content Manifest for Depot {depot.DepotId} ");
            sw.WriteLine();
            sw.WriteLine($"Manifest ID / date     : {depot.ManifestId} / {manifest.CreationTime} ");

            var uniqueChunks = new HashSet<byte[]>(new ChunkIdComparer());

            foreach (var file in manifest.Files)
            {
                foreach (var chunk in file.Chunks)
                {
                    uniqueChunks.Add(chunk.ChunkID);
                }
            }

            sw.WriteLine($"Total number of files  : {manifest.Files.Count} ");
            sw.WriteLine($"Total number of chunks : {uniqueChunks.Count} ");
            sw.WriteLine($"Total bytes on disk    : {manifest.TotalUncompressedSize} ");
            sw.WriteLine($"Total bytes compressed : {manifest.TotalCompressedSize} ");
            sw.WriteLine();
            sw.WriteLine();
            sw.WriteLine("          Size Chunks File SHA                                 Flags Name");

            foreach (var file in manifest.Files)
            {
                var sha1Hash = Convert.ToHexString(file.FileHash).ToLower();
                sw.WriteLine($"{file.TotalSize,14:d} {file.Chunks.Count,6:d} {sha1Hash} {(int)file.Flags,5:x} {file.FileName}");
            }
        }
    }
}

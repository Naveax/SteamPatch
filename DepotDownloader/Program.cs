// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SteamKit2;
using SteamKit2.CDN;

namespace DepotDownloader
{
    class Program
    {
        private static bool[] consumedArgs;

        static async Task<int> Main(string[] args)
        {
#if STEAMPATCH_DESKTOP
            if (args.Length == 0 || (args.Length == 1 && args[0] == "--desktop-selftest"))
                return DesktopApp.Run(args.Length != 0);
            if (args.Length == 1 && args[0] == "--desktop-session-selftest") return DesktopSession.SelfTest();
            if (args.Length > 0 && args[0] == "--desktop-worker")
            {
                DesktopProtocol.Worker = true;
                args = args.Skip(1).ToArray();
                if (args.Length > 0 && args[0] == "--desktop-session")
                {
                    DesktopProtocol.Persistent = true;
                    args = args.Skip(1).ToArray();
                }
                if (args.Length == 1 && args[0] == "--desktop-protocol-selftest")
                {
                    using var generator = new QRCoder.QRCodeGenerator();
                    using var data = generator.CreateQrCode("https://example.invalid/steampatch-selftest", QRCoder.QRCodeGenerator.ECCLevel.L);
                    using var png = new QRCoder.PngByteQRCode(data);
                    Console.WriteLine("STEAMPATCH_UI_QR " + Convert.ToBase64String(png.GetGraphic(6)));
                    Console.WriteLine("STEAMPATCH_UI_AUTH_OK");
                    return 0;
                }
            }
#endif
#if STEAMPATCH_DESKTOP
            using var desktopAccountLock = DesktopProtocol.Persistent ? DesktopSession.Lock() : null;
            if (DesktopProtocol.Persistent && args.Length == 1 && args[0] == "--desktop-forget")
            {
                DesktopSession.Forget();
                return 0;
            }
            if (DesktopProtocol.Persistent && args.Length == 1 && args[0] is "--desktop-login" or "--desktop-scan" or "--desktop-scan-login")
            {
                AccountSettingsStore.LoadFromFile("steampatch-account-v1.dpapi", false);
                try
                {
                    if (!DesktopSession.Connect(args[0] is "--desktop-login" or "--desktop-scan-login")) return 1;
                    if (args[0] is "--desktop-scan" or "--desktop-scan-login") await ContentDownloader.ScanDesktopUpdates().ConfigureAwait(false);
                    return 0;
                }
                finally { ContentDownloader.ShutdownSteam3(); }
            }
#endif
            if (args.Length == 2 && args[0] == "--fixture-batch")
            {
                try { return await FixtureBatch.Run(args[1]).ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or ArgumentException) { Console.Error.WriteLine(e.Message); return 1; }
            }
            if (args.Length == 1 && args[0] == "--native-steam-selftest") return await NativeSteamUpdate.SelfTest();
            if (args.Length == 1 && args[0] == "--obsolete-plan-selftest") return ObsoletePlan.SelfTest();
            if (args.Length == 1 && args[0] == "--overlay-equivalence-selftest") return LabOverlay.EquivalenceSelfTest();
            if (args.Length == 1 && args[0] == "--steam-lifecycle")
                return SteamLifecycleStatus.Report(SteamLibrary.DefaultRoot());
            if (args.Length == 2 && args[0] == "--steam-lifecycle-fixture")
            {
                Console.WriteLine("STEAMPATCH_LIFECYCLE " + System.Text.Json.JsonSerializer.Serialize(SteamLifecycleStatus.Inspect(args[1], () => true)));
                return 0;
            }
            if (args.Length == 2 && args[0] == "--capture-client-evidence")
            {
                try
                {
                    Console.WriteLine("STEAMPATCH_CLIENT_CURSOR " + System.Text.Json.JsonSerializer.Serialize(
                        SteamClientEvidence.Capture(Path.Combine(args[1], "logs", "content_log.txt"))));
                    return 0;
                }
                catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException) { Console.Error.WriteLine(e.Message); return 1; }
            }
            if (args.Length > 0 && args[0] is "--observe-client-evidence" or "--inspect-client-history")
            {
                try { return SteamInstalledReadback.ObserveClient(args, args[0] == "--inspect-client-history"); }
                catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or System.Text.Json.JsonException) { Console.Error.WriteLine(e.Message); return 1; }
            }
            if (args.Length > 0 && args[0] == "--verify-installed-metadata")
            {
                try { return SteamInstalledReadback.Inspect(args); }
                catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException) { Console.Error.WriteLine(e.Message); return 1; }
            }
            if (args.Length == 5 && args[0] == "--library-delivery-boundary-test")
            {
                try
                {
                    if (!uint.TryParse(args[2], out var fixtureApp) || args[4] is not ("before-replace" or "after-replace")) return 1;
                    var library = LibraryDelivery.RequireFixture(args[1], fixtureApp, args[3]);
                    var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
                    var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    if (!string.Equals(Path.GetDirectoryName(library), temp, comparison) ||
                       !Path.GetFileName(library).StartsWith("SteamPatch-library-delivery-", StringComparison.Ordinal))
                        return 1;
                    return LibraryDelivery.DeliverFixture(library, fixtureApp, args[3], fixtureCheckpoint: point =>
                    {
                        if (point == args[4])
                        {
                            Console.WriteLine("LIBRARY_DELIVERY_BOUNDARY " + point);
                            Console.Out.Flush();
                            Environment.Exit(86);
                        }
                    });
                }
                catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException) { Console.Error.WriteLine(e.Message); return 1; }
            }
            if (args.Length == 2 && args[0] == "--library-relocation-run")
            {
                try
                {
                    var entry = System.Text.Json.JsonSerializer.Deserialize<FixtureBatch.Entry>(HandoffCommit.ReadProtected(args[1]));
                    if (entry == null || entry.Depots == null) return 1;
                    var lib = LibraryDelivery.RequireFixture(entry.Library, entry.App, entry.Original);
                    var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
                    var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    if (!string.Equals(Path.GetDirectoryName(lib), temp, comparison) ||
                       !Path.GetFileName(lib).StartsWith("SteamPatch-library-delivery-", StringComparison.Ordinal)) return 1;
                    using var relocation = new LibraryRelocation(lib, entry.App, entry.Original);
                    await relocation.RunFixture(entry).ConfigureAwait(false);
                    return 0;
                }
                catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or System.Text.Json.JsonException) { Console.Error.WriteLine(e.Message); return 1; }
            }
            if (args.Length == 5 && args[0] == "--library-relocation-fixture")
            {
                try
                {
                    if (!uint.TryParse(args[2], out var app) || args[4] is not ("park" or "restore")) return 1;
                    using var relocation = new LibraryRelocation(args[1], app, args[3]);
                    if (args[4] == "park") relocation.Park(); else relocation.Restore();
                    return 0;
                }
                catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException) { Console.Error.WriteLine(e.Message); return 1; }
            }
            if (args.Length > 0 && args[0] == "--library-delivery-fixture")
            {
                if (args.Length != 4 || !uint.TryParse(args[2], out var deliveryApp)) return 1;
                try { return LibraryDelivery.DeliverFixture(args[1], deliveryApp, args[3]); }
                catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException) { Console.Error.WriteLine(e.Message); return 1; }
            }
            if (args.Length > 0 && args[0] == "--lab-verify-handoff")
            {
                if (args.Length != 4 || !uint.TryParse(args[2], out var auditApp) || auditApp == 0) return 1;
                try { return LabAudit.Verify(args[1], auditApp, args[3]); }
                catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
            }
            if (args.Length > 0 && args[0] == "--lab-check-overlay")
            {
                if (args.Length != 4 || !uint.TryParse(args[2], out var overlayApp) || overlayApp == 0) return 1;
                try { return LabOverlay.Inspect(args[1], overlayApp, args[3]); }
                catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
            }
            if (args.Length > 0 && args[0] == "--live-preflight")
            {
                if (args.Length != 2 || !uint.TryParse(args[1], out var inspectApp) || inspectApp == 0) return 1;
                try { return LivePreflight.Inspect(inspectApp, SteamLibrary.DefaultRoot()); }
                catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
            }
            if (args.Length > 0 && args[0] == "--prepare-installed-copy")
            {
                if (args.Length != 3 || !uint.TryParse(args[1], out var copyApp) || copyApp == 0) return 1;
                try { return LabCopy.Prepare(copyApp, args[2]); }
                catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
            }
            if (args.Length > 0 && args[0] == "--lab-recover-handoff")
            {
                if (args.Length != 4 || !uint.TryParse(args[2], out var recoverApp) || recoverApp == 0) return 1;
                try
                {
                    var root = Path.GetFullPath(args[1]);
                    if (!File.Exists(Path.Combine(root, ".steampatch-lab")) || root.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p.Equals("steamapps", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("Marked isolated lab required.");
                    LowSpacePatch.GuardPath(root, "probe");
                    var lockPath = Path.Combine(root, ".steampatch-lock");
                    LowSpacePatch.GuardMetadata(lockPath);
                    using var held = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    LowSpacePatch.RequireSingleLink(held);
                    HandoffWitness.RecoverCommitted(Path.Combine(root, ".DepotDownloader"), recoverApp, args[3]);
                    Console.WriteLine("HANDOFF_CLEANUP_RECOVERY_PASS");
                    return 0;
                }
                catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; }
            }
            if (args.Length > 0 && args[0] == "--lab-finalize")
            {
                if (args.Length != 5 || !uint.TryParse(args[2], out var app) || !ulong.TryParse(args[3], out var build)) return 1;
                try { return LabHandoff.Finalize(args[1], app, build, args[4]); }
                catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
            }

            if (args.Length > 0 && args[0] == "--list-installed")
            {
                if (args.Length > 2) return 1;
                return SteamLibrary.List(args.Length == 2 ? args[1] : SteamLibrary.DefaultRoot());
            }

            if (args.Length == 0)
            {
                PrintVersion();
                PrintUsage();

                if (OperatingSystem.IsWindowsVersionAtLeast(5, 0))
                {
                    PlatformUtilities.VerifyConsoleLaunch();
                }

                return 0;
            }

            Ansi.Init();

            DebugLog.Enabled = false;



            #region Common Options

            // Not using HasParameter because it is case insensitive
            if (args.Length == 1 && (args[0] == "-V" || args[0] == "--version"))
            {
                PrintVersion(true);
                return 0;
            }

            consumedArgs = new bool[args.Length];

            if (HasParameter(args, "-debug"))
            {
                PrintVersion(true);

                DebugLog.Enabled = true;
                DebugLog.AddListener((category, message) =>
                {
                    Console.WriteLine("[{0}] {1}", category, message);
                });

                var httpEventListener = new HttpDiagnosticEventListener();
            }

            var username = GetParameter<string>(args, "-username") ?? GetParameter<string>(args, "-user");
            var password = GetParameter<string>(args, "-password") ?? GetParameter<string>(args, "-pass");
            ContentDownloader.Config.RememberPassword = HasParameter(args, "-remember-password");
            if (ContentDownloader.Config.RememberPassword && !OperatingSystem.IsWindows())
            {
                Console.Error.WriteLine("Persistent login is not supported on this platform; use an ephemeral QR or credential session.");
                return 1;
            }
            AccountSettingsStore.LoadFromFile("steampatch-account-v1.dpapi", ContentDownloader.Config.RememberPassword);
            ContentDownloader.Config.UseQrCode = HasParameter(args, "-qr");
            ContentDownloader.Config.SkipAppConfirmation = HasParameter(args, "-no-mobile");

            if (username == null)
            {
                if (ContentDownloader.Config.RememberPassword && !ContentDownloader.Config.UseQrCode)
                {
                    Console.WriteLine("Error: -remember-password can not be used without -username or -qr.");
                    return 1;
                }
            }
            else if (ContentDownloader.Config.UseQrCode)
            {
                Console.WriteLine("Error: -qr can not be used with -username.");
                return 1;
            }

            ContentDownloader.Config.DownloadManifestOnly = HasParameter(args, "-manifest-only");

            var cellId = GetParameter(args, "-cellid", -1);
            if (cellId == -1)
            {
                cellId = 0;
            }

            ContentDownloader.Config.CellID = cellId;

            var fileList = GetParameter<string>(args, "-filelist");

            if (fileList != null)
            {
                const string RegexPrefix = "regex:";

                try
                {
                    ContentDownloader.Config.UsingFileList = true;
                    ContentDownloader.Config.FilesToDownload = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    ContentDownloader.Config.FilesToDownloadRegex = [];

                    var files = await File.ReadAllLinesAsync(fileList);

                    foreach (var fileEntry in files)
                    {
                        if (string.IsNullOrWhiteSpace(fileEntry))
                        {
                            continue;
                        }

                        if (fileEntry.StartsWith(RegexPrefix))
                        {
                            var rgx = new Regex(fileEntry[RegexPrefix.Length..], RegexOptions.Compiled | RegexOptions.IgnoreCase);
                            ContentDownloader.Config.FilesToDownloadRegex.Add(rgx);
                        }
                        else
                        {
                            ContentDownloader.Config.FilesToDownload.Add(fileEntry.Replace('\\', '/'));
                        }
                    }

                    Console.WriteLine("Using filelist: '{0}'.", fileList);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Warning: Unable to load filelist: {0}", ex);
                }
            }

            ContentDownloader.Config.InstallDirectory = GetParameter<string>(args, "-dir");
            var planInstalled = HasParameter(args, "-plan-installed");
            ContentDownloader.Config.UpdateCurrentLab = HasParameter(args, "-lab-update-current");
            var finalizeCurrent = HasParameter(args, "-lab-finalize-current");
            if (finalizeCurrent && ContentDownloader.Config.UpdateCurrentLab)
            {
                Console.Error.WriteLine("Choose one current lab operation.");
                return 1;
            }
            ContentDownloader.Config.CurrentHandoffDigest = GetParameter<string>(args, ContentDownloader.Config.UpdateCurrentLab ? "-lab-update-current" : "-lab-finalize-current");
            if ((finalizeCurrent || ContentDownloader.Config.UpdateCurrentLab) &&
                (ContentDownloader.Config.CurrentHandoffDigest == null || ContentDownloader.Config.CurrentHandoffDigest.Length != 64 ||
                !ContentDownloader.Config.CurrentHandoffDigest.All(Uri.IsHexDigit) || planInstalled ||
                HasParameter(args, "-plan-only") || HasParameter(args, "-low-space") ||
                (!ContentDownloader.Config.UpdateCurrentLab && HasParameter(args, "-steam-source")) ||
                HasParameter(args, "-use-lancache") || HasParameter(args, "-manifest")))
            {
                Console.Error.WriteLine("Current handoff requires only an exact copied ACF digest and current public depots in a marked lab.");
                return 1;
            }
            ContentDownloader.Config.PlanOnly = HasParameter(args, "-plan-only") || planInstalled || finalizeCurrent;
            ContentDownloader.Config.LowSpace = HasParameter(args, "-low-space") || ContentDownloader.Config.PlanOnly || ContentDownloader.Config.UpdateCurrentLab;
            if (HasParameter(args, "-fixture-library-delivery"))
            {
                ContentDownloader.Config.DeliveryFixtureLibrary = GetParameter<string>(args, "-fixture-library-delivery");
                if (!ContentDownloader.Config.UpdateCurrentLab || string.IsNullOrWhiteSpace(ContentDownloader.Config.DeliveryFixtureLibrary))
                    return 1;
            }
            if (HasParameter(args, "-fixture-expected-target"))
            {
                if (!ContentDownloader.Config.UpdateCurrentLab) return 1;
                try { ContentDownloader.Config.FixtureExpectedTarget = FixtureBatch.ReadTarget(GetParameter<string>(args, "-fixture-expected-target")); }
                catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException or ArgumentException) { Console.Error.WriteLine("Invalid fixture target."); return 1; }
            }
            if ((ContentDownloader.Config.PlanOnly || ContentDownloader.Config.UpdateCurrentLab) && ContentDownloader.Config.RememberPassword)
            {
                Console.Error.WriteLine("Plan-only does not allow persistent credentials.");
                return 1;
            }
            ContentDownloader.Config.SteamSource = GetParameter<uint>(args, "-steam-source", 0);

            if (ContentDownloader.Config.LowSpace)
            {
                if (ContentDownloader.Config.UsingFileList || ContentDownloader.Config.DownloadManifestOnly)
                {
                    Console.Error.WriteLine("Low-space transactions require a complete depot, without -filelist or -manifest-only.");
                    return 1;
                }
                var dir = ContentDownloader.Config.InstallDirectory;
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) ||
                    !File.Exists(Path.Combine(dir, ".steampatch-lab")) ||
                    Path.GetFullPath(dir).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        .Any(p => p.Equals("steamapps", StringComparison.OrdinalIgnoreCase)))
                {
                    Console.Error.WriteLine("-low-space requires an isolated -dir with a .steampatch-lab marker, outside steamapps.");
                    return 1;
                }
            }

            if (ContentDownloader.Config.LowSpace)
            {
                LowSpacePatch.GuardPath(ContentDownloader.Config.InstallDirectory, "steampatch-probe");
                LowSpacePatch.GuardMetadata(Path.Combine(ContentDownloader.Config.InstallDirectory, ".DepotDownloader"));
                LowSpacePatch.GuardMetadata(Path.Combine(ContentDownloader.Config.InstallDirectory, ".DepotDownloader", "depot.config"));
                var lockPath = Path.Combine(ContentDownloader.Config.InstallDirectory, ".steampatch-lock");
                if (File.Exists(lockPath) && (File.GetAttributes(lockPath) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Unsafe lock path.");
            }
            using var patchLock = !string.IsNullOrWhiteSpace(ContentDownloader.Config.InstallDirectory) &&
                File.Exists(Path.Combine(ContentDownloader.Config.InstallDirectory, ".steampatch-lab"))
                ? File.Open(Path.Combine(ContentDownloader.Config.InstallDirectory, ".steampatch-lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null;
            if (patchLock != null)
            {
                LowSpacePatch.RequireSingleLink(patchLock);
                if (!ContentDownloader.Config.UpdateCurrentLab)
                {
                    try
                    {
                        var meta = Path.Combine(ContentDownloader.Config.InstallDirectory, ".DepotDownloader");
                        CurrentUpdateReceipt.RequireAbsent(meta);
                        LabOverlay.RequireAbsent(meta);
                        if (HandoffWitness.IsPresent(meta)) throw new InvalidDataException("Pending handoff witness; recover it first.");
                    }
                    catch (Exception e) when (e is IOException || e is InvalidDataException) { Console.Error.WriteLine(e.Message); return 1; }
                }
            }
            ContentDownloader.Config.VerifyAll = HasParameter(args, "-verify-all") || HasParameter(args, "-verify_all") || HasParameter(args, "-validate");

            if (HasParameter(args, "-use-lancache"))
            {
                await Client.DetectLancacheServerAsync();
                if (Client.UseLancacheServer)
                {
                    Console.WriteLine("Detected Lancache server! Downloads will be directed through the Lancache.");

                    // Increasing the number of concurrent downloads when the cache is detected since the downloads will likely
                    // be served much faster than over the internet.  Steam internally has this behavior as well.
                    if (!HasParameter(args, "-max-downloads"))
                    {
                        ContentDownloader.Config.MaxDownloads = 25;
                    }
                }
            }

            ContentDownloader.Config.MaxDownloads = GetParameter(args, "-max-downloads", 8);
            if (ContentDownloader.Config.LowSpace)
            {
                var budgetText = GetParameter<string>(args, "-memory-budget-mib");
                int budget = TransferBudget.AutoMiB(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
                if ((HasParameter(args, "-memory-budget-mib") && (budgetText == null || !int.TryParse(budgetText, out budget) || budget < 64 || budget > 1024)) ||
                    ContentDownloader.Config.MaxDownloads < 1 || ContentDownloader.Config.MaxDownloads > 64)
                {
                    Console.Error.WriteLine("Low-space requires memory budget 64-1024 MiB and max-downloads 1-64.");
                    return 1;
                }
                ContentDownloader.Config.MemoryBudgetMiB = budget;
                if (HasParameter(args, "-space-limit-mib"))
                {
                    var capText = GetParameter<string>(args, "-space-limit-mib");
                    if (!long.TryParse(capText, out long cap) || cap < 0 || cap > long.MaxValue / (1024 * 1024))
                    {
                        Console.Error.WriteLine("Invalid -space-limit-mib; use nonnegative integer MiB.");
                        return 1;
                    }
                    ContentDownloader.Config.FreeSpaceCapBytes = cap * 1024 * 1024;
                }
            }
            ContentDownloader.Config.LoginID = HasParameter(args, "-loginid") ? GetParameter<uint>(args, "-loginid") : null;

            #endregion

            var appId = GetParameter(args, "-app", ContentDownloader.INVALID_APP_ID);
            if (appId == ContentDownloader.INVALID_APP_ID)
            {
                Console.WriteLine("Error: -app not specified!");
                return 1;
            }

            var pubFile = GetParameter(args, "-pubfile", ContentDownloader.INVALID_MANIFEST_ID);
            var ugcId = GetParameter(args, "-ugc", ContentDownloader.INVALID_MANIFEST_ID);
            if (ContentDownloader.Config.LowSpace && (pubFile != ContentDownloader.INVALID_MANIFEST_ID || ugcId != ContentDownloader.INVALID_MANIFEST_ID))
            {
                Console.Error.WriteLine("Low-space and plan-only require app depots, not Workshop or web downloads.");
                return 1;
            }
            if (pubFile != ContentDownloader.INVALID_MANIFEST_ID)
            {
                #region Pubfile Downloading

                PrintUnconsumedArgs(args);

                if (InitializeSteam(username, password))
                {
                    try
                    {
                        await ContentDownloader.DownloadPubfileAsync(appId, pubFile).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (
                        ex is ContentDownloaderException
                        || ex is OperationCanceledException)
                    {
                        Console.WriteLine(ex.Message);
                        return 1;
                    }
                    catch (Exception e)
                    {
                        Console.WriteLine("Download failed to due to an unhandled exception: {0}", e.Message);
                        throw;
                    }
                    finally
                    {
                        ContentDownloader.ShutdownSteam3();
                    }
                }
                else
                {
                    Console.WriteLine("Error: InitializeSteam failed");
                    return 1;
                }

                #endregion
            }
            else if (ugcId != ContentDownloader.INVALID_MANIFEST_ID)
            {
                #region UGC Downloading

                PrintUnconsumedArgs(args);

                if (InitializeSteam(username, password))
                {
                    try
                    {
                        await ContentDownloader.DownloadUGCAsync(appId, ugcId).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (
                        ex is ContentDownloaderException
                        || ex is OperationCanceledException)
                    {
                        Console.WriteLine(ex.Message);
                        return 1;
                    }
                    catch (Exception e)
                    {
                        Console.WriteLine("Download failed to due to an unhandled exception: {0}", e.Message);
                        throw;
                    }
                    finally
                    {
                        ContentDownloader.ShutdownSteam3();
                    }
                }
                else
                {
                    Console.WriteLine("Error: InitializeSteam failed");
                    return 1;
                }

                #endregion
            }
            else
            {
                #region App downloading

                SteamLibrary.InstalledGame installedGame = null;
                if (planInstalled)
                {
                    var matches = SteamLibrary.Discover(SteamLibrary.DefaultRoot()).Where(g => g.AppId == appId && Directory.Exists(g.Directory) && g.Depots.Count > 0).ToArray();
                    if (matches.Length != 1 || !Directory.Exists(matches[0].Directory) || matches[0].Depots.Count == 0)
                    {
                        Console.Error.WriteLine("Installed app must have a unique existing game folder and installed depot set.");
                        return 1;
                    }
                    installedGame = matches[0];
                    LowSpacePatch.GuardPath(installedGame.Directory, "steampatch-probe");
                    ContentDownloader.Config.PlanSourceDirectory = installedGame.Directory;
                    ContentDownloader.Config.PlanSourceAcf = Path.Combine(installedGame.Library, "steamapps", $"appmanifest_{appId}.acf");
                    ContentDownloader.Config.PlanOriginalAcf = HandoffCommit.ReadProtected(ContentDownloader.Config.PlanSourceAcf);
                    InstalledPlanBinding.Validate(ContentDownloader.Config.PlanOriginalAcf, installedGame);
                    if (HasParameter(args, "-installed-expected-target"))
                    {
                        var e = System.Text.Json.JsonSerializer.Deserialize<FixtureBatch.Entry>(GetParameter<string>(args, "-installed-expected-target"));
                        if (e == null || e.App != appId || e.Depots == null) return 1;
                        ContentDownloader.Config.PlanExpectedTarget = new PublicBuildBinding(e.App, e.Build, e.Depots);
                    }
                    ContentDownloader.Config.PlanInstalledBuild = installedGame.BuildId;
                    ContentDownloader.Config.PlanInstalledDepots = installedGame.Depots;
                    Console.WriteLine("Installed app planning: read-only source, metadata stays in the isolated -dir.");
                }
                var branch = GetParameter<string>(args, "-branch") ?? GetParameter<string>(args, "-beta") ?? installedGame?.Branch ?? ContentDownloader.DEFAULT_BRANCH;
                ContentDownloader.Config.BetaPassword = GetParameter<string>(args, "-branchpassword") ?? GetParameter<string>(args, "-betapassword");

                if (!string.IsNullOrEmpty(ContentDownloader.Config.BetaPassword) && string.IsNullOrEmpty(branch))
                {
                    Console.WriteLine("Error: Cannot specify -branchpassword when -branch is not specified.");
                    return 1;
                }

                ContentDownloader.Config.DownloadAllPlatforms = HasParameter(args, "-all-platforms");

                var os = GetParameter<string>(args, "-os");

                if (ContentDownloader.Config.DownloadAllPlatforms && !string.IsNullOrEmpty(os))
                {
                    Console.WriteLine("Error: Cannot specify -os when -all-platforms is specified.");
                    return 1;
                }

                ContentDownloader.Config.DownloadAllArchs = HasParameter(args, "-all-archs");

                var arch = GetParameter<string>(args, "-osarch");

                if (ContentDownloader.Config.DownloadAllArchs && !string.IsNullOrEmpty(arch))
                {
                    Console.WriteLine("Error: Cannot specify -osarch when -all-archs is specified.");
                    return 1;
                }

                ContentDownloader.Config.DownloadAllLanguages = HasParameter(args, "-all-languages");
                var language = GetParameter<string>(args, "-language");

                if (ContentDownloader.Config.DownloadAllLanguages && !string.IsNullOrEmpty(language))
                {
                    Console.WriteLine("Error: Cannot specify -language when -all-languages is specified.");
                    return 1;
                }

                var lv = HasParameter(args, "-lowviolence");

                var depotManifestIds = new List<(uint, ulong)>();
                var isUGC = false;

                var depotIdList = GetParameterList<uint>(args, "-depot");
                var manifestIdList = GetParameterList<ulong>(args, "-manifest");
                if (ContentDownloader.Config.CurrentHandoffDigest != null &&
                    (depotIdList.Count == 0 || depotIdList.Distinct().Count() != depotIdList.Count ||
                    !string.Equals(branch, ContentDownloader.DEFAULT_BRANCH, StringComparison.OrdinalIgnoreCase) ||
                    !string.IsNullOrEmpty(ContentDownloader.Config.BetaPassword)))
                {
                    Console.Error.WriteLine("Current handoff requires explicit unique public-branch depots.");
                    return 1;
                }
                if (installedGame != null)
                {
                    if (depotIdList.Count == 0 && manifestIdList.Count == 0)
                        depotIdList.AddRange(installedGame.Depots.Keys.OrderBy(id => id));
                    if (depotIdList.Count == 0 || depotIdList.Any(id => !installedGame.Depots.ContainsKey(id)))
                    {
                        Console.Error.WriteLine("Installed planning accepts only depots in the installed app record.");
                        return 1;
                    }
                }
                if (planInstalled && (manifestIdList.Count != 0 || depotIdList.Count != installedGame.Depots.Count ||
                    depotIdList.Distinct().Count() != depotIdList.Count || !string.Equals(branch, ContentDownloader.DEFAULT_BRANCH, StringComparison.OrdinalIgnoreCase)))
                {
                    Console.Error.WriteLine("Installed planning requires the entire current public depot set.");
                    return 1;
                }
                if (manifestIdList.Count > 0)
                {
                    if (depotIdList.Count != manifestIdList.Count)
                    {
                        Console.WriteLine("Error: -manifest requires one id for every -depot specified");
                        return 1;
                    }

                    var zippedDepotManifest = depotIdList.Zip(manifestIdList, (depotId, manifestId) => (depotId, manifestId));
                    depotManifestIds.AddRange(zippedDepotManifest);
                }
                else
                {
                    depotManifestIds.AddRange(depotIdList.Select(depotId => (depotId, ContentDownloader.INVALID_MANIFEST_ID)));
                }

                if (ContentDownloader.Config.UpdateCurrentLab)
                {
                    try
                    {
                        if (ContentDownloader.Config.SteamSource != 0 && ContentDownloader.Config.SteamSource != appId)
                            throw new InvalidDataException("Steam source must match copied app.");
                        if (ContentDownloader.Config.DeliveryFixtureLibrary != null)
                            ContentDownloader.Config.DeliveryFixtureResume = LibraryDelivery.ValidateBeforeUpdate(ContentDownloader.Config.DeliveryFixtureLibrary, ContentDownloader.Config.InstallDirectory, appId, ContentDownloader.Config.CurrentHandoffDigest);
                        if (!ContentDownloader.Config.DeliveryFixtureResume)
                            LabHandoff.ValidateOriginal(ContentDownloader.Config.InstallDirectory, appId, ContentDownloader.Config.CurrentHandoffDigest, depotIdList);
                    }
                    catch (Exception ex) when (ex is IOException || ex is InvalidDataException)
                    {
                        Console.Error.WriteLine(ex.Message);
                        return 1;
                    }
                }
                PrintUnconsumedArgs(args);

                if (InitializeSteam(username, password))
                {
                    try
                    {
                        await ContentDownloader.DownloadAppAsync(appId, depotManifestIds, branch, os, arch, language, lv, isUGC).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (
                        ex is ContentDownloaderException
                        || ex is OperationCanceledException
                        || (ContentDownloader.Config.CurrentHandoffDigest != null && (ex is InvalidDataException || ex is IOException)))
                    {
                        Console.WriteLine(ex.Message);
                        return 1;
                    }
                    catch (Exception e)
                    {
                        Console.WriteLine("Download failed to due to an unhandled exception: {0}", e.Message);
                        throw;
                    }
                    finally
                    {
                        ContentDownloader.ShutdownSteam3();
                    }
                }
                else
                {
                    Console.WriteLine("Error: InitializeSteam failed");
                    return 1;
                }

                #endregion
            }

            return 0;
        }

        static bool InitializeSteam(string username, string password)
        {
#if STEAMPATCH_DESKTOP
            if (DesktopProtocol.Persistent) return DesktopSession.Connect(false);
#endif
            if (!ContentDownloader.Config.UseQrCode)
            {
                if (username != null && password == null && (!ContentDownloader.Config.RememberPassword || !AccountSettingsStore.Instance.LoginTokens.ContainsKey(username)))
                {
                    if (AccountSettingsStore.Instance.LoginTokens.ContainsKey(username))
                    {
                        Console.WriteLine($"Account \"{username}\" has stored credentials. Did you forget to specify -remember-password?");
                    }

                    do
                    {
                        Console.Write("Enter account password for \"{0}\": ", username);
                        if (Console.IsInputRedirected)
                        {
                            password = Console.ReadLine();
                        }
                        else
                        {
                            // Avoid console echoing of password
                            password = Util.ReadPassword();
                        }

                        Console.WriteLine();
                    } while (string.Empty == password);
                }
                else if (username == null)
                {
                    Console.WriteLine("No username given. Using anonymous account with dedicated server subscription.");
                }
            }

            if (!string.IsNullOrEmpty(password))
            {
                const int MAX_PASSWORD_SIZE = 64;

                if (password.Length > MAX_PASSWORD_SIZE)
                {
                    Console.Error.WriteLine($"Warning: Password is longer than {MAX_PASSWORD_SIZE} characters, which is not supported by Steam.");
                }

                if (!password.All(char.IsAscii))
                {
                    Console.Error.WriteLine("Warning: Password contains non-ASCII characters, which is not supported by Steam.");
                }
            }

            return ContentDownloader.InitializeSteam3(username, password);
        }

        static int IndexOfParam(string[] args, string param)
        {
            for (var x = 0; x < args.Length; ++x)
            {
                if (args[x].Equals(param, StringComparison.OrdinalIgnoreCase))
                {
                    consumedArgs[x] = true;
                    return x;
                }
            }

            return -1;
        }

        static bool HasParameter(string[] args, string param)
        {
            return IndexOfParam(args, param) > -1;
        }

        static T GetParameter<T>(string[] args, string param, T defaultValue = default) where T : IParsable<T>
        {
            var index = IndexOfParam(args, param);

            if (index == -1 || index == (args.Length - 1))
                return defaultValue;

            var strParam = args[index + 1];

            consumedArgs[index + 1] = true;
            return T.Parse(strParam, CultureInfo.InvariantCulture);
        }

        static List<T> GetParameterList<T>(string[] args, string param) where T : IParsable<T>
        {
            var list = new List<T>();
            var index = IndexOfParam(args, param);

            if (index == -1 || index == (args.Length - 1))
                return list;

            index++;

            while (index < args.Length)
            {
                var strParam = args[index];

                if (strParam[0] == '-') break;

                consumedArgs[index] = true;
                list.Add(T.Parse(strParam, CultureInfo.InvariantCulture));

                index++;
            }

            return list;
        }

        static void PrintUnconsumedArgs(string[] args)
        {
            var printError = false;

            for (var index = 0; index < consumedArgs.Length; index++)
            {
                if (!consumedArgs[index])
                {
                    printError = true;
                    Console.Error.WriteLine($"Argument #{index + 1} {args[index]} was not used.");
                }
            }

            if (printError)
            {
                Console.Error.WriteLine("Make sure you specified the arguments correctly. Check --help for correct arguments.");
                Console.Error.WriteLine();
            }
        }

        static void PrintUsage()
        {
            // Do not use tabs to align parameters here because tab size may differ
            Console.WriteLine();
            Console.WriteLine("Usage: downloading one or all depots for an app:");
            Console.WriteLine("       depotdownloader -app <id> [-depot <id> [-manifest <id>]]");
            Console.WriteLine("                       [-username <username> [-password <password>]] [other options]");
            Console.WriteLine();
            Console.WriteLine("Usage: downloading a workshop item using pubfile id");
            Console.WriteLine("       depotdownloader -app <id> -pubfile <id> [-username <username> [-password <password>]]");
            Console.WriteLine("Usage: downloading a workshop item using ugc id");
            Console.WriteLine("       depotdownloader -app <id> -ugc <id> [-username <username> [-password <password>]]");
            Console.WriteLine();
            Console.WriteLine("Parameters:");
            Console.WriteLine("  -app <#>                 - the AppID to download.");
            Console.WriteLine("  -depot <#>               - the DepotID to download.");
            Console.WriteLine("  -manifest <id>           - manifest id of content to download (requires -depot, default: current for branch).");
            Console.WriteLine($"  -branch <branchname>    - download from specified branch if available (default: {ContentDownloader.DEFAULT_BRANCH}).");
            Console.WriteLine("  -branchpassword <pass>   - branch password if applicable.");
            Console.WriteLine("  -all-platforms           - downloads all platform-specific depots when -app is used.");
            Console.WriteLine("  -all-archs               - download all architecture-specific depots when -app is used.");
            Console.WriteLine("  -os <os>                 - the operating system for which to download the game (windows, macos or linux, default: OS the program is currently running on)");
            Console.WriteLine("  -osarch <arch>           - the architecture for which to download the game (32 or 64, default: the host's architecture)");
            Console.WriteLine("  -all-languages           - download all language-specific depots when -app is used.");
            Console.WriteLine("  -language <lang>         - the language for which to download the game (default: english)");
            Console.WriteLine("  -lowviolence             - download low violence depots when -app is used.");
            Console.WriteLine();
            Console.WriteLine("  -ugc <#>                 - the UGC ID to download.");
            Console.WriteLine("  -pubfile <#>             - the PublishedFileId to download. (Will automatically resolve to UGC id)");
            Console.WriteLine();
            Console.WriteLine("  -username <user>         - the username of the account to login to for restricted content.");
            Console.WriteLine("  -password <pass>         - the password of the account to login to for restricted content.");
            Console.WriteLine("  -remember-password       - if set, remember the password for subsequent logins of this user.");
            Console.WriteLine("                             use -username <username> -remember-password as login credentials.");
            Console.WriteLine("  -qr                      - display a login QR code to be scanned with the Steam mobile app");
            Console.WriteLine("  -no-mobile               - prefer entering a 2FA code instead of prompting to accept in the Steam mobile app");
            Console.WriteLine();
            Console.WriteLine("  -dir <installdir>        - the directory in which to place downloaded files.");
            Console.WriteLine("  -filelist <file.txt>     - the name of a local file that contains a list of files to download (from the manifest).");
            Console.WriteLine("                             prefix file path with `regex:` if you want to match with regex. each file path should be on their own line.");
            Console.WriteLine();
            Console.WriteLine("  -validate                - include checksum verification of files already downloaded");
            Console.WriteLine("  -low-space               - EXPERIMENTAL: patch existing files directly; requires isolated -dir");
            Console.WriteLine("  -plan-only               - resolve target and scan local bytes without changing game files");
            Console.WriteLine("  -memory-budget-mib <#>   - estimated transfer working budget, 64-1024 MiB (auto: 64-256)");
            Console.WriteLine("  -space-limit-mib <#>     - optional downward cap on reported available space for low-space planning");
            Console.WriteLine("  -plan-installed          - scan installed Steam app read-only; -dir is isolated metadata workspace");
            Console.WriteLine("  -lab-finalize-current <sha256> - verify fresh public manifests and finalize a copied ACF only");
            Console.WriteLine("  -lab-update-current <sha256> - update isolated copy and finalize copied ACF in one session");
            Console.WriteLine("  -manifest-only           - downloads a human readable manifest for any depots that would be downloaded.");
            Console.WriteLine("  -cellid <#>              - the overridden CellID of the content server to download from.");
            Console.WriteLine("  -max-downloads <#>       - maximum number of chunks to download concurrently. (default: 8).");
            Console.WriteLine("  -loginid <#>             - a unique 32-bit integer Steam LogonID in decimal, required if running multiple instances of DepotDownloader concurrently.");
            Console.WriteLine("  -use-lancache            - forces downloads over the local network via a Lancache instance.");
            Console.WriteLine();
            Console.WriteLine("  -debug                   - enable verbose debug logging.");
            Console.WriteLine("  -V or --version          - print version and runtime.");
        }

        static void PrintVersion(bool printExtra = false)
        {
            var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion;
            Console.WriteLine($"SteamPatch v{version} (based on DepotDownloader)");

            if (!printExtra)
            {
                return;
            }

            Console.WriteLine($"Runtime: {RuntimeInformation.FrameworkDescription} on {RuntimeInformation.OSDescription}");
        }
    }
}

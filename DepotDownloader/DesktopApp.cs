// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.
#if STEAMPATCH_DESKTOP
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DepotDownloader
{
    internal static class DesktopProtocol
    {
        internal static bool Worker { get; set; }
        internal static bool Persistent { get; set; }
    }

    internal sealed class DesktopApp : Form
    {
        static readonly Color Bg = Color.FromArgb(15, 22, 34), PanelColor = Color.FromArgb(24, 35, 51), Edge = Color.FromArgb(42, 57, 76),
            Ink = Color.FromArgb(232, 240, 250), Muted = Color.FromArgb(157, 175, 195), Accent = Color.FromArgb(41, 151, 219);
        readonly DataGridView games = new();
        readonly TextBox search = new();
        readonly Label count = new(), updates = new(), free = new(), detail = new(), status = new(), result = new(), qrText = new();
        readonly PictureBox qr = new();
        Form qrDialog;
        readonly ProgressBar progress = new();
        readonly Button refresh = new(), scan = new(), copy = new(), cancel = new(), login = new(), forget = new(), updateAll = new();
        readonly CheckBox onlyUpdates = new();
        readonly Button plan = new(), resumeNative = new();
        uint planningApp;
        PublicBuildBinding planningTarget;
        bool planReceived;
        long planProgressBytes, planProgressTotal = -1;
        uint planProgressBuild;
        readonly HashSet<uint> available = new();
        readonly Dictionary<uint, PublicBuildBinding> nativeTargets = new();
        CancellationTokenSource nativeCancellation;
        string nativeQueueRoot = NativeSteamReceipt.DefaultRoot();
        readonly Label accountStatus = new();
        bool scanComplete;
        bool receivingScan;
        bool scanProtocolInvalid;
        int scanTotal;
        readonly HashSet<uint> scanSeen = new();
        readonly RichTextBox journal = new();
        readonly Dictionary<uint, string> observations = new();
        List<SteamLibrary.InstalledGame> inventory = [];
        Process worker;
        bool busy;


        bool qrObserved;
        string lastError;

        SteamLibrary.InstalledGame Selected => games.CurrentRow?.Tag as SteamLibrary.InstalledGame;

        internal static int Run(bool selfTest)
        {
            int result = 1;
            var thread = new Thread(() =>
            {
                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    using var app = new DesktopApp();
                    if (selfTest)
                    {
                        app.Shown += async (_, _) =>
                        {
                            try
                            {
                                int discovered = app.inventory.Count;
                                if (discovered == 0)
                                {
                                    app.inventory.Add(new SteamLibrary.InstalledGame(1007, "Fixture game", "", "", 1, new Dictionary<uint, ulong> { { 1004, 1 } }, 4, 1, 0, 0, "public"));
                                    app.ShowGames();
                                }
                                if (app.games.Rows.Count == 0 || app.scan.Text.Length == 0) throw new InvalidOperationException("Desktop inventory smoke failed.");
                                app.search.Text = "zzzz-steampatch-no-match-zzzz";
                                if (app.games.Rows.Count != 0) throw new InvalidOperationException("Search filter failed.");
                                app.search.Clear();
                                if (app.games.Rows.Count != app.inventory.Count) throw new InvalidOperationException("Search restore failed.");
                                if (await app.ExecuteAsync(["--desktop-protocol-selftest"], Path.GetTempPath()) != 0 || !app.qrObserved || app.qrDialog != null ||
                                   !app.journal.Text.Contains("Steam oturumu onaylandı.") || app.journal.Text.Contains("example.invalid"))
                                    throw new InvalidOperationException("Private QR worker protocol smoke failed.");
                                uint fixture = app.inventory[0].AppId;
                                app.HandleLine("STEAMPATCH_UI_SCAN_BEGIN 1");
                                app.HandleLine("STEAMPATCH_UI_UPDATE " + JsonSerializer.Serialize(new { AppId = fixture, Status = "available", TargetBuild = 42u, TargetDepots = new Dictionary<uint, ulong> { { 1004, 123 } } }));
                                app.onlyUpdates.Checked = true;
                                if (app.games.Rows.Count != 1 || app.copy.Enabled || app.updateAll.Enabled) throw new InvalidOperationException("Update filter or mutation gate failed.");
                                app.onlyUpdates.Checked = false;
                                app.HandleLine("STEAMPATCH_UI_SCAN_COMPLETE 1");
                                if (!app.scanComplete || app.scanProtocolInvalid) throw new InvalidOperationException("Complete scan rejected.");
                                if (!app.updateAll.Enabled || !app.copy.Enabled) throw new InvalidOperationException("Native update controls were not enabled after bound scan.");
                                app.scanComplete = false; app.receivingScan = false; app.scanProtocolInvalid = false;
                                app.HandleLine("STEAMPATCH_UI_SCAN_BEGIN 2");
                                app.HandleLine("STEAMPATCH_UI_UPDATE " + JsonSerializer.Serialize(new { AppId = fixture, Status = "unknown" }));
                                if (app.available.Count != 0) throw new InvalidOperationException("Unknown update status promoted.");
                                app.HandleLine("STEAMPATCH_UI_SCAN_COMPLETE 2");
                                if (app.scanComplete || !app.scanProtocolInvalid) throw new InvalidOperationException("Incomplete scan accepted.");
                                app.scanComplete = false; app.receivingScan = false; app.scanProtocolInvalid = false;
                                app.HandleLine("STEAMPATCH_UI_SCAN_BEGIN 2");
                                string record = "STEAMPATCH_UI_UPDATE " + JsonSerializer.Serialize(new { AppId = fixture, Status = "current" });
                                app.HandleLine(record); app.HandleLine(record);
                                app.HandleLine("STEAMPATCH_UI_SCAN_COMPLETE 2");
                                if (app.scanComplete || !app.scanProtocolInvalid) throw new InvalidOperationException("Duplicate scan record accepted.");
                                app.planningApp = fixture;
                                app.planningTarget = new PublicBuildBinding(fixture, 42, new Dictionary<uint, ulong> { { 1004, 123 } });
                                var planRecord = "STEAMPATCH_PLAN " + JsonSerializer.Serialize(new
                                {
                                    AppId = fixture,
                                    TargetBuild = 42u,
                                    InstalledScan = true,
                                    ReadOnly = true,
                                    MutationAuthorized = false,
                                    TargetBytes = 1024L,
                                    SamePositionBytes = 768L,
                                    DownloadUpperBytes = 256L,
                                    AllocationGrowthBytes = 0L,
                                    ReserveBytes = 67108864L,
                                    OldManifestCoverage = 1,
                                    OldManifestRequired = 1,
                                    ObsoleteSpaceCredited = 0L,
                                    ObsoleteFiles = new ObsoletePlan.Result(1, 4, 1, 1, 0, false),
                                    Fits = true,
                                    Depots = new[] { new { DepotId = 1004u, ManifestId = "123" } }
                                });
                                string Progress(long done, long total, uint build = 42) => "STEAMPATCH_PLAN_PROGRESS " +
                                    JsonSerializer.Serialize(new { AppId = fixture, TargetBuild = build, ScannedBytes = done, TotalBytes = total });
                                app.HandleLine(Progress(0, 1024));
                                app.HandleLine(Progress(512, 1024));
                                if (app.progress.Value != 50) throw new InvalidOperationException("Plan progress not measured.");
                                foreach (var invalid in new[] { Progress(511, 1024), Progress(513, 1025), Progress(513, 1024, 43) })
                                {
                                    try { app.HandleLine(invalid); throw new InvalidOperationException("Invalid progress accepted."); }
                                    catch (InvalidDataException) { }
                                }
                                try { app.HandleLine(planRecord); throw new InvalidOperationException("Incomplete plan promoted."); }
                                catch (InvalidDataException) { if (app.planReceived) throw new InvalidOperationException("Incomplete plan state promoted."); }
                                app.HandleLine(Progress(1024, 1024));
                                app.HandleLine(planRecord);
                                Console.WriteLine("DESKTOP_PLAN_PROGRESS_PASS cases=5");
                                if (!app.planReceived || !app.journal.Text.Contains("256 B") || !app.journal.Text.Contains("Eski manifest kapsamı: 1/1")) throw new InvalidOperationException("Plan result smoke failed.");
                                app.planReceived = false;
                                app.planningTarget = new PublicBuildBinding(fixture, 43, new Dictionary<uint, ulong> { { 1004, 123 } });
                                try { app.HandleLine(planRecord); throw new InvalidOperationException("Stale plan accepted."); }
                                catch (InvalidDataException) { if (app.planReceived) throw new InvalidOperationException("Stale plan promoted."); }
                                app.planningApp = 0; app.planningTarget = null;
                                string fixtureQueue = Path.Combine(Path.GetTempPath(), "SteamPatch-resume-ui-" + Guid.NewGuid().ToString("N"));
                                Directory.CreateDirectory(fixtureQueue);
                                string priorRoot = app.nativeQueueRoot;
                                try
                                {
                                    app.nativeQueueRoot = fixtureQueue;
                                    app.scanComplete = false;
                                    app.SelectGame();
                                    if (app.resumeNative.Enabled) throw new InvalidOperationException("Resume enabled without pending receipt.");
                                    string log = Path.Combine(fixtureQueue, "content.log");
                                    File.WriteAllText(log, "fixture\n");
                                    var receipt = NativeSteamReceipt.Begin(fixtureQueue, new PublicBuildBinding(fixture, 42, new Dictionary<uint, ulong> { { 1004, 123 } }), SteamClientEvidence.Capture(log));
                                    app.SelectGame();
                                    if (!app.resumeNative.Enabled || app.copy.Enabled || app.updateAll.Enabled)
                                        throw new InvalidOperationException("Independent native recovery gate differs.");
                                    app.busy = true; app.SelectGame();
                                    if (app.resumeNative.Enabled) throw new InvalidOperationException("Recovery enabled during worker operation.");
                                    app.busy = false;
                                    NativeSteamReceipt.Complete(fixtureQueue, receipt);
                                    app.SelectGame();
                                    if (app.resumeNative.Enabled) throw new InvalidOperationException("Completed recovery still enabled.");
                                    Console.WriteLine("DESKTOP_NATIVE_RESUME_GATE_PASS cases=4");
                                }
                                finally
                                {
                                    app.nativeQueueRoot = priorRoot; app.busy = false;
                                    Directory.Delete(fixtureQueue, true);
                                }
                                Console.WriteLine("STEAMPATCH_DESKTOP_SELFTEST_PASS games=" + discovered + " qrProtocol=PASS updateFilter=PASS installedPlan=PASS");
                                result = 0;
                            }
                            catch (Exception e) { Console.Error.WriteLine(e.Message); }
                            finally { app.Close(); }
                        };
                        Application.Run(app);
                    }
                    else { Application.Run(app); result = 0; }
                }
                catch (Exception e) { Console.Error.WriteLine(e.Message); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start(); thread.Join();
            return result;
        }

        DesktopApp()
        {
            Text = "SteamPatch | Oyun yöneticisi";
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1220, 820); MinimumSize = new Size(1050, 720);
            BackColor = Bg; ForeColor = Ink; Font = new Font("Segoe UI", 10);
            AutoScaleMode = AutoScaleMode.Dpi;
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(24), ColumnCount = 1, RowCount = 6, BackColor = Bg };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 74));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 49));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
            Controls.Add(root);
            var heading = new Panel { Dock = DockStyle.Fill };
            var logo = new Label { Text = "STEAMPATCH", Font = new Font("Segoe UI", 25, FontStyle.Bold), AutoSize = true, ForeColor = Ink, Location = new Point(0, 0) };
            var subtitle = new Label { Text = "Steam oyunları / Tek hesap / Güncellemeler", ForeColor = Muted, AutoSize = true, Location = new Point(3, 46) };
            heading.Controls.Add(logo); heading.Controls.Add(subtitle);
            var version = new FlowLayoutPanel { Dock = DockStyle.Right, Width = 420, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
            Style(forget, "Çıkış yap", false); forget.Dock = DockStyle.None; forget.Size = new Size(90, 33);
            Style(login, "Steam girişi", true); login.Dock = DockStyle.None; login.Size = new Size(118, 33);
            accountStatus.Text = DesktopSession.Exists ? "Oturum kayıtlı" : "Giriş yapılmadı"; accountStatus.ForeColor = Muted; accountStatus.AutoSize = true; accountStatus.Margin = new Padding(6, 10, 5, 0);
            version.Controls.Add(forget); version.Controls.Add(login); version.Controls.Add(accountStatus);
            login.Click += async (_, _) => await LoginAsync(false);
            forget.Click += async (_, _) => await LoginAsync(true);
            heading.Controls.Add(version); root.Controls.Add(heading, 0, 0);
            var stats = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = new Padding(0, 0, 0, 12) };
            for (int i = 0; i < 3; i++) stats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 3));
            Stat(stats, 0, "KURULU OYUN", count); Stat(stats, 1, "GÜNCELLEME BULUNAN", updates); Stat(stats, 2, "SEÇİLİ DİSKTE BOŞ ALAN", free);
            root.Controls.Add(stats, 0, 1);
            var filter = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Padding = new Padding(0, 3, 0, 6) };
            filter.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); filter.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190)); filter.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 115));
            search.Dock = DockStyle.Fill; search.PlaceholderText = "Oyun adı veya App ID ile ara..."; search.BackColor = PanelColor; search.ForeColor = Ink; search.BorderStyle = BorderStyle.FixedSingle;
            search.Font = new Font("Segoe UI", 12); search.TextChanged += (_, _) => ShowGames();
            Style(refresh, "Yenile", false); refresh.Dock = DockStyle.Fill; refresh.Click += (_, _) => Reload();
            filter.Controls.Add(search, 0, 0);
            onlyUpdates.Text = "Yalnız güncellemeler"; onlyUpdates.ForeColor = Ink; onlyUpdates.Dock = DockStyle.Fill;
            onlyUpdates.CheckedChanged += (_, _) => ShowGames();
            filter.Controls.Add(onlyUpdates, 1, 0); filter.Controls.Add(refresh, 2, 0); root.Controls.Add(filter, 0, 2);

            var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62)); body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));
            games.Dock = DockStyle.Fill; games.Margin = new Padding(0, 0, 14, 0);
            games.BackgroundColor = PanelColor; games.BorderStyle = BorderStyle.None; games.GridColor = Edge;
            games.ReadOnly = true; games.AllowUserToAddRows = false; games.AllowUserToDeleteRows = false; games.AllowUserToResizeRows = false;
            games.RowHeadersVisible = false; games.MultiSelect = false; games.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            games.EnableHeadersVisualStyles = false; games.ColumnHeadersHeight = 38; games.RowTemplate.Height = 39;
            games.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Edge, ForeColor = Ink, Font = new Font("Segoe UI", 10, FontStyle.Bold) };
            games.DefaultCellStyle = new DataGridViewCellStyle { BackColor = PanelColor, ForeColor = Ink, SelectionBackColor = Color.FromArgb(37, 79, 111), SelectionForeColor = Ink };
            games.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(28, 40, 57);
            games.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "OYUN", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 52, SortMode = DataGridViewColumnSortMode.NotSortable });
            games.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "BUILD", Width = 92, SortMode = DataGridViewColumnSortMode.NotSortable });
            games.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "DURUM", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 48, SortMode = DataGridViewColumnSortMode.NotSortable });
            games.SelectionChanged += (_, _) => SelectGame();
            body.Controls.Add(games, 0, 0);

            var side = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = PanelColor, Padding = new Padding(16), RowCount = 9, ColumnCount = 1 };
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 73)); side.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 48)); side.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 38)); side.RowStyles.Add(new RowStyle(SizeType.Absolute, 38)); side.RowStyles.Add(new RowStyle(SizeType.Absolute, 38)); side.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            detail.Dock = DockStyle.Fill; detail.Font = new Font("Segoe UI", 13, FontStyle.Bold); detail.ForeColor = Ink;
            result.Dock = DockStyle.Fill; result.ForeColor = Muted; result.AutoEllipsis = true;
            Style(scan, "Güncellemeleri tara", true); scan.Click += async (_, _) => await ScanAsync();
            Style(copy, "Seçilen oyunu güncelle", true);
            copy.Click += async (_, _) => await NativeUpdateAsync(false);
            Style(updateAll, "Tüm oyunları güncelle", true);
            updateAll.Click += async (_, _) => await NativeUpdateAsync(true);
            side.Controls.Add(detail, 0, 0); side.Controls.Add(result, 0, 1); side.Controls.Add(scan, 0, 2); side.Controls.Add(copy, 0, 3); side.Controls.Add(updateAll, 0, 4);
            var activity = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1, Margin = new Padding(0, 8, 0, 3) };
            activity.RowStyles.Add(new RowStyle(SizeType.Absolute, 31)); activity.RowStyles.Add(new RowStyle(SizeType.Absolute, 0)); activity.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            qrText.Text = "İşlem günlüğü"; qrText.ForeColor = Muted; qrText.Dock = DockStyle.Fill; qrText.TextAlign = ContentAlignment.MiddleLeft;
            qr.Dock = DockStyle.Fill; qr.SizeMode = PictureBoxSizeMode.Zoom; qr.BackColor = Color.White; qr.Visible = false;
            qrText.Click += (_, _) => { if (qrDialog != null) { if (!qrDialog.Visible) qrDialog.Show(this); qrDialog.Activate(); } };
            journal.Dock = DockStyle.Fill; journal.BackColor = Bg; journal.ForeColor = Ink; journal.ReadOnly = true; journal.BorderStyle = BorderStyle.None; journal.Font = new Font("Consolas", 9);
            activity.Controls.Add(qrText, 0, 0); activity.Controls.Add(journal, 0, 2);
            Style(plan, "Düşük alan analizi", false);
            plan.Click += async (_, _) => await PlanAsync();
            side.Controls.Add(plan, 0, 5);
            Style(resumeNative, "Önceki Steam işlemini takip et", false);
            resumeNative.Click += async (_, _) => await NativeUpdateAsync(false, true);
            side.Controls.Add(resumeNative, 0, 6);
            side.Controls.Add(activity, 0, 7);
            var liveNote = new Label { Text = "Steam modu: Steam kendi günceller. Düşük alan motoru henüz kapalı.", Dock = DockStyle.Fill, ForeColor = Muted };
            side.Controls.Add(liveNote, 0, 8);
            body.Controls.Add(side, 1, 0); root.Controls.Add(body, 0, 3);
            var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Padding = new Padding(0, 12, 0, 3) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 57)); bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 43)); bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
            status.Text = "Hazır"; status.ForeColor = Muted; status.Dock = DockStyle.Fill; status.TextAlign = ContentAlignment.MiddleLeft;
            progress.Dock = DockStyle.Fill; progress.Margin = new Padding(5, 8, 10, 8);
            Style(cancel, "Durdur", false); cancel.Enabled = false; cancel.Click += (_, _) => StopWorker();
            bottom.Controls.Add(status, 0, 0); bottom.Controls.Add(progress, 1, 0); bottom.Controls.Add(cancel, 2, 0); root.Controls.Add(bottom, 0, 4);
            var note = new Label { Dock = DockStyle.Fill, ForeColor = Muted, Text = "Salt okunur tarama • Orijinal kurulum korunur • Canlı düşük alan güncellemesi henüz etkin değil • GPL-2.0" };
            var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 145));
            var about = new LinkLabel { Text = "Lisans / Hakkında", LinkColor = Accent, ActiveLinkColor = Ink, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight };
            about.LinkClicked += (_, _) =>
            {
                using var license = typeof(DesktopApp).Assembly.GetManifestResourceStream("SteamPatch.LICENSE");
                using var reader = new StreamReader(license ?? throw new InvalidOperationException("License missing."));
                using var dialog = new Form { Text = "SteamPatch | GPL-2.0", Size = new Size(740, 580), StartPosition = FormStartPosition.CenterParent };
                dialog.Controls.Add(new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Text = reader.ReadToEnd(), Font = new Font("Consolas", 10) });
                dialog.ShowDialog(this);
            };
            footer.Controls.Add(note, 0, 0); footer.Controls.Add(about, 1, 0); root.Controls.Add(footer, 0, 5);
            FormClosing += (_, e) =>
            {
                if (busy)
                {
                    e.Cancel = true;
                    MessageBox.Show(this, "Önce işlemi durdurun. İzole çalışma klasörü korunacaktır.", "İşlem sürüyor");
                }
            };
            Reload();
        }

        static void Stat(TableLayoutPanel parent, int col, string label, Label value)
        {
            var p = new Panel { Dock = DockStyle.Fill, BackColor = PanelColor, Margin = new Padding(0, 0, 12, 0) };
            p.Controls.Add(new Label { Text = label, ForeColor = Muted, Location = new Point(14, 8), AutoSize = true, Font = new Font("Segoe UI", 9, FontStyle.Bold) });
            value.Font = new Font("Segoe UI", 20, FontStyle.Bold); value.Location = new Point(12, 25); value.AutoSize = true; value.ForeColor = Ink;
            p.Controls.Add(value); parent.Controls.Add(p, col, 0);
        }

        static void Style(Button button, string text, bool primary)
        {
            button.Text = text; button.Dock = DockStyle.Fill; button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = primary ? 0 : 1; button.FlatAppearance.BorderColor = Edge;
            button.BackColor = primary ? Accent : Edge; button.ForeColor = Color.White;
            button.Cursor = Cursors.Hand; button.Margin = new Padding(0, 3, 0, 3);
        }

        static string FormatBytes(long n)
        {
            if (n < 0) return "—";
            double v = n; string[] units = ["B", "KiB", "MiB", "GiB", "TiB"]; int i = 0;
            while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
            return v.ToString("0.##") + " " + units[i];
        }

        void Reload()
        {
            if (busy) return;
            try
            {
                inventory = SteamLibrary.Discover(SteamLibrary.DefaultRoot()).Where(g => Directory.Exists(g.Directory)).OrderByDescending(g => g.UpdateHint).ThenBy(g => g.Name).ToList();
                observations.Clear(); available.Clear(); nativeTargets.Clear(); scanComplete = false; onlyUpdates.Checked = false;
                count.Text = inventory.Count.ToString(); updates.Text = "—"; ShowGames();
                status.Text = inventory.Count == 0 ? "Kurulu Steam oyunu bulunamadı." : "Kitaplık hazır";
            }
            catch { status.Text = "Steam kitaplığı okunamadı."; }
        }

        void ShowGames()
        {
            uint? selected = Selected?.AppId;
            games.Rows.Clear();
            foreach (var g in inventory.Where(g => (!onlyUpdates.Checked || available.Contains(g.AppId)) && (g.Name.Contains(search.Text, StringComparison.OrdinalIgnoreCase) || g.AppId.ToString().Contains(search.Text))))
            {
                string label = observations.TryGetValue(g.AppId, out var observed) ? observed : g.UpdateHint ? "Güncelleme işareti" : "Kurulu / taranmadı";
                int index = games.Rows.Add(g.Name, g.BuildId.ToString(), label); games.Rows[index].Tag = g;
                if (g.AppId == selected) games.CurrentCell = games.Rows[index].Cells[0];
            }
            SelectGame();
        }

        void SelectGame()
        {
            var g = Selected;
            detail.Text = g == null ? "Bir oyun seçin" : g.Name + "\nApp " + g.AppId + "  •  " + g.Depots.Count + " depot";
            result.Text = g == null ? "" : observations.TryGetValue(g.AppId, out var s) ? s : "Build " + g.BuildId + "  |  " + g.Branch;
            try { free.Text = g == null ? "—" : FormatBytes(DiskBudget.Query(g.Directory).FreeBytes); } catch { free.Text = "—"; }
            scan.Enabled = !busy && inventory.Count > 0;
            plan.Enabled = !busy && g != null && g.Depots.Count > 0 && g.Branch == "public";
            copy.Enabled = !busy && scanComplete && g != null && nativeTargets.ContainsKey(g.AppId); updateAll.Enabled = !busy && scanComplete && nativeTargets.Count > 0; resumeNative.Enabled = !busy && NativeSteamReceipt.PendingExists(nativeQueueRoot); login.Enabled = !busy; forget.Enabled = !busy && DesktopSession.Exists; onlyUpdates.Enabled = !busy;
            refresh.Enabled = !busy; search.Enabled = !busy; games.Enabled = !busy;
        }

        void Log(string line)
        {
            if (journal.TextLength > 16000) journal.Clear();
            journal.AppendText(line + Environment.NewLine); journal.SelectionStart = journal.TextLength; journal.ScrollToCaret();
        }

        void ShowQr(string data)
        {
            using var stream = new MemoryStream(Convert.FromBase64String(data));
            using var image = Image.FromStream(stream);
            qr.Image?.Dispose(); qr.Image = new Bitmap(image);
            qrObserved = true;
            if (qrDialog == null)
            {
                qrDialog = new Form { Text = "Steam hesabına bağlan", Size = new Size(390, 430), MinimumSize = new Size(360, 400), StartPosition = FormStartPosition.CenterParent, BackColor = PanelColor, ForeColor = Ink, ShowInTaskbar = false };
                var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20), RowCount = 3, ColumnCount = 1 };
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 65));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
                layout.Controls.Add(new Label { Text = "Steam Guard ile giriş\nTelefonunuzdan QR kodunu okutun.", Dock = DockStyle.Fill, Font = new Font("Segoe UI", 12), TextAlign = ContentAlignment.MiddleCenter }, 0, 0);
                layout.Controls.Add(qr, 0, 1);
                layout.Controls.Add(new Label { Text = "Oturum bu Windows kullanıcısı için şifreli saklanır.", Dock = DockStyle.Fill, ForeColor = Muted, TextAlign = ContentAlignment.MiddleCenter }, 0, 2);
                qrDialog.Controls.Add(layout);
                qrDialog.FormClosing += (_, e) => { if (qrDialog != null) { e.Cancel = true; qrDialog.Hide(); qrText.Text = "QR gizlendi; yeni kod bekleniyor"; } };
            }
            qr.Visible = true; if (!qrDialog.Visible) qrDialog.Show(this); qrDialog.Activate();
            qrText.Text = "Steam Guard onayı bekleniyor";
        }

        void HideQr()
        {
            qr.Visible = false; qr.Image?.Dispose(); qr.Image = null;
            if (qrDialog != null) { var dialog = qrDialog; qrDialog = null; qr.Parent = null; dialog.Close(); dialog.Dispose(); }
            qrText.Text = "İşlem günlüğü";
        }

        void HandleLine(string line)
        {
            // Never retain raw authentication output, account names, QR text or URLs.
            if (line.StartsWith("STEAMPATCH_UI_QR ", StringComparison.Ordinal)) { ShowQr(line[17..]); status.Text = "Steam hesabı onayı bekleniyor"; return; }
            if (line == "STEAMPATCH_UI_RELOGIN_REQUIRED") { accountStatus.Text = "Tekrar giriş gerekli"; lastError = "Steam girişi gerekli. Giriş düğmesini kullanın."; return; }
            if (line.StartsWith("STEAMPATCH_UI_SCAN_BEGIN ", StringComparison.Ordinal))
            {
                if (receivingScan || scanComplete || !int.TryParse(line["STEAMPATCH_UI_SCAN_BEGIN ".Length..], out var total) || total < 0 || total > 100000)
                { scanProtocolInvalid = true; return; }
                scanTotal = total; scanSeen.Clear(); receivingScan = true;
                progress.Style = ProgressBarStyle.Continuous; progress.Value = 0;
                return;
            }
            if (line.StartsWith("STEAMPATCH_UI_UPDATE ", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(line["STEAMPATCH_UI_UPDATE ".Length..]); var value = doc.RootElement;
                uint id = value.GetProperty("AppId").GetUInt32(); string state = value.GetProperty("Status").GetString();
                if (!receivingScan || id == 0 || state is not ("available" or "current" or "local-pending" or "unknown") ||
                   !scanSeen.Add(id) || scanSeen.Count > scanTotal)
                { scanProtocolInvalid = true; return; }
                progress.Value = scanTotal == 0 ? 0 : (int)(100L * scanSeen.Count / scanTotal);
                status.Text = $"Tarama {scanSeen.Count}/{scanTotal}";
                observations[id] = state == "available" ? "Güncelleme var" : state == "current" ? "Kurulu manifestler güncel" : state == "local-pending" ? "Steam yerel işlem bekliyor" : "Doğrulanamadı";
                nativeTargets.Remove(id);
                if (state == "available" || state == "local-pending")
                {
                    available.Add(id);
                    if (value.TryGetProperty("TargetBuild", out var build) && value.TryGetProperty("TargetDepots", out var depots) && depots.ValueKind == JsonValueKind.Object)
                        nativeTargets.Add(id, new PublicBuildBinding(id, build.GetUInt32(), depots.Deserialize<Dictionary<uint, ulong>>()));
                }
                else available.Remove(id);
                updates.Text = available.Count.ToString(); ShowGames(); return;
            }
            if (line.StartsWith("STEAMPATCH_UI_SCAN_COMPLETE ", StringComparison.Ordinal))
            {
                if (!receivingScan || scanProtocolInvalid || !int.TryParse(line["STEAMPATCH_UI_SCAN_COMPLETE ".Length..], out var total) ||
                   total != scanTotal || scanSeen.Count != total)
                { scanProtocolInvalid = true; receivingScan = false; return; }
                receivingScan = false; scanComplete = true; SelectGame(); Log("Kütüphane taraması tamamlandı."); return;
            }
            if (line == "STEAMPATCH_UI_AUTH_OK") { HideQr(); status.Text = "Hesap onaylandı"; accountStatus.Text = DesktopSession.Exists ? "Bağlı" : "Onaylandı"; Log("Steam oturumu onaylandı."); return; }

            if (line.StartsWith("STEAMPATCH_PLAN_PROGRESS ", StringComparison.Ordinal))
            {
                if (planningApp == 0 || planReceived) return;
                using var progressRecord = JsonDocument.Parse(line["STEAMPATCH_PLAN_PROGRESS ".Length..]);
                var v = progressRecord.RootElement;
                long done = v.GetProperty("ScannedBytes").GetInt64(), total = v.GetProperty("TotalBytes").GetInt64();
                uint build = v.GetProperty("TargetBuild").GetUInt32();
                if (v.GetProperty("AppId").GetUInt32() != planningApp || build == 0 ||
                    (planningTarget != null && build != planningTarget.Build) || (planProgressBuild != 0 && build != planProgressBuild) ||
                    total < 0 || done < planProgressBytes || done > total || (planProgressTotal >= 0 && planProgressTotal != total))
                    throw new InvalidDataException("Invalid planning progress.");
                planProgressBytes = done; planProgressTotal = total; planProgressBuild = build;
                progress.Style = ProgressBarStyle.Continuous;
                progress.Value = total == 0 ? 100 : (int)(100.0 * done / total);
                status.Text = "Dosya analizi: " + FormatBytes(done) + " / " + FormatBytes(total);
                return;
            }
            if (line.StartsWith("STEAMPATCH_PLAN ", StringComparison.Ordinal))
            {
                if (planningApp == 0 || planReceived) throw new InvalidDataException("Unexpected plan result.");
                using var doc = JsonDocument.Parse(line["STEAMPATCH_PLAN ".Length..]);
                var v = doc.RootElement;
                if (v.GetProperty("AppId").GetUInt32() != planningApp || !v.GetProperty("InstalledScan").GetBoolean() ||
                    !v.GetProperty("ReadOnly").GetBoolean() || v.GetProperty("MutationAuthorized").GetBoolean())
                    throw new InvalidDataException("Invalid installed plan result.");
                long total = v.GetProperty("TargetBytes").GetInt64(), reuse = v.GetProperty("SamePositionBytes").GetInt64(),
                    download = v.GetProperty("DownloadUpperBytes").GetInt64(), growth = v.GetProperty("AllocationGrowthBytes").GetInt64(),
                    reserve = v.GetProperty("ReserveBytes").GetInt64();
                var manifests = new Dictionary<uint, ulong>();
                foreach (var depot in v.GetProperty("Depots").EnumerateArray())
                    if (!ulong.TryParse(depot.GetProperty("ManifestId").GetString(), out var gid) ||
                       !manifests.TryAdd(depot.GetProperty("DepotId").GetUInt32(), gid))
                        throw new InvalidDataException("Invalid plan depot.");
                var target = new PublicBuildBinding(planningApp, v.GetProperty("TargetBuild").GetUInt32(), manifests);
                planningTarget?.RequireSame(target);
                if (planProgressTotal >= 0 && (planProgressTotal != total || planProgressBytes != total || planProgressBuild != target.Build))
                    throw new InvalidDataException("Incomplete or mismatched planning coverage.");
                if (total < 0 || reuse < 0 || reuse > total || download != total - reuse || growth < 0 || reserve < 0)
                    throw new InvalidDataException("Invalid plan counters.");
                Log("Hedef boyut: " + FormatBytes(total));
                Log("Yerinde kullanılabilir: " + FormatBytes(reuse));
                Log("İndirilecek veri üst sınırı: " + FormatBytes(download));
                if (v.TryGetProperty("DonorCandidateBytes", out var donorValue))
                {
                    long donor = donorValue.GetInt64();
                    if (donor < 0 || donor > download) throw new InvalidDataException("Invalid donor estimate.");
                    Log("Taşınmış yerel blok adayı: " + FormatBytes(donor));
                    if (v.GetProperty("DonorIndexTruncated").GetBoolean()) Log("Donör taraması sınırlandı; üst sınır korunuyor.");
                }
                if (v.TryGetProperty("ObsoleteFiles", out var obsolete) && obsolete.ValueKind == JsonValueKind.Object)
                {
                    int covered = v.GetProperty("OldManifestCoverage").GetInt32(), required = v.GetProperty("OldManifestRequired").GetInt32();
                    int obsoleteCount = obsolete.GetProperty("VerifiedFiles").GetInt32(), modified = obsolete.GetProperty("ModifiedFiles").GetInt32();
                    long obsoleteBytes = obsolete.GetProperty("VerifiedBytes").GetInt64();
                    if (covered < 0 || required < covered || obsoleteCount < 0 || modified < 0 || obsoleteBytes < 0 || v.GetProperty("ObsoleteSpaceCredited").GetInt64() != 0)
                        throw new InvalidDataException("Invalid obsolete-file estimate.");
                    Log("Eski manifest kapsamı: " + covered + "/" + required);
                    Log("Eski sürüme ait dosya adayı: " + obsoleteCount + " (" + FormatBytes(obsoleteBytes) + ")");
                    Log("Değiştirilmiş eski dosyalar korunur: " + modified);
                    if (covered != required || obsolete.GetProperty("Truncated").GetBoolean() || obsolete.GetProperty("UncertainFiles").GetInt32() > 0)
                        Log("Eski dosya analizi kısmi; alan kazancı hesaba katılmadı.");
                }
                Log("Tahmini ek alan: " + FormatBytes(checked(growth + reserve)));
                Log(v.GetProperty("Fits").GetBoolean() ? "Alan ön kontrolü uygun." : "Alan ön kontrolü yetersiz.");
                Log("Yalnız analiz; canlı dosya değişmedi.");
                planReceived = true; return;
            }
            if (line.StartsWith("STEAMPATCH_COPY ", StringComparison.Ordinal)) { Log("İzole oyun kopyası doğrulandı."); return; }
            if (line.StartsWith("STEAMPATCH_OVERLAY ", StringComparison.Ordinal)) { Log("Depot çakışmaları doğrulandı."); return; }
            if (line.StartsWith("STEAMPATCH_SPACE ", StringComparison.Ordinal)) { Log("Disk alanı kontrol edildi."); return; }
            if (line.StartsWith("STEAMPATCH_GLOBAL ", StringComparison.Ordinal)) { Log("Yerel bloklar yeniden kullanılıyor."); return; }
            if (line.StartsWith("CURRENT_LAB_UPDATE_PASS", StringComparison.Ordinal)) { Log("İzole güncelleme tamamlandı."); return; }
            if (line.StartsWith("LAB_AUDIT_PASS ", StringComparison.Ordinal)) { Log("Bağımsız bütünlük kontrolü geçti."); return; }
            if (line.StartsWith("Downloading depot ", StringComparison.Ordinal)) { HideQr(); status.Text = "Depot içeriği işleniyor"; Log(line); return; }
            if (line.StartsWith("Total downloaded:", StringComparison.Ordinal)) { Log(line); return; }
            if (line.Contains('%') && double.TryParse(line[..line.IndexOf('%')].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var percent) && double.IsFinite(percent))
            {
                progress.Style = ProgressBarStyle.Continuous; progress.Value = (int)Math.Clamp(percent, 0, 100); status.Text = "Depot işleniyor: %" + progress.Value; return;
            }
            if (line.Contains("not available from this account", StringComparison.OrdinalIgnoreCase)) lastError = "Bu hesapta oyun veya depot erişimi yok.";
            else if (line.Contains("overlay", StringComparison.OrdinalIgnoreCase) || line.Contains("Duplicate or conflicting manifest path", StringComparison.OrdinalIgnoreCase)) lastError = "Depot çakışması: bu hedef sürüm için güvenli sahiplik kanıtı yok.";
            else if (line.Contains("Insufficient", StringComparison.OrdinalIgnoreCase)) lastError = "Disk alanı yetersiz.";
            else if (line.Contains("2 GiB", StringComparison.OrdinalIgnoreCase) || line.Contains("copy limit", StringComparison.OrdinalIgnoreCase)) lastError = "İzole kopya boyut sınırı aşıldı.";
            else if (line.Contains("retry budget exhausted", StringComparison.OrdinalIgnoreCase)) lastError = "Aktarım tekrar sınırı aşıldı. Kopya korunuyor.";
        }

        async Task<int> ExecuteAsync(IEnumerable<string> args, string cwd)
        {
            var path = Environment.ProcessPath ?? throw new InvalidOperationException("Executable path unavailable.");
            var info = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = cwd };
            if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SteamPatch.exe üzerinden başlatın.");
            info.ArgumentList.Add("--desktop-worker");
            var argv = args.ToArray();
            if (argv.Length > 0 && (argv[0] is "--desktop-login" or "--desktop-scan" or "--desktop-scan-login" or "--desktop-forget" ||
                (argv.Contains("-plan-installed") && DesktopSession.Exists)))
                info.ArgumentList.Add("--desktop-session");
            foreach (var arg in argv) info.ArgumentList.Add(arg);
            using var p = new Process { StartInfo = info };
            if (!p.Start()) throw new InvalidOperationException("Worker did not start.");
            worker = p; p.StandardInput.Close();
            async Task Pump(StreamReader reader)
            {
                while (await reader.ReadLineAsync() is { } line)
                {
                    try { HandleLine(line); } catch { if (line.StartsWith("STEAMPATCH_UI_UPDATE ", StringComparison.Ordinal)) scanProtocolInvalid = true; lastError = "İşlem çıktısı okunamadı."; }
                }
            }
            try { await Task.WhenAll(Pump(p.StandardOutput), Pump(p.StandardError), p.WaitForExitAsync()); return p.ExitCode; }
            finally { worker = null; HideQr(); }
        }

        void StopWorker()
        {
            if (nativeCancellation != null)
            {
                nativeCancellation.Cancel();
                Log("Takip durduruldu; Steam'in kendi işlemi iptal edilmedi.");
                return;
            }
            if (worker == null || worker.HasExited) return;
            if (MessageBox.Show(this, "İşlem durdurulsun mu? Kopya ve kurtarma kayıtları korunur.", "Durdur", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            try { worker.Kill(entireProcessTree: true); } catch { Log("İşlem zaten sona ermiş olabilir."); }
        }

        async Task RunOperation(Func<Task> action)
        {
            if (busy) return;
            busy = true; SelectGame(); cancel.Enabled = true; progress.Style = ProgressBarStyle.Marquee; journal.Clear(); lastError = null;
            try { await action(); status.Text = "Tamamlandı"; progress.Style = ProgressBarStyle.Continuous; progress.Value = 100; }
            catch (Exception e) { status.Text = "İşlem tamamlanamadı"; Log(lastError ?? e.Message); progress.Style = ProgressBarStyle.Continuous; progress.Value = 0; }
            finally { busy = false; cancel.Enabled = false; HideQr(); ShowGames(); }
        }

        async Task LoginAsync(bool logout)
        {
            if (logout && MessageBox.Show(this, "Bu bilgisayardaki SteamPatch oturumunu kaldır?", "Çıkış", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            await RunOperation(async () =>
            {
                if (await ExecuteAsync([logout ? "--desktop-forget" : "--desktop-login"], Path.GetTempPath()) != 0) throw new InvalidOperationException("Hesap işlemi başarısız.");
                accountStatus.Text = logout ? "Giriş yapılmadı" : "Bağlı";
                if (logout) { observations.Clear(); available.Clear(); nativeTargets.Clear(); scanComplete = false; onlyUpdates.Checked = false; updates.Text = "—"; }
            });
        }

        async Task PlanAsync()
        {
            var game = Selected;
            if (game == null || busy) return;
            await RunOperation(async () =>
            {
                string temp = Path.Combine(Path.GetTempPath(), "SteamPatch-plan-" + Guid.NewGuid().ToString("N"));
                LowSpacePatch.GuardMetadata(temp);
                Directory.CreateDirectory(temp);
                try
                {
                    using (File.Open(Path.Combine(temp, ".steampatch-lab"), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                    if (!DesktopSession.Exists && MessageBox.Show(this,
                        "Hesap gerektiren oyunlarda alan analizi için Steam oturumu gerekir. QR ile bir kez bağlanılsın mı? Hayır seçerseniz anonim analiz denenir.",
                        "Steam hesabı", MessageBoxButtons.YesNo) == DialogResult.Yes)
                    {
                        if (await ExecuteAsync(new[] { "--desktop-login" }, temp) != 0 || !DesktopSession.Exists)
                            throw new InvalidOperationException("Steam hesabı bağlanamadı.");
                    }
                    planningApp = game.AppId; planReceived = false; planProgressBytes = 0; planProgressTotal = -1; planProgressBuild = 0;
                    nativeTargets.TryGetValue(game.AppId, out planningTarget);
                    var args = new List<string> { "-app", game.AppId.ToString(), "-dir", temp, "-plan-installed" };
                    if (planningTarget != null)
                    {
                        var e = new FixtureBatch.Entry("", planningTarget.App, planningTarget.Build, "",
                            planningTarget.DepotIds().ToDictionary(id => id, id => planningTarget.ManifestFor(id)));
                        args.Add("-installed-expected-target"); args.Add(JsonSerializer.Serialize(e));
                    }
                    if (await ExecuteAsync(args, temp) != 0 || !planReceived) throw new InvalidOperationException("Alan analizi tamamlanamadı. Gerekirse Steam hesabına bağlanın.");
                }
                finally
                {
                    planningApp = 0; planningTarget = null;
                    if (Directory.Exists(temp)) Directory.Delete(temp, true);
                }
            });
        }

        async Task NativeUpdateAsync(bool all, bool resumeOnly = false)
        {
            if (busy || (!resumeOnly && !scanComplete)) return;
            var selected = Selected;
            var targets = resumeOnly ? Array.Empty<PublicBuildBinding>() : nativeTargets.Values.Where(t => all || t.App == selected?.AppId).OrderBy(t => t.App).ToArray();
            if (targets.Length == 0 && !NativeSteamReceipt.PendingExists(nativeQueueRoot)) return;
            if (!resumeOnly && MessageBox.Show(this, "Steam kendi doğrulama ve güncelleme işlemini yapacak. Normal Steam disk alanı gereksinimi geçerlidir. Diğer aktarımlar bitene kadar beklenir. Düşük alan modu değildir. Devam edilsin mi?", "Steam güncelleme modu", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            await RunOperation(async () =>
            {
                string queueRoot = nativeQueueRoot;
                LowSpacePatch.GuardMetadata(queueRoot); Directory.CreateDirectory(queueRoot);
                string queueLock = Path.Combine(queueRoot, "native-queue.lock");
                LowSpacePatch.GuardMetadata(queueLock);
                using var held = File.Open(queueLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                LowSpacePatch.RequireSingleLink(held);
                using var cts = new CancellationTokenSource();
                nativeCancellation = cts;
                try
                {
                    var pending = NativeSteamReceipt.Load(queueRoot);
                    if (resumeOnly && pending == null) { Log("Bekleyen Steam takip kaydı yok."); return; }
                    if (pending != null)
                    {
                        Log("Önceki Steam işlemi takip ediliyor: " + pending.App);
                        var prior = await Task.Run(() => NativeSteamUpdate.ExecuteAsync(pending.Target(), message =>
                        {
                            if (!IsDisposed) BeginInvoke((Action)(() => status.Text = message));
                        }, cts.Token, queueRoot));
                        if (prior != UpdateBatch.Outcome.Verified)
                            throw new InvalidOperationException("Önceki Steam işlemi doğrulanamadı; yeni istek gönderilmedi.");
                        targets = targets.Where(t => !NativeSteamReceipt.SameTarget(pending, t)).ToArray();
                        if (!nativeTargets.TryGetValue(pending.App, out var scanned) || NativeSteamReceipt.SameTarget(pending, scanned))
                        {
                            available.Remove(pending.App); nativeTargets.Remove(pending.App);
                            observations[pending.App] = "Steam güncel — doğrulandı";
                        }
                        updates.Text = available.Count.ToString();
                        ShowGames();
                    }
                    int completed = 0;
                    foreach (var target in targets)
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        Log("App " + target.App + " — Steam işlemi");
                        var outcome = await Task.Run(() => NativeSteamUpdate.ExecuteAsync(target, message =>
                        {
                            if (!IsDisposed) BeginInvoke((Action)(() => status.Text = message));
                        }, cts.Token, queueRoot));
                        if (outcome != UpdateBatch.Outcome.Verified)
                        {
                            observations[target.App] = "Steam tamamlanması doğrulanamadı";
                            throw new InvalidOperationException("Steam sonucu doğrulanamadı; diğer oyunlar başlatılmadı.");
                        }
                        observations[target.App] = "Steam güncel — doğrulandı";
                        available.Remove(target.App); nativeTargets.Remove(target.App);
                        updates.Text = available.Count.ToString();
                        Log("App " + target.App + " — Steam tamamlanma kaydı doğrulandı.");
                        progress.Style = ProgressBarStyle.Continuous;
                        progress.Value = ++completed * 100 / targets.Length;
                        ShowGames();
                    }
                }
                finally { nativeCancellation = null; }
            });
        }

        async Task ScanAsync()
        {

            await RunOperation(async () =>
            {
                scanComplete = false; receivingScan = false; scanProtocolInvalid = false; scanSeen.Clear(); scanTotal = 0;
                available.Clear(); nativeTargets.Clear(); observations.Clear(); onlyUpdates.Checked = false; updates.Text = "—";
                Log("Tüm kurulu oyunlar tek Steam oturumuyla taranıyor.");
                string operation = DesktopSession.Exists ? "--desktop-scan" : "--desktop-scan-login";
                if (await ExecuteAsync([operation], Path.GetTempPath()) != 0 || !scanComplete || scanProtocolInvalid)
                {
                    scanComplete = false; receivingScan = false; available.Clear(); nativeTargets.Clear(); observations.Clear(); updates.Text = "—";
                    throw new InvalidOperationException("Tarama tamamlanamadı.");
                }
                onlyUpdates.Checked = available.Count > 0;
                Log("Güncelleme veya bekleyen işlem: " + available.Count);
                Log("Doğrulanamayan oyun: " + observations.Values.Count(v => v == "Doğrulanamadı"));
            });
        }
    }
}
#endif

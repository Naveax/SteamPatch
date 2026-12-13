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
        readonly Button refresh = new(), scan = new(), copy = new(), resume = new(), downloads = new(), cancel = new();
        readonly RichTextBox journal = new();
        readonly Dictionary<uint, string> observations = new();
        List<SteamLibrary.InstalledGame> inventory = [];
        Process worker;
        bool busy;
        string lastLab;
        string planJson;
        bool qrObserved;
        string lastError;
        string workRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SteamPatch", "Workspaces");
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
                                Console.WriteLine("STEAMPATCH_DESKTOP_SELFTEST_PASS games=" + discovered + " qrProtocol=PASS");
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
            var subtitle = new Label { Text = "Oyun kitaplığı  /  Akıllı alan analizi  /  Güvenli kopya güncellemesi", ForeColor = Muted, AutoSize = true, Location = new Point(3, 46) };
            heading.Controls.Add(logo); heading.Controls.Add(subtitle);
            var version = new Label { Text = "WINDOWS  •  DENEYSEL v0.24", ForeColor = Accent, Dock = DockStyle.Right, TextAlign = ContentAlignment.TopRight, Width = 260 };
            heading.Controls.Add(version); root.Controls.Add(heading, 0, 0);
            var stats = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = new Padding(0, 0, 0, 12) };
            for (int i = 0; i < 3; i++) stats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 3));
            Stat(stats, 0, "KURULU OYUN", count); Stat(stats, 1, "YEREL GÜNCELLEME İŞARETİ", updates); Stat(stats, 2, "SEÇİLİ DİSKTE BOŞ ALAN", free);
            root.Controls.Add(stats, 0, 1);
            var filter = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(0, 3, 0, 6) };
            filter.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); filter.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 145));
            search.Dock = DockStyle.Fill; search.PlaceholderText = "Oyun adı veya App ID ile ara..."; search.BackColor = PanelColor; search.ForeColor = Ink; search.BorderStyle = BorderStyle.FixedSingle;
            search.Font = new Font("Segoe UI", 12); search.TextChanged += (_, _) => ShowGames();
            Style(refresh, "Yenile", false); refresh.Dock = DockStyle.Fill; refresh.Click += (_, _) => Reload();
            filter.Controls.Add(search, 0, 0); filter.Controls.Add(refresh, 1, 0); root.Controls.Add(filter, 0, 2);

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

            var side = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = PanelColor, Padding = new Padding(16), RowCount = 7, ColumnCount = 1 };
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 73)); side.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 48)); side.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 38)); side.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            side.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            detail.Dock = DockStyle.Fill; detail.Font = new Font("Segoe UI", 13, FontStyle.Bold); detail.ForeColor = Ink;
            result.Dock = DockStyle.Fill; result.ForeColor = Muted; result.AutoEllipsis = true;
            Style(scan, "Güncellemeyi tara", true); scan.Click += async (_, _) => await ScanAsync();
            Style(copy, "Kopyada güncelle  (≤ 2 GiB)", false); copy.Click += async (_, _) => await CopyAsync(false);
            Style(resume, "Kopya işlemini sürdür", false); resume.Click += async (_, _) => await CopyAsync(true);
            side.Controls.Add(detail, 0, 0); side.Controls.Add(result, 0, 1); side.Controls.Add(scan, 0, 2); side.Controls.Add(copy, 0, 3); side.Controls.Add(resume, 0, 4);
            var activity = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1, Margin = new Padding(0, 8, 0, 3) };
            activity.RowStyles.Add(new RowStyle(SizeType.Absolute, 31)); activity.RowStyles.Add(new RowStyle(SizeType.Absolute, 0)); activity.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            qrText.Text = "İşlem günlüğü"; qrText.ForeColor = Muted; qrText.Dock = DockStyle.Fill; qrText.TextAlign = ContentAlignment.MiddleLeft;
            qr.Dock = DockStyle.Fill; qr.SizeMode = PictureBoxSizeMode.Zoom; qr.BackColor = Color.White; qr.Visible = false;
            qrText.Click += (_, _) => { if (qrDialog != null) { if (!qrDialog.Visible) qrDialog.Show(this); qrDialog.Activate(); } };
            journal.Dock = DockStyle.Fill; journal.BackColor = Bg; journal.ForeColor = Ink; journal.ReadOnly = true; journal.BorderStyle = BorderStyle.None; journal.Font = new Font("Consolas", 9);
            activity.Controls.Add(qrText, 0, 0); activity.Controls.Add(journal, 0, 2);
            side.Controls.Add(activity, 0, 5);
            Style(downloads, "Steam indirmelerini aç", false);
            downloads.Click += (_, _) => { try { Process.Start(new ProcessStartInfo("steam://nav/downloads") { UseShellExecute = true }); } catch { MessageBox.Show("Steam açılamadı."); } };
            side.Controls.Add(downloads, 0, 6); body.Controls.Add(side, 1, 0); root.Controls.Add(body, 0, 3);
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
                count.Text = inventory.Count.ToString(); updates.Text = inventory.Count(g => g.UpdateHint).ToString(); ShowGames();
                status.Text = inventory.Count == 0 ? "Kurulu Steam oyunu bulunamadı." : "Kitaplık hazır";
            }
            catch { status.Text = "Steam kitaplığı okunamadı."; }
        }

        void ShowGames()
        {
            uint? selected = Selected?.AppId;
            games.Rows.Clear();
            foreach (var g in inventory.Where(g => g.Name.Contains(search.Text, StringComparison.OrdinalIgnoreCase) || g.AppId.ToString().Contains(search.Text)))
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
            scan.Enabled = !busy && g != null;
            copy.Enabled = !busy && g != null && g.StateFlags == 4 && !g.UpdateHint && g.Branch == "public";
            resume.Enabled = !busy; refresh.Enabled = !busy; search.Enabled = !busy; games.Enabled = !busy; downloads.Enabled = !busy;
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
                layout.Controls.Add(new Label { Text = "Kod yenilenebilir. Hesap bilgileri kaydedilmez.", Dock = DockStyle.Fill, ForeColor = Muted, TextAlign = ContentAlignment.MiddleCenter }, 0, 2);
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
            if (line == "STEAMPATCH_UI_AUTH_OK") { HideQr(); status.Text = "Hesap onaylandı"; Log("Steam oturumu onaylandı."); return; }
            if (line.StartsWith("STEAMPATCH_PLAN ", StringComparison.Ordinal)) { planJson = line[16..]; return; }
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
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var p = new Process { StartInfo = info };
            if (!p.Start()) throw new InvalidOperationException("Worker did not start.");
            worker = p; p.StandardInput.Close();
            async Task Pump(StreamReader reader)
            {
                while (await reader.ReadLineAsync() is { } line)
                {
                    try { HandleLine(line); } catch { lastError = "İşlem çıktısı okunamadı."; }
                }
            }
            try { await Task.WhenAll(Pump(p.StandardOutput), Pump(p.StandardError), p.WaitForExitAsync()); return p.ExitCode; }
            finally { worker = null; HideQr(); }
        }

        void StopWorker()
        {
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

        string NewWorkspace(bool marker)
        {
            LowSpacePatch.GuardMetadata(workRoot);
            Directory.CreateDirectory(workRoot);
            LowSpacePatch.GuardMetadata(workRoot);
            var lab = Path.Combine(workRoot, Guid.NewGuid().ToString("N"));
            LowSpacePatch.GuardMetadata(lab);
            if (marker) { Directory.CreateDirectory(lab); using var f = File.Open(Path.Combine(lab, ".steampatch-lab"), FileMode.CreateNew); }
            return lab;
        }

        async Task ScanAsync()
        {
            var game = Selected; if (game == null) return;
            await RunOperation(async () =>
            {
                var lab = NewWorkspace(true); planJson = null;
                Log("Kurulu oyun salt okunur taranıyor.");
                int rc = await ExecuteAsync(["-app", game.AppId.ToString(), "-dir", lab, "-plan-installed", "-qr"], lab);
                if (rc != 0 || planJson == null) throw new InvalidOperationException("Tarama başarısız (kod " + rc + ").");
                using var parsed = JsonDocument.Parse(planJson);
                var p = parsed.RootElement;
                long download = p.GetProperty("CompressedUpperBytes").GetInt64(), growth = p.GetProperty("AllocationGrowthBytes").GetInt64();
                bool fits = p.GetProperty("Fits").GetBoolean();
                bool changed = p.GetProperty("Depots").EnumerateArray().Any(d => d.GetProperty("Status").GetString() == "different");
                observations[game.AppId] = changed ? "Yeni manifest • ≤ " + FormatBytes(download) :
                    download == 0 ? "İçerik eşleşiyor" : "Onarım ≤ " + FormatBytes(download);
                Log("İndirme üst sınırı: " + FormatBytes(download));
                Log("Ek disk alanı: " + FormatBytes(growth));
                Log("64 MiB rezerv dahil: " + (fits ? "alan yeterli" : "alan yetersiz"));
            });
        }

        async Task CopyAsync(bool recover)
        {
            var game = Selected;
            if (!recover && game == null) return;
            string lab;
            if (recover)
            {
                using var dialog = new FolderBrowserDialog { Description = "İzole SteamPatch kopyasını seçin", SelectedPath = lastLab ?? workRoot };
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                lab = Path.GetFullPath(dialog.SelectedPath);
                if (!lab.StartsWith(Path.GetFullPath(workRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) { MessageBox.Show("Yalnızca SteamPatch çalışma klasörleri seçilebilir."); return; }
            }
            else
            {
                if (MessageBox.Show(this, "En fazla 2 GiB boyutlu ayrı bir oyun kopyası hazırlanır ve güncellenir. Orijinal oyun değişmez. Devam edilsin mi?", "İzole güncelleme", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
                lab = NewWorkspace(false);
            }
            lastLab = lab;
            await RunOperation(async () =>
            {
                Log("Çalışma klasörü: " + lab);
                if (!recover)
                {
                    status.Text = "Doğrulanmış kopya hazırlanıyor";
                    if (await ExecuteAsync(["--prepare-installed-copy", game.AppId.ToString(), lab], workRoot) != 0) throw new InvalidOperationException("Kopya hazırlanamadı; 2 GiB sınırı ve boş alanı kontrol edin.");
                }
                LowSpacePatch.GuardMetadata(lab);
                if (!File.Exists(Path.Combine(lab, ".steampatch-lab"))) throw new InvalidOperationException("Tamamlanmış kopya işareti bulunamadı.");
                string meta = Path.Combine(lab, ".DepotDownloader");
                using var receipt = JsonDocument.Parse(HandoffCommit.ReadProtected(Path.Combine(meta, "copy-receipt.json")));
                var r = receipt.RootElement; uint id = r.GetProperty("AppId").GetUInt32();
                string digest = r.GetProperty("AcfSHA256").GetString();
                var acf = Path.Combine(meta, "appmanifest_" + id + ".acf");
                if (File.Exists(acf + "." + digest + ".bak"))
                {
                    if (File.Exists(Path.Combine(meta, "handoff-witness.json")))
                        if (await ExecuteAsync(["--lab-recover-handoff", lab, id.ToString(), digest], lab) != 0) throw new InvalidOperationException("Teslim kurtarması başarısız.");
                    if (await ExecuteAsync(["--lab-verify-handoff", lab, id.ToString(), digest], lab) != 0) throw new InvalidOperationException("Tamamlanan kopya doğrulanamadı.");
                    Log("Kopya zaten tamamlanmış."); return;
                }
                var args = new List<string> { "-app", id.ToString(), "-dir", lab, "-lab-update-current", digest, "-steam-source", id.ToString(), "-qr", "-depot" };
                args.AddRange(r.GetProperty("Depots").EnumerateArray().Select(x => x.GetUInt32().ToString()));
                if (await ExecuteAsync(args, lab) != 0) throw new InvalidOperationException("Kopya güncellemesi durdu. Sürdür seçeneğiyle tekrar deneyebilirsiniz.");
                if (await ExecuteAsync(["--lab-verify-handoff", lab, id.ToString(), digest], lab) != 0) throw new InvalidOperationException("Son bütünlük kontrolü başarısız.");
                observations[id] = "Kopya güncellemesi başarılı";
                Log("Kopya hazır. Orijinal Steam kurulumu değiştirilmedi.");
            });
        }
    }
}
#endif

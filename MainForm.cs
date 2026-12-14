using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Lampo
{
    public sealed class MainForm : Form
    {
        readonly Engine engine = new Engine();

        readonly TextBox searchBox = new TextBox();
        readonly ComboBox typeCombo = new ComboBox();
        readonly ComboBox whereCombo = new ComboBox();
        readonly CheckBox folderCheck = new CheckBox();
        readonly Button refreshButton = new Button();
        readonly ListView list = new ListView();
        readonly StatusStrip strip = new StatusStrip();
        readonly ToolStripStatusLabel statusLabel = new ToolStripStatusLabel();
        readonly ToolStripStatusLabel countLabel = new ToolStripStatusLabel();
        readonly ToolStripStatusLabel adminLink = new ToolStripStatusLabel();
        readonly ImageList icons = new ImageList();
        readonly System.Windows.Forms.Timer debounce = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer repaint = new System.Windows.Forms.Timer();

        ResultSet results = ResultSet.Empty;
        int searchGen;
        int sortColumn = 0;
        bool sortAsc = true;
        volatile bool needRepaint;

        readonly Dictionary<string, int> iconCache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        readonly ConcurrentDictionary<string, FileStat> stats = new ConcurrentDictionary<string, FileStat>(StringComparer.OrdinalIgnoreCase);
        readonly BlockingCollection<string> statQueue = new BlockingCollection<string>();
        readonly ConcurrentDictionary<string, byte> statPending = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        sealed class FileStat { public long Size = -1; public DateTime Modified; public bool Exists; }

        static readonly string SettingsFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lampo", "impostazioni.txt");

        public MainForm()
        {
            Text = "Lampo – ricerca file";
            Font = new Font("Segoe UI", 9.5f);
            StartPosition = FormStartPosition.CenterScreen;
            float scale = DeviceDpi / 96f;
            Size = new Size((int)(1000 * scale), (int)(640 * scale));
            MinimumSize = new Size((int)(640 * scale), (int)(360 * scale));
            KeyPreview = true;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            // --- barra superiore ---
            var top = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, ColumnCount = 5, RowCount = 1,
                Padding = new Padding(8, 8, 8, 6), BackColor = Color.FromArgb(245, 247, 250)
            };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 4; i++) top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            searchBox.Font = new Font("Segoe UI", 13f);
            searchBox.Dock = DockStyle.Fill;
            searchBox.Margin = new Padding(0, 0, 8, 0);

            typeCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            typeCombo.Items.AddRange(new object[] { "Tutti i tipi", "Audio", "Video", "Immagini", "Documenti", "Cartelle", "Altri file" });
            typeCombo.SelectedIndex = 0;
            typeCombo.Width = (int)(120 * scale);
            typeCombo.Anchor = AnchorStyles.Left;
            typeCombo.Margin = new Padding(0, 4, 8, 0);

            whereCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            whereCombo.Width = (int)(210 * scale);
            whereCombo.Anchor = AnchorStyles.Left;
            whereCombo.Margin = new Padding(0, 4, 8, 0);

            folderCheck.Text = "Cerca anche nei nomi delle cartelle";
            folderCheck.AutoSize = true;
            folderCheck.Anchor = AnchorStyles.Left;
            folderCheck.Margin = new Padding(0, 6, 8, 0);

            refreshButton.Text = "Aggiorna indice";
            refreshButton.AutoSize = true;
            refreshButton.Anchor = AnchorStyles.Left;
            refreshButton.Margin = new Padding(0, 3, 0, 0);

            top.Controls.Add(searchBox, 0, 0);
            top.Controls.Add(typeCombo, 1, 0);
            top.Controls.Add(whereCombo, 2, 0);
            top.Controls.Add(folderCheck, 3, 0);
            top.Controls.Add(refreshButton, 4, 0);

            // --- elenco risultati ---
            icons.ColorDepth = ColorDepth.Depth32Bit;
            icons.ImageSize = new Size((int)(16 * scale), (int)(16 * scale));
            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.VirtualMode = true;
            list.FullRowSelect = true;
            list.HideSelection = false;
            list.SmallImageList = icons;
            list.BorderStyle = BorderStyle.None;
            list.Columns.Add("Nome", (int)(330 * scale));
            list.Columns.Add("Cartella", (int)(400 * scale));
            list.Columns.Add("Dimensione", (int)(90 * scale), HorizontalAlignment.Right);
            list.Columns.Add("Modificato", (int)(130 * scale));
            typeof(ListView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(list, true, null);

            // --- barra di stato ---
            statusLabel.Spring = true;
            statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            statusLabel.Text = "Avvio…";
            adminLink.IsLink = true;
            adminLink.Text = "Indicizzazione veloce (amministratore)";
            adminLink.ToolTipText = "Riavvia Lampo come amministratore: legge l'elenco dei file NTFS in pochi secondi";
            adminLink.Visible = !engine.IsAdmin;
            strip.Items.AddRange(new ToolStripItem[] { statusLabel, countLabel, adminLink });

            Controls.Add(list);
            Controls.Add(top);
            Controls.Add(strip);

            // --- menu contestuale ---
            var menu = new ContextMenuStrip();
            menu.Items.Add("Apri", null, (s, e) => OpenSelected());
            menu.Items.Add("Apri la cartella che lo contiene", null, (s, e) => OpenFolderSelected());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Copia file (per incollarli altrove)", null, (s, e) => CopyFiles());
            menu.Items.Add("Copia percorso completo", null, (s, e) => CopyText(SelectedPaths()));
            menu.Items.Add("Copia nome", null, (s, e) => CopyText(SelectedRows().Select(r => results.Name(r)).ToList()));
            list.ContextMenuStrip = menu;

            // --- eventi ---
            searchBox.TextChanged += (s, e) => ScheduleSearch(120);
            searchBox.KeyDown += SearchBox_KeyDown;
            typeCombo.SelectedIndexChanged += (s, e) => ScheduleSearch(0);
            whereCombo.SelectedIndexChanged += (s, e) => ScheduleSearch(0);
            whereCombo.SelectionChangeCommitted += (s, e) => savedWhere = (whereCombo.SelectedItem as WhereItem)?.Key ?? "all";
            folderCheck.CheckedChanged += (s, e) => ScheduleSearch(0);
            refreshButton.Click += (s, e) => engine.RequestRebuild();
            adminLink.Click += (s, e) => RestartAsAdmin();
            list.RetrieveVirtualItem += List_RetrieveVirtualItem;
            list.DoubleClick += (s, e) => OpenSelected();
            list.KeyDown += List_KeyDown;
            list.ColumnClick += List_ColumnClick;
            list.ItemDrag += (s, e) => DragFiles();
            debounce.Tick += (s, e) => { debounce.Stop(); RunSearch(); };
            repaint.Interval = 150;
            repaint.Tick += (s, e) => { if (needRepaint) { needRepaint = false; list.Invalidate(); } };
            repaint.Start();

            engine.Status += msg => UI(() => statusLabel.Text = msg);
            engine.Changed += () => UI(() => RunSearch(keepView: true));
            engine.DrivesChanged += () => UI(FillWhereCombo);

            var statThread = new Thread(StatWorker) { IsBackground = true, Name = "stat" };
            statThread.Start();

            LoadSettings();
            FillWhereCombo();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            SetCueBanner(searchBox, "Cerca file, brani, cartelle…  (es.: vasco albachiara   oppure   .mp3)");
            searchBox.Focus();
            engine.Start();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            SaveSettings();
            engine.Dispose();
            base.OnFormClosing(e);
        }

        void UI(Action a)
        {
            if (IsDisposed) return;
            try { BeginInvoke(a); } catch { }
        }

        // ---------------- dove cercare ----------------
        sealed class WhereItem
        {
            public string Text; public Func<List<DriveEntry>, List<string>> Pick; public string Key;
            public override string ToString() => Text;
        }

        string savedWhere = "all";

        void FillWhereCombo()
        {
            string current = savedWhere;
            whereCombo.BeginUpdate();
            whereCombo.Items.Clear();
            whereCombo.Items.Add(new WhereItem { Text = "Ovunque (tutti i dischi)", Key = "all", Pick = null });
            whereCombo.Items.Add(new WhereItem { Text = "Solo dischi interni", Key = "int", Pick = ds => ds.Where(d => !d.IsExternal).Select(d => d.Letter).ToList() });
            whereCombo.Items.Add(new WhereItem { Text = "Solo dischi esterni", Key = "ext", Pick = ds => ds.Where(d => d.IsExternal).Select(d => d.Letter).ToList() });
            foreach (var d in engine.Drives)
            {
                string letter = d.Letter;
                whereCombo.Items.Add(new WhereItem { Text = "Solo " + d, Key = letter, Pick = ds => new List<string> { letter } });
            }
            int sel = 0;
            for (int i = 0; i < whereCombo.Items.Count; i++)
                if (((WhereItem)whereCombo.Items[i]).Key == current) sel = i;
            whereCombo.SelectedIndex = sel;
            whereCombo.EndUpdate();
        }

        // ---------------- ricerca ----------------
        void ScheduleSearch(int delay)
        {
            debounce.Stop();
            if (delay <= 0) { RunSearch(); return; }
            debounce.Interval = delay;
            debounce.Start();
        }

        void RunSearch(bool keepView = false)
        {
            int gen = Interlocked.Increment(ref searchGen);
            var q = Query.Parse(searchBox.Text);
            var cat = (Category)Math.Max(0, typeCombo.SelectedIndex);
            bool inFolders = folderCheck.Checked;
            var where = whereCombo.SelectedItem as WhereItem;
            List<string> drives = where?.Pick?.Invoke(engine.Drives);
            var ix = engine.Index;
            var sw = Stopwatch.StartNew();
            int sc = sortColumn; bool sa = sortAsc;

            string keepPath = null; int keepTop = 0;
            if (keepView && list.VirtualListSize > 0)
            {
                var sel = SelectedRows().FirstOr(-1);
                if (sel >= 0 && sel < results.Count) keepPath = results.FullPath(sel);
                try { keepTop = list.TopItem?.Index ?? 0; } catch { }
            }

            Task.Run(() =>
            {
                ResultSet rs;
                try
                {
                    rs = Searcher.Run(ix, engine.Overlay, q, cat, inFolders, drives, () => Volatile.Read(ref searchGen) != gen);
                    if (rs != null && rs.Count > 0 && !(sc == 0 && sa))
                    {
                        if (sc == 1 && rs.Count <= 100000) Searcher.SortByFolder(rs, sa);
                        else if (sc == 0 && rs.Count <= 150000) Searcher.SortByName(rs, sa);
                    }
                }
                catch (Exception ex) { UI(() => statusLabel.Text = "Errore di ricerca: " + ex.Message); return; }
                if (rs == null) return;
                double ms = sw.Elapsed.TotalMilliseconds;
                UI(() =>
                {
                    if (gen != searchGen) return;
                    ShowResults(rs, keepPath, keepTop);
                    if (q.IsEmpty && cat == Category.All)
                        countLabel.Text = ix.Count > 0 ? $"{ix.Count:N0} elementi nell'indice" : "";
                    else
                        countLabel.Text = $"{rs.Count:N0} risultati ({ms:0} ms)";
                });
            });
        }

        void ShowResults(ResultSet rs, string keepPath, int keepTop)
        {
            results = rs;
            list.BeginUpdate();
            list.SelectedIndices.Clear();
            list.VirtualListSize = rs.Count;
            list.EndUpdate();
            if (keepPath != null)
            {
                // dopo un aggiornamento automatico rimane sulla stessa riga
                for (int r = 0; r < rs.Count && r < 200000; r++)
                {
                    if (string.Equals(rs.FullPath(r), keepPath, StringComparison.OrdinalIgnoreCase))
                    {
                        list.SelectedIndices.Add(r);
                        break;
                    }
                }
                if (keepTop > 0 && keepTop < rs.Count) try { list.TopItem = list.Items[keepTop]; } catch { }
            }
            else if (rs.Count > 0) list.EnsureVisible(0);
            list.Invalidate();
        }

        void List_RetrieveVirtualItem(object sender, RetrieveVirtualItemEventArgs e)
        {
            var rs = results;
            int r = e.ItemIndex;
            if (r >= rs.Count) { e.Item = new ListViewItem(new[] { "", "", "", "" }); return; }
            string name = rs.Name(r);
            string folder = rs.Folder(r);
            bool dir = rs.IsDir(r);
            string full = rs.FullPath(r);
            string size = "", date = "";
            if (stats.TryGetValue(full, out var st))
            {
                if (st.Exists)
                {
                    if (!dir && st.Size >= 0) size = FormatSize(st.Size);
                    date = st.Modified.ToString("dd/MM/yyyy HH:mm");
                }
                else date = "(non trovato)";
            }
            else if (statPending.TryAdd(full, 0)) statQueue.Add(full);
            e.Item = new ListViewItem(new[] { name, folder, size, date }, IconFor(name, dir));
        }

        static string FormatSize(long b)
        {
            if (b < 1024) return b + " B";
            if (b < 1024 * 1024) return (b / 1024.0).ToString("0") + " KB";
            if (b < 1024L * 1024 * 1024) return (b / 1048576.0).ToString("0.0") + " MB";
            return (b / 1073741824.0).ToString("0.00") + " GB";
        }

        void StatWorker()
        {
            foreach (var path in statQueue.GetConsumingEnumerable())
            {
                var st = new FileStat();
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists) { st.Exists = true; st.Size = fi.Length; st.Modified = fi.LastWriteTime; }
                    else
                    {
                        var di = new DirectoryInfo(path);
                        if (di.Exists) { st.Exists = true; st.Modified = di.LastWriteTime; }
                    }
                }
                catch { st.Exists = true; }
                stats[path] = st;
                statPending.TryRemove(path, out _);
                if (stats.Count > 50000) stats.Clear();
                needRepaint = true;
            }
        }

        void List_ColumnClick(object sender, ColumnClickEventArgs e)
        {
            if (e.Column > 1)
            {
                statusLabel.Text = "Si può ordinare per Nome o per Cartella.";
                return;
            }
            if (sortColumn == e.Column) sortAsc = !sortAsc; else { sortColumn = e.Column; sortAsc = true; }
            RunSearch();
        }

        // ---------------- tastiera ----------------
        void SearchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Down && list.VirtualListSize > 0)
            {
                list.Focus();
                list.SelectedIndices.Clear();
                list.SelectedIndices.Add(0);
                list.FocusedItem = list.Items[0];
                e.Handled = e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Enter && list.VirtualListSize > 0)
            {
                if (list.SelectedIndices.Count == 0) list.SelectedIndices.Add(0);
                if (e.Control) OpenFolderSelected(); else OpenSelected();
                e.Handled = e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Escape)
            {
                searchBox.Clear();
                e.Handled = e.SuppressKeyPress = true;
            }
        }

        void List_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                if (e.Control) OpenFolderSelected(); else OpenSelected();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.C && e.Control && e.Shift) { CopyText(SelectedPaths()); e.Handled = true; }
            else if (e.KeyCode == Keys.C && e.Control) { CopyFiles(); e.Handled = true; }
            else if (e.KeyCode == Keys.A && e.Control)
            {
                if (list.VirtualListSize <= 50000)
                    for (int i = 0; i < list.VirtualListSize; i++) list.SelectedIndices.Add(i);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Escape || (e.KeyCode == Keys.F && e.Control))
            {
                searchBox.Focus(); searchBox.SelectAll(); e.Handled = true;
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.F5) { engine.RequestRebuild(); return true; }
            if (keyData == (Keys.Control | Keys.F) || keyData == (Keys.Control | Keys.L)) { searchBox.Focus(); searchBox.SelectAll(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // ---------------- azioni ----------------
        List<int> SelectedRows()
        {
            var l = new List<int>();
            foreach (int i in list.SelectedIndices) if (i < results.Count) l.Add(i);
            return l;
        }

        List<string> SelectedPaths() => SelectedRows().Select(r => results.FullPath(r)).ToList();

        void OpenSelected()
        {
            var paths = SelectedPaths();
            if (paths.Count > 10 && MessageBox.Show(this, $"Aprire {paths.Count} elementi?", "Lampo", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            foreach (var p in paths)
            {
                try { Process.Start(new ProcessStartInfo(p) { UseShellExecute = true }); }
                catch (Exception ex) { statusLabel.Text = "Impossibile aprire: " + ex.Message; }
            }
        }

        void OpenFolderSelected()
        {
            foreach (var p in SelectedPaths().Take(5))
            {
                try { Process.Start("explorer.exe", "/select,\"" + p + "\""); }
                catch (Exception ex) { statusLabel.Text = "Impossibile aprire la cartella: " + ex.Message; }
            }
        }

        void CopyFiles()
        {
            var paths = SelectedPaths();
            if (paths.Count == 0) return;
            var sc = new StringCollection();
            sc.AddRange(paths.ToArray());
            try { Clipboard.SetFileDropList(sc); statusLabel.Text = $"{paths.Count} elementi copiati: ora puoi incollarli (Ctrl+V)"; } catch { }
        }

        void CopyText(List<string> lines)
        {
            if (lines.Count == 0) return;
            try { Clipboard.SetText(string.Join(Environment.NewLine, lines)); statusLabel.Text = "Copiato negli appunti"; } catch { }
        }

        void DragFiles()
        {
            var paths = SelectedPaths();
            if (paths.Count == 0) return;
            var data = new DataObject(DataFormats.FileDrop, paths.ToArray());
            list.DoDragDrop(data, DragDropEffects.Copy | DragDropEffects.Link);
        }

        void RestartAsAdmin()
        {
            try
            {
                SaveSettings();
                Process.Start(new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = true, Verb = "runas" });
                Close();
            }
            catch (Win32Exception) { /* annullato dall'utente */ }
        }

        // ---------------- icone ----------------
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEINFO
        {
            public IntPtr hIcon; public int iIcon; public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SHGetFileInfo(string path, uint attr, ref SHFILEINFO psfi, uint size, uint flags);

        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr h);

        int IconFor(string name, bool dir)
        {
            string key = dir ? "\\dir" : Path.GetExtension(name);
            if (string.IsNullOrEmpty(key)) key = "\\none";
            if (iconCache.TryGetValue(key, out int idx)) return idx;
            idx = -1;
            try
            {
                var info = new SHFILEINFO();
                const uint SHGFI_ICON = 0x100, SHGFI_SMALLICON = 0x1, SHGFI_USEFILEATTRIBUTES = 0x10;
                string probe = dir ? "cartella" : "file" + (key.StartsWith("\\") ? "" : key);
                SHGetFileInfo(probe, dir ? 0x10u : 0x80u, ref info, (uint)Marshal.SizeOf(info), SHGFI_ICON | SHGFI_SMALLICON | SHGFI_USEFILEATTRIBUTES);
                if (info.hIcon != IntPtr.Zero)
                {
                    using (var ic = Icon.FromHandle(info.hIcon)) icons.Images.Add((Icon)ic.Clone());
                    DestroyIcon(info.hIcon);
                    idx = icons.Images.Count - 1;
                }
            }
            catch { }
            iconCache[key] = idx;
            return idx;
        }

        // ---------------- varie ----------------
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);

        static void SetCueBanner(TextBox tb, string text) => SendMessage(tb.Handle, 0x1501, (IntPtr)1, text);

        void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsFile)) return;
                foreach (var line in File.ReadAllLines(SettingsFile))
                {
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string k = line.Substring(0, eq), v = line.Substring(eq + 1);
                    if (k == "tipo" && int.TryParse(v, out int t) && t >= 0 && t < typeCombo.Items.Count) typeCombo.SelectedIndex = t;
                    if (k == "dove") savedWhere = v;
                    if (k == "cartelle") folderCheck.Checked = v == "1";
                }
            }
            catch { }
        }

        void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile));
                File.WriteAllLines(SettingsFile, new[]
                {
                    "tipo=" + typeCombo.SelectedIndex,
                    "dove=" + savedWhere,
                    "cartelle=" + (folderCheck.Checked ? "1" : "0")
                });
            }
            catch { }
        }
    }

    static class Ext
    {
        public static int FirstOr(this IEnumerable<int> src, int def)
        {
            foreach (var x in src) return x;
            return def;
        }
    }
}

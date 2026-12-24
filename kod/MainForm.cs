using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DupeFinder
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--raport") return Report(args[1]);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }

        /// <summary>Bez okna: szuka w bazie Everything wideo o tym samym rozmiarze potwierdza je hashem i zapisuje raport. Niczego nie usuwa.</summary>
        static int Report(string file)
        {
            var sb = new StringBuilder();
            int code = 0;
            try
            {
                var ct = CancellationToken.None;
                var watch = Stopwatch.StartNew();
                var files = new List<FileEntry>();
                EverythingClient.EnsureReady(ct);
                using (var ev = new EverythingClient())
                    foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType != DriveType.CDRom))
                    {
                        long all = ev.Count("file: \"" + d.Name + "\"", ct);
                        var found = ev.Search("file: ext:" + string.Join(";", Engine.VideoExt) + " size:>=1048576 \"" + d.Name + "\"", null, ct);
                        files.AddRange(found);
                        sb.AppendLine($"Dysk {d.Name} ({DriveKinds.Name(DriveKinds.Of(d.Name.ToUpperInvariant()))}): {all} plików w Everything, {found.Count} wideo");
                    }
                sb.AppendLine($"Lista z bazy po {watch.Elapsed.TotalSeconds:0.0} s");
                var groups = Engine.FromIndex(files, new ScanOptions { SkipSystem = true, SameNameOnly = true });
                sb.AppendLine($"Kandydaci (ta sama nazwa i rozmiar): {groups.Count} grup, {MainForm.FormatSize(groups.Sum(g => g.Wasted))}; " +
                    $"czas: {watch.Elapsed.TotalSeconds:0.0} s");
                var r = new Engine(null, HashCache.DefaultFile).Confirm(groups, ct);
                sb.AppendLine($"Porównane: {r.Checked} plików; zgodne: {r.Groups.Count} grup, {MainForm.FormatSize(r.Groups.Sum(g => g.Wasted))}; " +
                    $"niepewne: {r.Uncertain.Count} grup, inna zawartość: {r.Different}; czas: {watch.Elapsed.TotalSeconds:0.0} s");
                foreach (var g in r.Groups.Concat(r.Uncertain))
                {
                    sb.AppendLine().AppendLine($"{MainForm.FormatSize(g.Size)} x {g.Files.Count}{(g.Uncertain ? "  NIEPEWNE" : "")}");
                    foreach (var f in g.Files) sb.AppendLine("  " + f.Path);
                }
            }
            catch (Exception ex) { sb.AppendLine("Błąd: " + ex.GetBaseException().Message); code = 1; }
            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
            return code;
        }
    }

    sealed class Drive
    {
        public string Root, Text;
        public long Indexed = -1;   // -1: nie wiadomo
        public override string ToString() => Text;
    }

    sealed class Row { public DupeGroup Group; public FileEntry File; public int Number; public bool Band; }

    public sealed class MainForm : Form
    {
        readonly CheckedListBox _drives = new CheckedListBox { CheckOnClick = true, IntegralHeight = false, Dock = DockStyle.Fill };
        readonly ComboBox _type = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150 };
        readonly NumericUpDown _minMb = new NumericUpDown { Maximum = 1000000, Value = 1, Width = 80, ThousandsSeparator = true };
        readonly CheckBox _sameName = new CheckBox { Text = "Tylko o tej samej nazwie (także z dopiskiem „(1)” lub „kopia”)", AutoSize = true, Checked = true };
        readonly FlowLayoutPanel _preview = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true, Margin = new Padding(0, 6, 0, 0) };
        readonly System.Windows.Forms.Timer _previewDelay = new System.Windows.Forms.Timer { Interval = 40 };
        readonly RowStyle _previewRow = new RowStyle(SizeType.Absolute, 0);
        DupeGroup _previewed;
        readonly ToolTip _tips = new ToolTip();
        int _previewedCount;
        readonly CheckBox _skipSystem = new CheckBox { Text = "Pomiń Windows, Program Files i AppData", AutoSize = true, Checked = true };
        readonly Button _scan = new Button { Text = "Szukaj duplikatów", AutoSize = true, Padding = new Padding(12, 4, 12, 4) };
        readonly Button _stop = new Button { Text = "Zatrzymaj", AutoSize = true, Padding = new Padding(12, 4, 12, 4), Enabled = false };
        readonly Button _refresh = new Button { Text = "Odśwież dyski", AutoSize = true, Padding = new Padding(6, 4, 6, 4) };
        readonly DarkProgress _bar = new DarkProgress { Dock = DockStyle.Fill, Height = 18 };
        readonly Label _status = new Label { AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(0, 4, 0, 4) };
        readonly SweepGrid _grid = new SweepGrid();
        readonly DataGridView _setGrid = new DataGridView { Dock = DockStyle.Fill, Visible = false };
        readonly Button _view = new Button { Text = "Porównaj foldery", AutoSize = true, Padding = new Padding(12, 4, 12, 4) };
        List<FolderSet> _sets = new List<FolderSet>();
        FolderWindow _folders;
        readonly Button _keepOldest = new Button { Text = "Zaznacz kopie, zostaw najstarsze", AutoSize = true, Padding = new Padding(6, 4, 6, 4) };
        readonly Button _keepNewest = new Button { Text = "Zaznacz kopie, zostaw najnowsze", AutoSize = true, Padding = new Padding(6, 4, 6, 4) };
        readonly Button _clear = new Button { Text = "Odznacz wszystko", AutoSize = true, Padding = new Padding(6, 4, 6, 4) };
        readonly Button _csv = new Button { Text = "Zapisz listę CSV", AutoSize = true, Padding = new Padding(6, 4, 6, 4) };
        readonly Button _load = new Button { Text = "Wczytaj listę CSV", AutoSize = true, Padding = new Padding(6, 4, 6, 4) };
        readonly Button _resume = new Button { Text = "Sprawdź szybko całą listę", AutoSize = true, Padding = new Padding(6, 4, 6, 4), Visible = false };
        readonly System.Windows.Forms.Timer _saveDelay = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly Protection _protection = new Protection(Protection.DefaultFile);
        int _menuRow = -1;
        bool _listLoaded;     // przed wczytaniem poprzedniej listy nic nie zapisuj
        string _loadedText;   // o wczytanej liście, pokazywane po odświeżeniu dysków
        readonly Button _delete = new Button { Text = "Przenieś zaznaczone do Kosza", AutoSize = true, Padding = new Padding(12, 4, 12, 4) };

        List<DupeGroup> _groups = new List<DupeGroup>();
        readonly List<Row> _rows = new List<Row>();
        CancellationTokenSource _cts;

        // Sprawdzanie w tle, niezależne od szukania i usuwania
        readonly HashCache _cache = new HashCache(HashCache.DefaultFile);
        readonly Checker _checker;
        readonly System.Windows.Forms.Timer _aheadDelay = new System.Windows.Forms.Timer { Interval = 400 };
        readonly System.Windows.Forms.Timer _tick = new System.Windows.Forms.Timer { Interval = 500 };
        readonly HashSet<DupeGroup> _extraQuick = new HashSet<DupeGroup>(), _extraFull = new HashSet<DupeGroup>();   // wybrane z menu
        bool _all, _paused, _dirty;    // cała lista szybko; pełne porównywanie wstrzymane; plan nieaktualny
        bool _working;                 // coś jest teraz sprawdzane
        bool _touched;                 // zmienione zaznaczenia, a opis u góry jeszcze stary
        long _fullRead;                // do paska postępu: największa pozostała ilość od początku pracy
        int _posted, _unmarked;
        string _result = "";           // co ostatnio usunięto, żeby opis sprawdzania tego nie zasłonił

        public MainForm()
        {
            Text = $"DupeFinder {typeof(MainForm).Assembly.GetName().Version.ToString(2)}: duplikaty z bazy Everything";
            SuspendLayout();
            Font = new Font("Segoe UI", 9f);
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(1240, 820);
            MinimumSize = new Size(900, 640);
            StartPosition = FormStartPosition.CenterScreen;

            _type.Items.AddRange(new object[] { "Wideo", "Zdjęcia i grafika", "Dźwięk", "Wszystkie pliki" });
            _type.SelectedIndex = 0;
            BuildLayout();
            BuildGrid();
            BuildSets();

            _scan.Click += (s, e) => Scan();
            _checker = new Checker(_cache, FileChecked);
            _stop.Click += (s, e) => StopWork();
            _tick.Tick += (s, e) => Tick();
            _tick.Start();
            _aheadDelay.Tick += (s, e) => LoadAhead();
            _refresh.Click += (s, e) => LoadDrives();
            _keepOldest.Click += (s, e) => MarkCopies(g => g.Files.First());
            _keepNewest.Click += (s, e) => MarkCopies(g => g.Files.Last());
            _clear.Click += (s, e) => { foreach (var r in _rows) r.File.Marked = false; MarksChanged(); };
            _csv.Click += (s, e) => ExportCsv();
            _delete.Click += (s, e) => DeleteMarked(this, _delete);
            _view.Click += (s, e) => SwitchView();
            _load.Click += (s, e) => LoadCsv();
            _resume.Click += (s, e) => Resume();
            _saveDelay.Tick += (s, e) => { _saveDelay.Stop(); if (!Locked) SaveList(); };
            Shown += (s, e) =>
            {
                try { _protection.Load(); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Dark.Tell(this, Text, ex.Message); }
                LoadList(); LoadDrives(); };
            FormClosed += (s, e) => _folders?.Dispose();   // samo zamknięcie tylko je chowa, a program działałby dalej
            FormClosing += (s, e) =>
            {
                _cts?.Cancel();
                _tick.Stop();
                _checker.Plan(new List<FileEntry>(), new List<FileEntry>());
                _cache.Flush();
                if (_groups.Count > 0 || _saveDelay.Enabled && !Busy) SaveList();   // pusta lista w trakcie szukania nie kasuje poprzedniej
            };
            MarksChanged();
            Dark.Apply(this);
            ResumeLayout(true);
            var area = Screen.PrimaryScreen.WorkingArea;
            Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        }

        void BuildLayout()
        {
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(10) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 150));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(_previewRow);
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var top = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
            top.Controls.Add(_drives, 0, 0);

            var opts = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(12, 0, 0, 0) };
            var line = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            line.Controls.Add(new Label { Text = "Szukaj:", AutoSize = true, Margin = new Padding(3, 7, 3, 0) });
            line.Controls.Add(_type);
            line.Controls.Add(new Label { Text = "od", AutoSize = true, Margin = new Padding(8, 7, 3, 0) });
            line.Controls.Add(_minMb);
            line.Controls.Add(new Label { Text = "MB", AutoSize = true, Margin = new Padding(3, 7, 3, 0) });
            opts.Controls.AddRange(new Control[] { line, _sameName, _skipSystem });
            top.Controls.Add(opts, 1, 0);

            var run = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 0) };
            run.Controls.AddRange(new Control[] { _scan, _stop, _refresh, _view, _resume });

            var progress = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 1, Margin = new Padding(0) };
            progress.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            progress.Controls.Add(_bar);
            progress.Controls.Add(_status);

            var bottom = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 0) };
            bottom.Controls.AddRange(new Control[] { _keepOldest, _keepNewest, _clear, _csv, _load, _delete });

            root.Controls.Add(top, 0, 0);
            root.Controls.Add(run, 0, 1);
            root.Controls.Add(progress, 0, 2);
            var lists = new Panel { Dock = DockStyle.Fill, Margin = new Padding(3) };
            _grid.Margin = new Padding(0);
            lists.Controls.Add(_grid);
            lists.Controls.Add(_setGrid);
            root.Controls.Add(lists, 0, 3);
            root.Controls.Add(_preview, 0, 4);
            root.Controls.Add(bottom, 0, 5);
            Controls.Add(root);
        }

        void BuildGrid()
        {
            _grid.Dock = DockStyle.Fill;
            _grid.VirtualMode = true;
            _grid.AllowUserToAddRows = _grid.AllowUserToDeleteRows = _grid.AllowUserToResizeRows = false;
            _grid.RowHeadersVisible = false;
            _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _grid.MultiSelect = true;
            _grid.ReadOnly = true;
            _grid.CellBorderStyle = DataGridViewCellBorderStyle.None;
            _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Usuń", SortMode = DataGridViewColumnSortMode.Programmatic, FlatStyle = FlatStyle.Flat, Width = 50 * DeviceDpi / 96 });
            void Col(string text, int width, bool right = false, bool fill = false)
            {
                var c = new DataGridViewTextBoxColumn { HeaderText = text, Width = width * DeviceDpi / 96, SortMode = DataGridViewColumnSortMode.Programmatic };
                if (right) c.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
                if (fill) c.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
                _grid.Columns.Add(c);
            }
            Col("Grupa", 60, true);
            Col("Nazwa", 300);
            Col("Folder", 300, fill: true);
            Col("Rozmiar", 90, true);
            Col("Zmodyfikowany", 130);
            Col("Zgodność", 135);

            // Siódma w kodzie, trzecia na ekranie, żeby numery pozostałych kolumn się nie zmieniły
            Col("Dysk", 62);
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Nie ruszaj", SortMode = DataGridViewColumnSortMode.Programmatic, FlatStyle = FlatStyle.Flat, Width = 100 * DeviceDpi / 96 });
            _grid.Columns[8].DisplayIndex = 1;
            _grid.Columns[7].DisplayIndex = 3;
            _grid.CellPainting += (s, e) =>
            {
                if (e.ColumnIndex != 7 || e.RowIndex < 0 || e.RowIndex >= _rows.Count) return;
                var root = _rows[e.RowIndex].File.Root;
                e.PaintBackground(e.CellBounds, true);
                int size = 16 * DeviceDpi / 96;
                var icon = new Rectangle(e.CellBounds.X + size / 3, e.CellBounds.Y + (e.CellBounds.Height - size) / 2, size, size);
                DriveKinds.Draw(e.Graphics, icon, DriveKinds.Of(root));
                var text = Rectangle.FromLTRB(icon.Right + size / 4, e.CellBounds.Top, e.CellBounds.Right, e.CellBounds.Bottom);
                TextRenderer.DrawText(e.Graphics, root.TrimEnd('\\'), Font, text, Dark.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                e.Handled = true;
            };
            _grid.CellToolTipTextNeeded += (s, e) =>
            {
                if (e.ColumnIndex == 7 && e.RowIndex >= 0 && e.RowIndex < _rows.Count) e.ToolTipText = DriveKinds.Name(DriveKinds.Of(_rows[e.RowIndex].File.Root));
            };

            _grid.CellValueNeeded += (s, e) =>
            {
                if (e.RowIndex >= _rows.Count) return;
                var r = _rows[e.RowIndex];
                switch (e.ColumnIndex)
                {
                    case 0: e.Value = r.File.Marked; break;
                    case 1: e.Value = r.Number; break;
                    case 2: e.Value = r.File.Name; break;
                    case 3: e.Value = r.File.Folder; break;
                    case 4: e.Value = FormatSize(r.File.Size); break;
                    case 5: e.Value = r.File.ModifiedLocal.ToString("yyyy-MM-dd HH:mm"); break;
                    case 7: e.Value = r.File.Root; break;
                    case 8: e.Value = r.File.Protected; break;
                    case 6: e.Value = r.File.Percent >= 0 ? $"czytam całość, {r.File.Percent}%" : StatusText(r.Group, r.File); break;
                }
            };
            _grid.CellFormatting += (s, e) =>
            {
                if (e.RowIndex < _rows.Count && _rows[e.RowIndex].Band) e.CellStyle.BackColor = Dark.Band;
                if (e.RowIndex < _rows.Count && _rows[e.RowIndex].File.Protected) e.CellStyle.ForeColor = Dark.Safe;
                if (e.RowIndex < _rows.Count && e.ColumnIndex == 6 && _rows[e.RowIndex].Group.Uncertain) e.CellStyle.ForeColor = Dark.Warning;
                if (e.RowIndex < _rows.Count && e.ColumnIndex == 6 && _rows[e.RowIndex].Group.Best(_rows[e.RowIndex].File) == Likeness.Full) e.CellStyle.ForeColor = Dark.Safe;
            };
            _grid.SweepStart = StartSweep;
            _grid.SweepTo = SweepTo;
            _grid.SweepEnd = EndSweep;
            _grid.ColumnHeaderMouseClick += (s, e) => { if (e.Button == MouseButtons.Left) SortBy(e.ColumnIndex); };
            _grid.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0 && e.ColumnIndex > 0 && e.ColumnIndex != 8) OpenFile(_rows[e.RowIndex].File); };
            _grid.CellMouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Right || e.RowIndex < 0) return;
                _menuRow = e.RowIndex;
                if (!_grid.Rows[e.RowIndex].Selected) _grid.CurrentCell = _grid[Math.Max(1, e.ColumnIndex), e.RowIndex];   // grupa wybranych wierszy zostaje
            };
            _grid.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Space && Current != null) { Toggle(Current); e.Handled = true; }
            };

            var menu = new ContextMenuStrip { Renderer = new ToolStripProfessionalRenderer(new DarkMenuColors()), ForeColor = Dark.Text, ShowImageMargin = false };
            menu.Items.Add("Otwórz plik", null, (s, e) => { if (MenuRow != null) OpenFile(MenuRow.File); });
            menu.Items.Add("Pokaż w folderze", null, (s, e) => { if (MenuRow != null) Process.Start("explorer.exe", "/select,\"" + MenuRow.File.Path + "\""); });
            menu.Items.Add("Kopiuj ścieżkę", null, (s, e) => { if (MenuRow != null) Clipboard.SetText(MenuRow.File.Path); });
            menu.Items.Add("Sprawdź tę grupę ponownie", null, (s, e) => { if (MenuRow != null) Recheck(MenuRow.Group); });
            menu.Items.Add("Porównaj całą zawartość tej grupy", null, (s, e) => { if (MenuRow != null) { _paused = false; _extraFull.Add(MenuRow.Group); Replan(); } });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Zaznacz do usunięcia duplikaty z tego folderu", null, (s, e) => { if (MenuRow != null) MarkWhere(MenuRow.File.Folder + "\\"); });
            menu.Items.Add("Zaznacz do usunięcia duplikaty z tego dysku", null, (s, e) => { if (MenuRow != null) MarkWhere(MenuRow.File.Root); });
            menu.Items.Add(new ToolStripSeparator());
            var protect = menu.Items.Add("", null, (s, e) => Protect(SelectedFiles(), true));
            var release = menu.Items.Add("", null, (s, e) => Protect(SelectedFiles(), false));
            var folderItem = menu.Items.Add("", null, (s, e) => { if (MenuRow != null) ToggleFolder(MenuRow.File); });
            menu.Opening += (s, e) =>
            {
                e.Cancel = MenuRow == null;
                if (e.Cancel) return;
                int count = SelectedFiles().Count;
                protect.Text = $"Nie ruszaj wybranych plików ({count:N0})";
                release.Text = $"Zdejmij „Nie ruszaj” z wybranych plików ({count:N0})";
                var folder = _protection.FolderOf(MenuRow.File.Path);
                folderItem.Text = folder != null ? "Zdejmij „Nie ruszaj” z folderu " + folder : "Nie ruszaj całego folderu " + MenuRow.File.Folder;
                protect.Enabled = release.Enabled = folderItem.Enabled = !Locked;
            };
            _grid.ContextMenuStrip = menu;
            _grid.CurrentCellChanged += (s, e) => { _previewDelay.Stop(); _previewDelay.Interval = 40; _previewDelay.Start(); };
            _previewDelay.Tick += (s, e) =>
            {
                _previewDelay.Stop();
                bool first = _previewDelay.Interval == 40;
                if (first && Current != null && Current.Group.NeedsQuick)
                {
                    // Szybkie sprawdzenie trwa zwykle ułamek sekundy, miniatury dopiero gdy nie rozstrzygnie albo się przeciąga
                    Replan();
                    _previewDelay.Interval = 700;
                    _previewDelay.Start();
                    return;
                }
                ShowPreview();
            };
        }

        Row Current => _grid.CurrentRow != null && _grid.CurrentRow.Index < _rows.Count ? _rows[_grid.CurrentRow.Index] : null;
        Row MenuRow => _menuRow >= 0 && _menuRow < _rows.Count ? _rows[_menuRow] : Current;
        List<FileEntry> SelectedFiles() => _grid.SelectedRows.Cast<DataGridViewRow>().Where(r => r.Index < _rows.Count).Select(r => _rows[r.Index].File).ToList();
        bool Busy => _cts != null;
        internal bool Locked => Busy;

        // ---------- Zaznaczanie ----------

        void Toggle(Row r)
        {
            if (Locked) return;
            if (r.File.Protected)
            {
                Dark.Tell(this, Text, "Ten plik ma znacznik „Nie ruszaj”, więc nie można zaznaczyć go do usunięcia.");
                return;
            }
            if (!r.File.Marked && r.Group.Files.Count(f => !f.Marked) == 1)
            {
                Dark.Tell(this, Text, "To ostatnia niezaznaczona kopia w tej grupie. Jedna musi zostać.");
                return;
            }
            r.File.Marked = !r.File.Marked;
            MarksChanged();
        }

        // ---------- Przeciąganie myszy po kwadracikach ----------
        // Jak w zdjęciach na iPhonie: wszystko od pierwszego wiersza do myszy dostaje stan pierwszego,
        // a wiersze, z których mysz się cofnie, wracają do poprzedniego. Shift bierze za początek poprzednie kliknięcie.

        int _sweepColumn, _sweepFrom, _sweepTo;
        bool _sweepValue;
        Row _anchor;          // ostatnio kliknięty kwadracik
        int _anchorColumn = -1;
        readonly List<FileEntry> _swept = new List<FileEntry>();   // zmienione w tym przeciągnięciu

        bool StartSweep(int row, int column, bool shift)
        {
            if (column != 0 && column != 8 || row >= _rows.Count) return false;
            _sweepColumn = -1;
            if (Locked) return true;
            int from = shift && _anchorColumn == column ? _rows.IndexOf(_anchor) : -1;
            _sweepColumn = column;
            _sweepFrom = from >= 0 ? from : row;
            var start = _rows[_sweepFrom];
            _sweepValue = from >= 0 ? Box(start.File) : !Box(start.File);
            _anchor = start;
            _anchorColumn = column;
            _swept.Clear();
            _grid.CurrentCell = _grid[1, row];
            SweepTo(row);
            return true;
        }

        bool Box(FileEntry f) => _sweepColumn == 0 ? f.Marked : f.Protected;

        void SetBox(FileEntry f, bool on)
        {
            if (_sweepColumn == 0) f.Marked = on; else f.Protected = on;
        }

        void SweepTo(int row)
        {
            if (Locked || _sweepColumn < 0 || row >= _rows.Count) return;
            foreach (var f in _swept) SetBox(f, !_sweepValue);
            _swept.Clear();
            _sweepTo = row;
            int step = row < _sweepFrom ? -1 : 1;
            for (int i = _sweepFrom; i != row + step; i += step)
            {
                var r = _rows[i];
                if (Box(r.File) == _sweepValue || !CanSweep(r, i == _sweepFrom)) continue;
                SetBox(r.File, _sweepValue);
                _swept.Add(r.File);
            }
            if (_sweepColumn == 0) MarksChanged(); else _grid.Invalidate();
        }

        bool CanSweep(Row r, bool first)
        {
            if (_sweepColumn == 8) return _sweepValue || _protection.FolderOf(r.File.Path) == null;
            if (!_sweepValue) return true;
            // Niepewne tylko pojedynczo; w każdej grupie jedna kopia zostaje
            return !r.File.Protected && (first || !r.Group.Uncertain) && r.Group.Files.Any(f => f != r.File && !f.Marked);
        }

        void EndSweep()
        {
            if (Locked || _sweepColumn < 0) return;
            var files = _swept.ToList();
            _swept.Clear();
            if (files.Count == 0)
            {
                // Zwykłe kliknięcie, którego nie wolno wykonać: te metody mówią dlaczego
                if (_sweepFrom != _sweepTo || Box(_rows[_sweepFrom].File) == _sweepValue) return;
                if (_sweepColumn == 0) Toggle(_rows[_sweepFrom]);
                else Protect(new[] { _rows[_sweepFrom].File }, _sweepValue);
            }
            else if (_sweepColumn == 8) Protect(files, _sweepValue);
        }

        void MarkCopies(Func<DupeGroup, FileEntry> keep)
        {
            foreach (var g in _groups.Where(g => !g.Uncertain))
            {
                // Chronione zostają zawsze; gdy jest choć jeden, nie trzeba zostawiać kolejnej kopii
                var k = g.Files.Any(f => f.Protected) ? null : keep(g);
                foreach (var f in g.Files) f.Marked = f != k && !f.Protected;
            }
            MarksChanged();
        }

        internal void Protect(ICollection<FileEntry> files, bool on)
        {
            if (Locked || files.Count == 0) return;
            if (!on)
            {
                var folder = files.Select(f => _protection.FolderOf(f.Path)).FirstOrDefault(d => d != null);
                if (folder != null)
                {
                    Dark.Tell(this, Text, $"Chroniony jest cały folder {folder}\n\nŻeby to zmienić, kliknij plik prawym przyciskiem i zdejmij „Nie ruszaj” z folderu.");
                    return;
                }
            }
            ChangeProtection(() => _protection.SetFiles(files.Select(f => f.Path), on));
        }

        void ToggleFolder(FileEntry file)
        {
            if (Locked) return;
            var folder = _protection.FolderOf(file.Path);
            ChangeProtection(() => _protection.SetFolder(folder ?? file.Folder + "\\", folder == null));
        }

        void ChangeProtection(Action change)
        {
            try
            {
                _protection.Load();   // druga otwarta kopia programu mogła coś dopisać
                change();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Dark.Tell(this, Text, "Nie udało się zapisać znacznika „Nie ruszaj”.\n\n" + ex.Message);
            }
            ApplyProtection(_groups);
            if (InSets) RefreshSets();
            MarksChanged();
        }

        internal bool IsProtected(string path) => _protection.Covers(path);

        void ApplyProtection(List<DupeGroup> groups)
        {
            foreach (var f in groups.SelectMany(g => g.Files))
            {
                f.Protected = _protection.Covers(f.Path);
                if (f.Protected) f.Marked = false;
            }
        }

        void MarkWhere(string prefix)
        {
            if (Locked) return;
            foreach (var g in _groups.Where(g => !g.Uncertain))
                foreach (var f in g.Files.Where(f => !f.Marked && !f.Protected && f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                    if (g.Files.Count(x => !x.Marked) > 1) f.Marked = true;
            MarksChanged();
        }

        internal void MarksChanged()
        {
            var marked = _rows.Where(r => r.File.Marked).ToList();
            _delete.Text = marked.Count == 0 ? "Przenieś zaznaczone do Kosza"
                : $"Przenieś zaznaczone do Kosza ({marked.Count}, {FormatSize(marked.Sum(r => r.File.Size))})";
            _delete.Enabled = marked.Count > 0 && !Locked;
            _dirty = _touched = true;
            _result = "";
            _saveDelay.Stop();
            _saveDelay.Start();
            _grid.Invalidate();
            _setGrid.InvalidateColumn(5);
            UpdateFolders();
        }

        // ---------- Zapis listy ----------

        void SaveList()
        {
            _saveDelay.Stop();
            if (!_listLoaded) return;
            try { StateStore.Save(StateStore.DefaultFile, _groups); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _status.Text = "Nie udało się zapisać listy: " + ex.Message;
            }
        }

        void LoadList()
        {
            try
            {
                var file = StateStore.SavedFile;
                var groups = StateStore.Load(file, out var saved);
                if (groups == null)
                {
                    // Nieczytelnej listy nie nadpisuj, tylko odłóż
                    if (File.Exists(file)) File.Copy(file, file + ".nieczytelna", true);
                    return;
                }
                if (groups.Count == 0) return;
                var engine = new Engine(null, _cache);
                engine.Recall(groups);
                Engine.Split(groups);
                ShowResults(groups);
                _loadedText = $"Wczytana lista z {saved:yyyy-MM-dd HH:mm}. Grupy: {groups.Count:N0}, do odzyskania {FormatSize(groups.Sum(g => g.Wasted))}."
                    + " Nowe pliki pokaże ponowne szukanie.";
                _status.Text = _loadedText;
                DropMissing(groups);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _status.Text = "Nie udało się wczytać listy: " + ex.Message; }
            finally { _listLoaded = true; }
        }

        void LoadCsv()
        {
            if (Busy) return;
            using (var d = new OpenFileDialog { Filter = "CSV|*.csv" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    var groups = StateStore.LoadCsv(d.FileName);
                    int removed = StateStore.DropMissing(groups);
                    if (groups.Count == 0)
                    {
                        Dark.Tell(this, Text, "W tym pliku nie ma listy duplikatów z DupeFindera albo wszystkich tych plików już nie ma.");
                        return;
                    }
                    if (_groups.Count > 0 && Dark.Ask(this, Text, $"Zastąpić obecną listę ({_groups.Count:N0} grup) listą z pliku ({groups.Count:N0} grup)?",
                        ("Zastąp", DialogResult.OK), ("Anuluj", DialogResult.Cancel)) != DialogResult.OK) return;
                    ShowResults(groups);
                    Remember($"Wczytana lista z CSV. Grupy: {groups.Count:N0}, do odzyskania {FormatSize(groups.Sum(g => g.Wasted))}."
                        + (removed > 0 ? $" Pliki, których już nie ma, zdjęte z listy: {removed:N0}." : ""));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Dark.Tell(this, Text, ex.Message); }
            }
        }

        /// <summary>Szuka w tle plików, których już nie ma, bo uśpiony dysk może budzić się kilkanaście sekund.</summary>
        void DropMissing(List<DupeGroup> groups)
        {
            var files = groups.SelectMany(g => g.Files).ToList();
            new Thread(() =>
            {
                var gone = StateStore.FindMissing(files);
                if (gone.Count > 0) Ui(() => RemoveMissing(groups, gone));
            }) { IsBackground = true }.Start();
        }

        void RemoveMissing(List<DupeGroup> groups, HashSet<FileEntry> gone)
        {
            if (_groups != groups) return;   // jest już inna lista
            if (Busy) { var t = new System.Windows.Forms.Timer { Interval = 1000 }; t.Tick += (s, e) => { t.Dispose(); RemoveMissing(groups, gone); }; t.Start(); return; }
            StateStore.Remove(groups, gone);
            ShowResults(groups);
            _loadedText = _status.Text = $"Pliki, których już nie ma, zdjęte z listy: {gone.Count:N0}. Grupy: {groups.Count:N0}, do odzyskania {FormatSize(groups.Sum(g => g.Wasted))}.";
        }

        /// <summary>Uzupełnia listę z CSV o wyniki z poprzednich sprawdzeń. Samo niczego nie porównuje.</summary>
        void Remember(string summary)
        {
            _loadedText = _status.Text = summary;
            var groups = _groups;
            Run(ct => new Engine(Report, _cache).Remember(groups, ct), stopped =>
            {
                new Engine(null, _cache).Recall(groups);
                Engine.Split(groups);
                ShowResults(groups);
                _status.Text = _loadedText = summary;
            });
        }

        // ---------- Zestawy folderów ----------

        bool InSets => _setGrid.Visible;
        // Własny numer, bo tabela zgłasza zmianę zaznaczenia, zanim sama przestawi bieżący wiersz
        int _setIndex = -1;
        FolderSet CurrentSet => _setIndex >= 0 && _setIndex < _sets.Count ? _sets[_setIndex] : null;
        int _setSort = 4;
        bool _setUp;

        void BuildSets()
        {
            _setGrid.VirtualMode = true;
            _setGrid.AllowUserToAddRows = _setGrid.AllowUserToDeleteRows = _setGrid.AllowUserToResizeRows = false;
            _setGrid.RowHeadersVisible = _setGrid.MultiSelect = false;
            _setGrid.ReadOnly = true;
            _setGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _setGrid.CellBorderStyle = DataGridViewCellBorderStyle.None;
            _setGrid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            foreach (var (text, width, right) in new[] { ("Zestaw", 220, false), ("Foldery", 100, false), ("Ile folderów", 95, true), ("Zbędne kopie", 105, true), ("Do odzyskania", 110, true), ("Do usunięcia", 100, true), ("Data filmów", 175, false) })
            {
                var c = new DataGridViewTextBoxColumn { HeaderText = text, Width = width * DeviceDpi / 96, SortMode = DataGridViewColumnSortMode.Programmatic };
                if (right) c.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
                if (text == "Foldery") c.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
                _setGrid.Columns.Add(c);
            }
            _setGrid.CellValueNeeded += (s, e) =>
            {
                if (e.RowIndex >= _sets.Count) return;
                var set = _sets[e.RowIndex];
                switch (e.ColumnIndex)
                {
                    case 0: e.Value = set.Name; break;
                    case 1: e.Value = string.Join("   |   ", set.Folders); break;
                    case 2: e.Value = set.Folders.Count; break;
                    case 3: e.Value = set.Copies.ToString("N0"); break;
                    case 4: e.Value = FormatSize(set.Wasted); break;
                    case 5: e.Value = set.Marked == 0 ? "" : set.Marked.ToString("N0"); break;
                    case 6: e.Value = set.Dates; break;
                }
            };
            _setGrid.ColumnHeaderMouseClick += (s, e) =>
            {
                _setUp = _setSort == e.ColumnIndex ? !_setUp : e.ColumnIndex < 2 || e.ColumnIndex == 6;
                _setSort = e.ColumnIndex;
                RefreshSets();
                if (_sets.Count > 0) _setGrid.FirstDisplayedScrollingRowIndex = 0;   // widać początek, wybrany zestaw zostaje
            };
            _setGrid.CurrentCellChanged += (s, e) =>
            {
                int row = _setGrid.CurrentCell?.RowIndex ?? -1;
                if (_fillingSets || row < 0 || row == _setIndex) return;
                _setIndex = row;
                ShowSet();
            };
            _setGrid.CellClick += (s, e) => { if (e.RowIndex >= 0) OpenFolders(); };
        }

        void SwitchView()
        {
            bool sets = !InSets;
            _grid.Visible = !sets;
            _setGrid.Visible = sets;
            _view.Text = sets ? "Pokaż listę plików" : "Porównaj foldery";
            ShowPreview();
            if (!sets) { _folders?.Hide(); _folders?.Rest(); _dirty = true; return; }
            RefreshSets();
            OpenFolders();
        }

        void OpenFolders()
        {
            if (_folders == null)
            {
                _folders = new FolderWindow(this);
                _folders.Place();
            }
            if (!_folders.Visible) _folders.Show();   // bez właściciela, żeby główne okno mogło być na wierzchu
            ShowSet();
        }

        bool _fillingSets;

        void RefreshSets()
        {
            var key = CurrentSet?.Key;
            int index = Math.Max(0, _setIndex);
            Func<FolderSet, IComparable> by = s => _setSort == 0 ? s.Name : _setSort == 1 ? s.Folders[0] : _setSort == 2 ? s.Folders.Count : _setSort == 3 ? s.Copies : _setSort == 5 ? s.Marked
                : _setSort == 6 ? (_setUp ? s.Oldest : s.Newest) : (IComparable)s.Wasted;   // od najstarszych liczy się pierwszy film, od najnowszych ostatni
            var sets = FolderSet.Build(_groups).Select(s => (Set: s, By: by(s)));
            _fillingSets = true;
            _sets = (_setUp ? sets.OrderBy(s => s.By) : sets.OrderByDescending(s => s.By)).Select(s => s.Set).ToList();
            _setGrid.RowCount = 0;
            _setGrid.RowCount = _sets.Count;
            foreach (DataGridViewColumn c in _setGrid.Columns)
                c.HeaderCell.SortGlyphDirection = c.Index != _setSort ? SortOrder.None : _setUp ? SortOrder.Ascending : SortOrder.Descending;
            // Po usunięciu zostań przy tym samym zestawie, a gdy zniknął, przy następnym
            int row = _sets.FindIndex(s => s.Key == key);
            _fillingSets = false;
            GoToSet(row >= 0 ? row : Math.Min(index, _sets.Count - 1));
        }

        void ShowSet()
        {
            _dirty = true;
            if (_folders != null && _folders.Visible) _folders.ShowSet(CurrentSet, _groups, _setIndex + 1, _sets.Count);
            _aheadDelay.Stop();
            _aheadDelay.Start();
        }

        /// <summary>Miniatury na zapas: ten zestaw, dwa następne i poprzedni, a potem reszta listy.</summary>
        void LoadAhead()
        {
            _aheadDelay.Stop();
            if (_folders == null || !_folders.Visible || _setIndex < 0) return;
            var near = new[] { 0, 1, 2, -1 }.Select(i => _setIndex + i).Where(i => i >= 0 && i < _sets.Count).Select(i => _sets[i]).ToList();
            GridThumbs.Ahead(FolderCanvas.ThumbsOf(near).Take(4000).ToList(), FolderCanvas.ThumbsOf(_sets.Skip(_setIndex + 3).Concat(_sets.Take(_setIndex))).ToList());
        }

        internal void MoveSet(int by)
        {
            int row = _setIndex + by;
            if (row >= 0 && row < _sets.Count) GoToSet(row);
        }

        void GoToSet(int row)
        {
            _setIndex = row;
            _fillingSets = true;
            if (row >= 0) _setGrid.CurrentCell = _setGrid[0, row];
            _fillingSets = false;
            ShowSet();
        }

        void UpdateFolders()
        {
            if (_folders != null && _folders.Visible) _folders.Update(_status.Text);
        }

        // ---------- Sprawdzanie w tle ----------

        void Recheck(DupeGroup g)
        {
            foreach (var f in g.Files) { f.Problem = null; f.Fresh = true; }
            g.Uncertain = false;
            _extraQuick.Add(g);
            Replan();
        }

        /// <summary>Szybko: kliknięta grupa, zaznaczone i wybrane. W całości: zaznaczone i po jednej kopii, która zostaje.</summary>
        void Replan()
        {
            _dirty = false;
            if (Locked) return;
            var current = InSets ? null : Current?.Group;
            var marked = _groups.Where(g => g.Files.Any(f => f.Marked)).ToList();
            var first = new[] { current }.Where(g => g != null).Concat(_extraQuick).Concat(_extraFull).Concat(marked).Concat(InSets && CurrentSet != null ? CurrentSet.Groups : new List<DupeGroup>());
            var quick = first.Concat(_all ? _groups : new List<DupeGroup>()).Distinct()
                .Where(g => g.NeedsQuick || g.Files.Any(f => f.Fresh)).SelectMany(g => g.Files).Where(f => f.Problem == null && (f.Print == null || f.Fresh)).ToList();
            var full = _paused ? new List<FileEntry>()
                : _extraFull.SelectMany(g => g.NeedsFull(true)).Concat(marked.SelectMany(g => g.NeedsFull(false))).Distinct().ToList();
            _checker.Plan(quick, full);
        }

        // Z wątku roboczego. Wiele skończonych plików składa się na jedno odświeżenie
        void FileChecked()
        {
            _dirty = true;
            if (Interlocked.Exchange(ref _posted, 1) != 0) return;
            Ui(() =>
            {
                _posted = 0;
                _grid.InvalidateColumn(6);
                if (InSets) return;   // okno folderów odświeża Tick
                var g = Current?.Group;
                if (g != null && (_previewed == g) != NeedsLook(g) && !g.NeedsQuick) ShowPreview();
            });
        }

        void Tick()
        {
            if (Busy) return;
            if (_dirty)
            {
                Settle();
                Replan();
            }
            var now = _checker.Now();
            bool working = now.Quick + now.Full > 0;
            GridThumbs.Idle = !working;
            if (working)
            {
                _grid.InvalidateColumn(6);
                _fullRead = Math.Max(_fullRead, now.Bytes);
                var text = now.Quick > 0 ? $"Szybkie sprawdzanie, zostało plików: {now.Quick:N0}. " : "";
                if (now.Full > 0)
                {
                    text += $"Porównuję całą zawartość zaznaczonych: zostało {now.Full:N0} plików, {FormatSize(now.Bytes)}";
                    if (now.Seconds > 0) text += $", około {FormatTime(now.Seconds)} przy {FormatSize((long)now.Rate)}/s";
                    text += ". Możesz dalej przeglądać listę.";
                }
                _bar.Value = _fullRead > 0 ? 1 - (double)now.Bytes / _fullRead : 0;
                _status.Text = text + UnmarkedText();
                _loadedText = null;
            }
            else if (_working || _touched && _groups.Any(g => g.Files.Any(f => f.Marked)))
            {
                _fullRead = 0;
                _bar.Value = 0;
                _all = false;
                _extraQuick.Clear();
                _extraFull.Clear();
                int marked = _rows.Count(r => r.File.Marked), ready = _rows.Count(r => r.Group.Ready(r.File));
                _status.Text = _result + (marked == 0 ? $"Grupy: {_groups.Count:N0}, do odzyskania {FormatSize(_groups.Sum(g => g.Wasted))}. Kliknij albo zaznacz pliki, a sprawdzę je od razu." : _paused && ready < marked ? $"Pełne porównywanie wstrzymane. W całości porównane: {ready:N0} z {marked:N0} zaznaczonych."
                    : $"W całości porównane i gotowe do przeniesienia: {ready:N0} z {marked:N0} zaznaczonych.") + UnmarkedText();
                _unmarked = 0;
            }
            if (working || _working || _touched) UpdateFolders();
            _working = working;
            _touched = false;
            _stop.Enabled = working;
            _resume.Visible = !working && (_paused || _groups.Any(g => g.NeedsQuick));
            _resume.Text = _paused ? "Wznów porównywanie" : "Sprawdź szybko całą listę";
        }

        string UnmarkedText() => _unmarked == 0 ? "" : $" Odznaczone, bo mają inną zawartość: {_unmarked:N0}.";

        /// <summary>Skutki nowych wyników: różniące się pliki tracą zaznaczenie, nieczytelne trafiają do niepewnych.</summary>
        void Settle()
        {
            int before = _unmarked;
            foreach (var g in _groups)
            {
                bool problem = false, open = false;
                foreach (var f in g.Files) { problem |= f.Problem != null; open |= f.Print == null && f.FullHash == null; }
                if (problem) g.Uncertain = true; else if (!open) g.Uncertain = false;
                foreach (var f in g.Files)
                    if (f.Marked && g.Files.All(k => k.Marked || Engine.Compare(f, k) == Likeness.Different)) { f.Marked = false; _unmarked++; }
            }
            if (_unmarked != before) MarksChanged();
        }

        void StopWork()
        {
            if (Busy) { _cts.Cancel(); return; }
            _paused = true;
            _all = false;
            _extraQuick.Clear();
            _extraFull.Clear();
            Replan();
        }

        void Resume()
        {
            if (_paused) _paused = false; else _all = true;
            Replan();
        }

        // ---------- Praca w tle ----------

        void Run(Action<CancellationToken> work, Action<bool> done)
        {
            _eta.Clear();
            var cts = _cts = new CancellationTokenSource();
            SetBusy(true);
            var t = new Thread(() =>
            {
                Exception error = null;
                try { work(cts.Token); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { error = ex is AggregateException a ? a.GetBaseException() : ex; }
                Ui(() =>
                {
                    _cts = null;
                    SetBusy(false);
                    if (cts.IsCancellationRequested) _status.Text = "Zatrzymano.";
                    if (error != null)
                    {
                        _status.Text = error.Message;
                        Dark.Tell(this, Text, error.Message);
                    }
                    else done(cts.IsCancellationRequested);
                    _grid.Invalidate();
                });
            }) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        void Ui(Action a)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); }
            catch (InvalidOperationException) { }
        }

        void SetBusy(bool busy)
        {
            // Pola z opcjami zostają czynne: ustawienia są odczytywane raz, na początku szukania
            foreach (var c in new Control[] { _scan, _refresh, _csv, _load, _resume })
                c.Enabled = !busy;
            foreach (var c in new Control[] { _keepOldest, _keepNewest, _clear }) c.Enabled = !Locked;
            _stop.Enabled = busy;
            _working = false;
            _bar.Value = 0;
            MarksChanged();
        }

        // Ostatnie 20 sekund postępu, z nich liczona jest prędkość i pozostały czas
        readonly Queue<(DateTime Time, long Done)> _eta = new Queue<(DateTime, long)>();
        DateTime _etaLast;
        string _etaStage;

        static string FormatTime(double seconds)
        {
            var t = TimeSpan.FromSeconds(Math.Min(seconds, 360000));
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours} godz. {t.Minutes} min"
                : t.TotalMinutes >= 1 ? $"{t.Minutes} min {t.Seconds} s" : $"{Math.Max(1, t.Seconds)} s";
        }

        void Report(ScanProgress p) => Ui(() =>
        {
            if (!Busy) return;
            if (p.Total > 0)
            {
                _bar.Value = (double)p.Done / p.Total;
            }
            var now = DateTime.UtcNow;
            if (_etaStage != p.Stage) { _etaStage = p.Stage; _eta.Clear(); }
            if (_eta.Count == 0 || (now - _etaLast).TotalMilliseconds >= 250) { _eta.Enqueue((now, p.Done)); _etaLast = now; }
            while (_eta.Count > 2 && (now - _eta.Peek().Time).TotalSeconds > 20) _eta.Dequeue();
            var text = p.Stage + ": " + (p.Bytes ? "przeczytane " + FormatSize(p.Done) + " z " + FormatSize(p.Total)
                : p.Total > 0 ? $"{p.Done:N0} z {p.Total:N0}" : $"{p.Done:N0}");
            double seconds = (now - _eta.Peek().Time).TotalSeconds, rate = seconds > 0 ? (p.Done - _eta.Peek().Done) / seconds : 0;
            if (seconds >= 2 && rate > 0 && p.Total > 0)
                text += $". Zostało około {FormatTime((p.Total - p.Done) / rate)} przy prędkości "
                    + (p.Bytes ? FormatSize((long)rate) + "/s." : $"{rate:N0} plików/s.");
            _status.Text = text;
            _folders?.ShowStatus(text);
        });

        void LoadDrives()
        {
            if (Busy) return;
            var uncheckedRoots = new HashSet<string>(_drives.Items.Cast<Drive>().Where((d, i) => d.Indexed != 0 && !_drives.GetItemChecked(i)).Select(d => d.Root));
            var list = new List<Drive>();
            _status.Text = "Łączę się z Everything...";
            Run(ct =>
            {
                DriveKinds.Reset();
                foreach (var d in DriveInfo.GetDrives())
                {
                    if (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable && d.DriveType != DriveType.Network) continue;
                    try
                    {
                        if (!d.IsReady) continue;
                        list.Add(new Drive
                        {
                            Root = d.Name.ToUpperInvariant(),
                            Text = $"{d.Name.Substring(0, 2)}  {(d.VolumeLabel == "" ? "bez nazwy" : d.VolumeLabel)}  ({DriveKinds.Name(DriveKinds.Of(d.Name.ToUpperInvariant()))}, {FormatSize(d.TotalSize)}, {d.DriveFormat})"
                        });
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                Ui(() => ShowDrives(list, uncheckedRoots));
                EverythingClient.EnsureReady(ct);
                using (var ev = new EverythingClient())
                    foreach (var d in list)
                    {
                        d.Indexed = ev.Count("file: \"" + d.Root + "\"", ct);
                        d.Text += d.Indexed > 0 ? $"  {d.Indexed:N0} plików w Everything" : "  brak w bazie Everything, pomijam";
                    }
            }, stopped =>
            {
                ShowDrives(list, uncheckedRoots);
                if (_loadedText != null) _status.Text = _loadedText;
                else if (!stopped) _status.Text = "Gotowe. Wybierz dyski i kliknij „Szukaj duplikatów”.";
            });
        }

        void ShowDrives(List<Drive> list, HashSet<string> uncheckedRoots)
        {
            _drives.Items.Clear();
            foreach (var d in list) _drives.Items.Add(d, d.Indexed != 0 && !uncheckedRoots.Contains(d.Root));
        }

        void Scan()
        {
            if (Busy) return;
            var drives = _drives.CheckedItems.Cast<Drive>().Where(d => d.Indexed != 0).ToList();
            if (drives.Count == 0)
            {
                Dark.Tell(this, Text, "Zaznacz przynajmniej jeden dysk, który jest w bazie Everything.");
                return;
            }
            string[] ext = new[] { Engine.VideoExt, Engine.ImageExt, Engine.AudioExt, null }[_type.SelectedIndex];
            long min = Math.Max(1, (long)_minMb.Value * 1024 * 1024);
            var opt = new ScanOptions { SameNameOnly = _sameName.Checked, SkipSystem = _skipSystem.Checked };
            var filter = "file: " + (ext == null ? "" : "ext:" + string.Join(";", ext) + " ") + "size:>=" + min;

            _loadedText = null;
            ShowResults(new List<DupeGroup>());
            List<DupeGroup> groups = null;
            int found = 0, different = 0;
            Run(ct =>
            {
                var files = new List<FileEntry>();
                EverythingClient.EnsureReady(ct);
                using (var ev = new EverythingClient())
                    foreach (var d in drives)
                        files.AddRange(ev.Search(filter + " \"" + d.Root + "\"",
                            (n, total) => Report(new ScanProgress { Stage = "Pobieram listę z Everything, dysk " + d.Root, Done = n, Total = total }), ct));
                found = files.Count;
                groups = Engine.FromIndex(files, opt);
                new Engine(null, _cache).Recall(groups);
                different = Engine.Split(groups);
            }, stopped =>
            {
                if (groups == null) return;
                ShowResults(groups);
                _status.Text = $"Pliki z bazy: {found:N0}. Grupy możliwych kopii: {groups.Count:N0}, do odzyskania {FormatSize(groups.Sum(g => g.Wasted))}. "
                    + (different > 0 ? $"Pominięte, bo mają inną zawartość: {different:N0}. " : "")
                    + "Kliknij albo zaznacz pliki, a sprawdzę je od razu.";
            });
        }

        /// <summary>Miniatury plików z wybranej grupy obok siebie, wczytywane w tle.</summary>
        void ShowPreview()
        {
            var group = Current?.Group;
            if (Locked || InSets || group == null || !NeedsLook(group)) group = null;
            if (group == _previewed && (group?.Files.Count ?? 0) == _previewedCount) return;
            _previewed = group;
            _previewedCount = group?.Files.Count ?? 0;
            foreach (var c in _preview.Controls.Cast<Control>().ToList()) c.Dispose();
            if (group == null)
            {
                Thumbnails.Show(new List<string>(), null);
                _previewRow.Height = 0;
                _preview.Parent.PerformLayout();
                return;
            }
            _previewRow.Height = 170 * DeviceDpi / 96;
            _preview.Parent.PerformLayout();

            int height = Math.Max(40, _preview.ClientSize.Height - Font.Height * 2 - 6 - SystemInformation.HorizontalScrollBarHeight), width = height * 16 / 9;
            var files = group.Files.Take(12).ToList();
            var boxes = new List<PictureBox>();
            _tips.RemoveAll();
            var tips = _tips;
            foreach (var f in files)
            {
                var cell = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Margin = new Padding(0, 0, 10, 0) };
                var box = new PictureBox { Size = new Size(width, height), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.FromArgb(40, 40, 40), Margin = new Padding(0) };
                box.DoubleClick += (s, e) => OpenFile(f);
                var label = new Label { Text = f.Name + "\n" + f.Folder, AutoSize = false, AutoEllipsis = true, Size = new Size(width, Font.Height * 2 + 4), Margin = new Padding(0, 2, 0, 0) };
                tips.SetToolTip(box, f.Path);
                tips.SetToolTip(label, f.Path);
                cell.Controls.Add(box);
                cell.Controls.Add(label);
                _preview.Controls.Add(cell);
                boxes.Add(box);
            }
            Thumbnails.Show(files.Select(f => f.Path).ToList(), (i, image, last) => Ui(() =>
            {
                var box = boxes[i];
                if (box.IsDisposed) return;
                if (image != null) box.Image = image;   // należy do Thumbnails, może być pokazana ponownie
                else if (last && box.Image == null) box.Paint += (s, e) => TextRenderer.DrawText(e.Graphics, "brak miniatury", Font, box.ClientRectangle, Color.White);
                box.Invalidate();
            }));
            // Następne grupy w dół listy przygotuj zawczasu
            int row = _grid.CurrentRow?.Index ?? 0;
            Thumbnails.Prepare(_rows.Skip(row).Take(60).Select(r => r.Group).Distinct().Where(g => g != group && NeedsLook(g)).Take(6)
                .SelectMany(g => g.Files.Take(4)).Select(f => f.Path).ToList());
        }

        /// <summary>Dokładnie potwierdzonych nie trzeba oglądać.</summary>
        static bool NeedsLook(DupeGroup g) => g.Uncertain || g.Files.Any(f => { var b = g.Best(f); return b == Likeness.Unknown || b == Likeness.Light; });

        int _sortColumn = -1;   // -1: kolejność programu, niepewne i największe na początku
        bool _sortDescending;

        void SortBy(int column)
        {
            // Pierwsze kliknięcie: rozmiar, data i zaznaczenie malejąco, reszta rosnąco. Drugie odwraca.
            if (_sortColumn == column) _sortDescending = !_sortDescending;
            else { _sortColumn = column; _sortDescending = column == 0 || column == 8 || column == 4 || column == 5; }
            var current = Current?.File;
            SortRows();
            foreach (DataGridViewColumn c in _grid.Columns)
                c.HeaderCell.SortGlyphDirection = c.Index != column ? SortOrder.None : _sortDescending ? SortOrder.Descending : SortOrder.Ascending;
            int row = _rows.FindIndex(r => r.File == current);
            if (row >= 0) _grid.CurrentCell = _grid[1, row];
            _grid.Invalidate();
        }

        /// <summary>Sortuje pliki w grupach i całe grupy według ich pierwszego pliku, więc kopie zawsze leżą obok siebie.</summary>
        void SortRows()
        {
            Func<Row, IComparable> key;
            switch (_sortColumn)
            {
                case 0: key = r => r.File.Marked; break;
                case 2: key = r => r.File.Name.ToUpper(); break;
                case 3: key = r => r.File.Folder.ToUpper(); break;
                case 4: key = r => r.File.Size; break;
                case 5: key = r => r.File.Modified; break;
                case 6: key = r => r.Group.Uncertain ? 5 : 4 - (int)r.Group.Best(r.File); break;
                case 8: key = r => r.File.Protected; break;
                case 7: key = r => (int)DriveKinds.Of(r.File.Root) + r.File.Root; break;
                default: key = r => r.Number; break;
            }
            IOrderedEnumerable<T> Order<T>(IEnumerable<T> items, Func<T, IComparable> by) => _sortDescending ? items.OrderByDescending(by) : items.OrderBy(by);
            var groups = Order(_rows.GroupBy(r => r.Number).OrderBy(g => g.Key).Select(g => Order(g, key).ToList()), g => key(g[0])).ToList();
            _rows.Clear();
            for (int i = 0; i < groups.Count; i++)
                foreach (var r in groups[i]) { r.Band = i % 2 == 1; _rows.Add(r); }
        }

        void ShowResults(List<DupeGroup> groups)
        {
            ApplyProtection(groups);
            _groups = groups;
            ThumbStore.Know(groups);
            _menuRow = -1;
            _rows.Clear();
            for (int i = 0; i < groups.Count; i++)
                foreach (var f in groups[i].Files) _rows.Add(new Row { Group = groups[i], File = f, Number = i + 1 });
            SortRows();
            _grid.RowCount = 0;
            _grid.RowCount = _rows.Count;
            _previewDelay.Stop();
            _previewDelay.Start();
            if (InSets) RefreshSets();
            MarksChanged();
            _touched = false;
        }

        /// <summary>Przenosi zaznaczone do Kosza; only: tylko te z podanych, null: wszystkie.</summary>
        internal void DeleteMarked(Form owner, Control button, HashSet<FileEntry> only = null)
        {
            if (Busy) return;
            try { _protection.Load(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Dark.Tell(owner, Text, "Nic nie usuwam, bo nie mogę odczytać listy plików „Nie ruszaj”.\n\n" + ex.Message, button);
                return;
            }
            ApplyProtection(_groups);
            Settle();
            MarksChanged();
            var marked = _rows.Where(r => r.File.Marked && only?.Contains(r.File) != false).ToList();
            if (marked.Count == 0) return;
            string Count(List<Row> rows) => $"{rows.Count:N0} ({FormatSize(rows.Sum(r => r.File.Size))})";
            var ready = marked.Where(r => r.Group.Ready(r.File)).ToList();
            var waiting = marked.Except(ready).ToList();
            HashSet<FileEntry> quick = null;   // bez pełnego porównania przenosimy tylko te
            int noBin = 0;
            if (waiting.Count == 0)
            {
                if (Dark.Ask(owner, button, Text, $"Przenieść zaznaczone pliki do Kosza?\n\nLiczba plików: {Count(ready)}. Każdy ma kopię, która zostaje i jest identyczna w całości.{BinNote(ready)}",
                    ("Przenieś do Kosza", DialogResult.OK), ("Anuluj", DialogResult.Cancel)) != DialogResult.OK) return;
            }
            else
            {
                // Bez dokładnego porównania tylko pliki po szybkim sprawdzeniu i tylko tyle, ile da się potem odzyskać z Kosza
                var known = waiting.Where(r => r.Group.Files.Any(k => !k.Marked && Engine.Compare(r.File, k) >= Likeness.Quick)).ToList();
                var fit = new List<Row>();
                foreach (var drive in ready.Concat(known).GroupBy(r => r.File.Root))
                {
                    long room = Native.BinRoom(drive.Key);
                    foreach (var r in drive)
                        if (r.File.Size <= room) { fit.Add(r); if (room != long.MaxValue) room -= r.File.Size; }
                }
                var rest = ready.Concat(known).Except(fit).ToList();
                var without = rest.Where(r => Native.BinCapacity(r.File.Root) == 0).ToList();
                var tooMany = rest.Except(without).ToList();
                string Drives(List<Row> rows) => string.Join(", ", rows.Select(r => r.File.Root.TrimEnd('\\')).Distinct());
                var left = _checker.Now().Seconds;
                var text = "Przenieść zaznaczone pliki do Kosza?\n\n"
                    + (ready.Count > 0 ? $"Porównane dokładnie, w całości: {Count(ready)}.\n" : "")
                    + (known.Count > 0 ? $"Po szybkim sprawdzeniu, bez dokładnego porównania: {Count(known)}.\n" : "")
                    + (known.Count < waiting.Count ? $"Jeszcze niesprawdzone, zostaną zaznaczone: {Count(waiting.Except(known).ToList())}.\n" : "")
                    + (_paused ? "Dokładne porównywanie jest wstrzymane." : "Dokładne porównywanie trwa w tle" + (left > 0 ? $", jeszcze około {FormatTime(left)}." : "."))
                    + (fit.Count > 0 ? "\n\nBez dokładnego porównania pliki idą do Kosza od razu i niczego więcej nie czytam. Zanim opróżnisz Kosz, zajrzyj do kilku filmów, które zostały." : "")
                    + (tooMany.Count > 0 ? $"\n\nBez dokładnego porównania nie przeniosę, bo nie zmieszczą się w Koszu ({Drives(tooMany)}): {Count(tooMany)}. Opróżnij Kosz i powtórz." : "")
                    + (without.Count > 0 ? $"\n\nNa dysku bez Kosza ({Drives(without)}) plik znika na stałe, więc potrzebne jest dokładne porównanie: {Count(without)}." : "");
                var buttons = new List<(string, DialogResult)>();
                if (fit.Count > 0) buttons.Add(($"Przenieś bez dokładnego porównania ({fit.Count:N0})", DialogResult.No));
                if (ready.Count > 0) buttons.Add(($"Tylko porównane dokładnie ({ready.Count:N0})", DialogResult.OK));
                buttons.Add(("Anuluj", DialogResult.Cancel));
                var answer = Dark.Ask(owner, button, Text, text, buttons.ToArray());
                if (answer == DialogResult.No)
                {
                    quick = new HashSet<FileEntry>(fit.Select(r => r.File));
                    noBin = rest.Count;
                    _paused = true;
                    _extraFull.Clear();
                    Replan();   // od razu, żeby po przeniesieniu nie ruszył stary plan
                }
                else if (answer != DialogResult.OK) return;
            }

            var refused = new List<string>();
            var ok = new List<FileEntry>();
            var gone = new HashSet<FileEntry>();
            var window = owner.Handle;
            var engine = new Engine(Report, _cache);
            Run(ct =>
            {
                _checker.Suspend();
                try
                {
                    using (Thumbnails.Hush())
                    {
                        ok = quick != null ? engine.AcceptMarked(_groups, quick, refused, ct)
                            : engine.VerifyMarked(_groups, true, refused, ct, true, f => only?.Contains(f) == false);
                        gone = engine.Recycle(ok, window, ct);
                    }
                }
                finally { engine.Release(); _checker.Resume(); }
            }, stopped =>
            {
                _dirty = true;
                if (stopped && gone.Count == 0) return;
                foreach (var g in _groups) g.Files.RemoveAll(gone.Contains);
                ShowResults(_groups.Where(g => g.Files.Count > 1).ToList());
                _status.Text = $"Przeniesione do Kosza: {gone.Count:N0}, razem {FormatSize(gone.Sum(f => f.Size))}.";
                if (stopped) _status.Text += " Zatrzymane, reszta została zaznaczona.";
                else if (ok.Count > gone.Count) _status.Text += $" Nieusunięte: {ok.Count - gone.Count:N0}.";
                if (noBin > 0) _status.Text += $" Zostały zaznaczone, bo Kosz na ich dysku ich nie pomieści: {noBin:N0}.";
                _result = _status.Text + " ";
                UpdateFolders();
                if (refused.Count > 0)
                    Dark.Tell(owner, Text, $"Te pliki zostały na miejscu ({refused.Count:N0}), bo nie dało się potwierdzić, że można je bezpiecznie usunąć:\n\n" +
                        string.Join("\n", refused.Take(15)) + (refused.Count > 15 ? "\n..." : ""), button);
            });
        }

        /// <summary>Uprzedza, gdy Kosz nie pomieści plików: Windows usuwa wtedy najstarsze rzeczy z Kosza na stałe albo pyta.</summary>
        static string BinNote(List<Row> rows)
        {
            var small = rows.GroupBy(r => r.File.Root).Where(g => Native.BinCapacity(g.Key) < g.Sum(r => r.File.Size)).Select(g => g.Key.TrimEnd('\\')).ToList();
            return small.Count == 0 ? "" : $"\n\nUwaga: Kosz na {string.Join(", ", small)} nie pomieści tych plików, więc części z nich nie będzie można przywrócić.";
        }

        internal void OpenFile(FileEntry f)
        {
            try { Process.Start(new ProcessStartInfo(f.Path) { UseShellExecute = true }); }
            catch (Exception ex) { Dark.Tell(this, Text, ex.Message); }
        }

        static readonly HashSet<string> Films = new HashSet<string>(Engine.VideoExt, StringComparer.OrdinalIgnoreCase);

        internal static string StatusText(DupeGroup g, FileEntry f)
        {
            if (f.Problem != null) return f.Problem;
            switch (g.Best(f))
            {
                case Likeness.Full: return "100% identyczne";
                case Likeness.Quick: return Films.Contains(Path.GetExtension(f.Name).TrimStart('.')) ? "ten sam film" : "ten sam plik";
                case Likeness.Light: return "wstępnie zgodne";
                case Likeness.Different: return "inny";
                default: return g.Uncertain ? StateStore.UncertainText : "niesprawdzone";
            }
        }

        void ExportCsv()
        {
            using (var d = new SaveFileDialog { Filter = "CSV|*.csv", FileName = "duplikaty.csv" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                var sb = new StringBuilder("Grupa;Usuń;Ścieżka;Rozmiar w bajtach;Zmodyfikowany;SHA-256 całego pliku;Zgodność\r\n");
                foreach (var r in _rows)
                    sb.Append($"{r.Number};{(r.File.Marked ? "tak" : "")};\"{r.File.Path}\";{r.File.Size};{r.File.ModifiedLocal:yyyy-MM-dd HH:mm:ss};{r.File.FullHash};{(r.Group.Uncertain ? StateStore.UncertainText : StatusText(r.Group, r.File))}\r\n");
                try { File.WriteAllText(d.FileName, sb.ToString(), new UTF8Encoding(true)); }
                catch (Exception ex) { Dark.Tell(this, Text, ex.Message); }
            }
        }

        internal static string FormatSize(long b)
        {
            string[] u = { "B", "KB", "MB", "GB", "TB" };
            double v = b;
            int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return v.ToString(i == 0 ? "0" : "0.0") + " " + u[i];
        }
    }
}

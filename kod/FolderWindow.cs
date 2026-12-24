using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace DupeFinder
{
    /// <summary>Okno na drugi ekran: foldery z tymi samymi filmami obok siebie, jako siatki małych miniatur.</summary>
    sealed class FolderWindow : Form
    {
        readonly MainForm _main;
        readonly FolderCanvas _canvas;
        readonly VScrollBar _scroll = new VScrollBar { Dock = DockStyle.Right };
        readonly TrackBar _size = new TrackBar { Minimum = 18, Maximum = 200, TickStyle = TickStyle.None, AutoSize = false, Width = 180 };
        readonly Label _title = new Label { AutoSize = true, UseMnemonic = false };
        readonly Label _info = new Label { AutoSize = false, Dock = DockStyle.Fill, AutoEllipsis = true, UseMnemonic = false };
        readonly Label _state = new Label { AutoSize = false, Dock = DockStyle.Fill, AutoEllipsis = true, UseMnemonic = false };
        readonly Button _previous = new Button { Text = "←  Poprzedni zestaw", AutoSize = true, Padding = new Padding(6, 4, 6, 4) };
        readonly Button _next = new Button { Text = "Następny zestaw  →", AutoSize = true, Padding = new Padding(6, 4, 6, 4) };
        readonly Button _clear = new Button { Text = "Odznacz ten zestaw", AutoSize = true, Padding = new Padding(6, 4, 6, 4) };
        readonly Button _delete = new Button { AutoSize = true, Padding = new Padding(12, 4, 12, 4) };
        readonly Button _all = new Button { Text = AllText, AutoSize = true, Padding = new Padding(6, 4, 6, 4), Margin = new Padding(16, 3, 3, 3) };
        readonly System.Windows.Forms.Timer _allTick = new System.Windows.Forms.Timer { Interval = 500 };
        readonly ToolTip _tips = new ToolTip();
        const string AllText = "Zrób miniatury całej listy";
        FolderSet _set;

        public FolderWindow(MainForm main)
        {
            _main = main;
            Text = "DupeFinder: porównanie folderów";
            Font = main.Font;
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.Manual;
            MinimumSize = new Size(640, 420);
            _canvas = new FolderCanvas(main, _scroll) { Dock = DockStyle.Fill };
            _canvas.Hovered += ShowInfo;
            _canvas.Resized += px => _size.Value = Math.Max(_size.Minimum, Math.Min(_size.Maximum, px));

            var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(8, 6, 8, 2) };
            _title.Margin = new Padding(12, 9, 16, 0);
            top.Controls.AddRange(new Control[] { _previous, _next, _title, new Label { Text = "Wielkość miniatur:", AutoSize = true, Margin = new Padding(3, 9, 0, 0) }, _size, _all });

            var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 3, RowCount = 2, Padding = new Padding(8, 2, 8, 6) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.RowStyles.Add(new RowStyle(SizeType.Absolute, Font.Height * 2 + 6));
            bottom.RowStyles.Add(new RowStyle(SizeType.Absolute, Font.Height + 6));
            bottom.Controls.Add(_info, 0, 0);
            bottom.Controls.Add(_state, 0, 1);
            bottom.Controls.Add(_clear, 1, 0);
            bottom.Controls.Add(_delete, 2, 0);
            bottom.SetRowSpan(_clear, 2);
            bottom.SetRowSpan(_delete, 2);

            Controls.Add(_canvas);
            Controls.Add(_scroll);
            Controls.Add(top);
            Controls.Add(bottom);

            _size.Value = 32;
            _size.ValueChanged += (s, e) => _canvas.TileHeight = _size.Value;
            _previous.Click += (s, e) => _main.MoveSet(-1);
            _next.Click += (s, e) => _main.MoveSet(1);
            _clear.Click += (s, e) =>
            {
                if (_main.Locked) return;
                _canvas.Clear();
            };
            _delete.Click += (s, e) => _main.DeleteMarked(this, _delete, new HashSet<FileEntry>(_canvas.Files));
            _tips.SetToolTip(_all, "Robi raz miniatury wszystkich filmów z listy, gdy dyski są wolne. Potem każdy zestaw pokazuje się od razu.");
            _all.Click += (s, e) => { GridThumbs.All = !GridThumbs.All; ShowAll(); };
            _allTick.Tick += (s, e) => ShowAll();
            Dark.Apply(this);
            _size.BackColor = Dark.Back;
            // Zamknięcie tylko chowa okno, żeby wróciło w to samo miejsce
            FormClosing += (s, e) => { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); _canvas.Rest(); } };
        }

        void ShowAll()
        {
            int left = GridThumbs.Left;
            if (GridThumbs.All && left == 0) GridThumbs.All = false;
            _allTick.Enabled = GridThumbs.All;
            _all.Text = GridThumbs.All ? $"Miniatury: zostało {left:N0} (zatrzymaj)" : AllText;
        }

        // Przed suwakiem i przyciskami, więc strzałki działają niezależnie od tego, co było ostatnio kliknięte
        protected override bool ProcessCmdKey(ref Message m, Keys key)
        {
            if (key != Keys.Left && key != Keys.Right) return base.ProcessCmdKey(ref m, key);
            _main.MoveSet(key == Keys.Left ? -1 : 1);
            return true;
        }

        /// <summary>Na ekranie, na którym nie ma głównego okna, a gdy jest jeden, obok środka.</summary>
        public void Place()
        {
            var home = Screen.FromControl(_main);
            var other = Screen.AllScreens.FirstOrDefault(s => !s.Equals(home));
            var area = (other ?? home).WorkingArea;
            Bounds = new Rectangle(area.X + area.Width / 20, area.Y + area.Height / 20, area.Width * 9 / 10, area.Height * 9 / 10);
            if (other != null) WindowState = FormWindowState.Maximized;
        }

        public void ShowSet(FolderSet set, List<DupeGroup> all, int number, int count)
        {
            _set = set;
            _canvas.Load(set, all);
            _title.Text = set == null ? "Nie ma folderów z kopiami." : $"Zestaw {number:N0} z {count:N0}: {set.Name}";
            _previous.Enabled = number > 1;
            _next.Enabled = number < count;
            ShowInfo(null);
            Update(null);
        }

        public void Rest() => _canvas.Rest();

        public void ShowStatus(string status) { if (_state.Text != status) _state.Text = status; }

        /// <summary>Po zmianie zaznaczeń albo wyników. status: tekst z głównego okna, null zostawia poprzedni.</summary>
        public void Update(string status)
        {
            if (status != null && _state.Text != status) _state.Text = status;
            var marked = _canvas.Files.Where(f => f.Marked).ToList();
            var text = marked.Count == 0 ? "Przenieś kopie z tego zestawu do Kosza" : $"Przenieś kopie z tego zestawu do Kosza ({marked.Count:N0}, {MainForm.FormatSize(marked.Sum(f => f.Size))})";
            if (_delete.Text != text) _delete.Text = text;
            _delete.Enabled = marked.Count > 0 && !_main.Locked;
            _clear.Enabled = marked.Count > 0 && !_main.Locked;
            _canvas.Recheck();
        }

        void ShowInfo(FolderCell cell)
        {
            if (cell == null)
            {
                _info.Text = "Zielona: duplikat (przerywana: niesprawdzony). Pomarańczowa: tylko tutaj. Szara: kopia w innym zestawie. Niebieska: „Nie ruszaj”. ×: do usunięcia.\n"
                    + "Najedź na film, żeby zobaczyć jego kopie. Kliknij albo przeciągnij, żeby zaznaczyć. Dwuklik otwiera film.";
                return;
            }
            var f = cell.File;
            var where = cell.Group == null ? "Tylko w tym folderze, zostaje." :
                cell.Alone ? "Ma inną zawartość niż plik o tej samej nazwie w: " + string.Join(", ", cell.Group.Files.Where(o => o != f).Select(o => o.Folder).Distinct()) :
                MainForm.StatusText(cell.Group, f) + ". Jest też w: " + _canvas.Where(cell);
            _info.Text = $"{f.Name}   {MainForm.FormatSize(f.Size)}   {f.ModifiedLocal:yyyy-MM-dd HH:mm}   {(f.Marked ? "Do usunięcia." : f.Protected ? "Pod „Nie ruszaj”, zostaje." : "")}\n{where}";
        }
    }

    /// <summary>Filmy leżące w tych samych folderach. Pozycje są wspólne dla wszystkich folderów, więc kopie stoją w tym samym miejscu.</summary>
    sealed class FolderSection
    {
        public int[] Panes;                    // foldery, w których są; null: część „bez kopii”, w każdym folderze inna
        public bool Elsewhere;                 // kopie w innym zestawie
        public int Films, Slots, Top;
        public int[] Hidden;                   // ile z tych filmów jest w danym folderze, ale pod „Nie ruszaj”
        public int[] Count;                    // dla części bez wspólnych filmów: ile w którym folderze
    }

    /// <summary>Miejsce w siatce. Group null: film jest tylko w tym folderze.</summary>
    sealed class FolderCell
    {
        public FileEntry File;
        public DupeGroup Group;
        public bool Elsewhere;   // kopia leży poza tym zestawem
        public int Pane, Index, Slot;
        public FolderSection Section;
        public int X, Y;                 // miejsce względem początku listy w folderze
        public Bitmap Source, Scaled;    // miniatura i jej gotowa wersja w wielkości kafelka
        public Look Drawn;               // co jest teraz narysowane
        /// <summary>Nie ma kopii: jest tylko tutaj albo plik o tej samej nazwie okazał się inny.</summary>
        public bool Alone => Group == null || Group.Best(File) == Likeness.Different;
    }

    /// <summary>Wszystko, od czego zależy wygląd miniatury. Bez zmiany nie trzeba jej rysować od nowa.</summary>
    struct Look : IEquatable<Look>
    {
        public Bitmap Image;
        public bool Missing, Marked, Alone, Unknown;
        public bool Equals(Look o) => Image == o.Image && Missing == o.Missing && Marked == o.Marked && Alone == o.Alone && Unknown == o.Unknown;
    }

    sealed class FolderCanvas : Control
    {
        readonly MainForm _main;
        readonly VScrollBar _bar;
        readonly System.Windows.Forms.Timer _load = new System.Windows.Forms.Timer { Interval = 60 };
        readonly System.Windows.Forms.Timer _autoScroll = new System.Windows.Forms.Timer { Interval = 60 };
        readonly ContextMenuStrip _menu;
        FolderSet _set;
        List<List<FolderCell>> _panes = new List<List<FolderCell>>();   // w kolejności na ekranie
        List<FolderSection> _sections = new List<FolderSection>();
        List<DupeGroup> _outside = new List<DupeGroup>();
        List<List<FileEntry>> _singles;
        // Gotowe obrazy: zwykły i przygaszony. Ruch myszy tylko je kopiuje, zamiast rysować tysiące miniatur od nowa
        BufferedGraphics _picture, _faded;
        Size _pictureSize;
        bool _drawn, _fadedDrawn;
        int _drawnAt;         // przewinięcie, dla którego narysowano obraz
        readonly Dictionary<FolderSection, Bitmap> _labels = new Dictionary<FolderSection, Bitmap>();   // gotowe literki, wspólne dla całej części
        List<FolderCell> _lit = new List<FolderCell>();   // miniatura pod myszą i jej kopie
        int _shape;
        int[] _hidden = new int[0];   // ile filmów „Nie ruszaj” pominięto w każdym folderze
        List<DupeGroup> _groups = new List<DupeGroup>();
        int _tile = 32, _version, _posted;
        int _kept = -1;          // wybrany folder, który zostaje
        List<string> _folders = new List<string>();   // folder każdego panelu
        bool _split;             // kopie leżą w jednym folderze: pierwsze sztuki w A, reszta w B
        FolderCell _hover, _menuCell;
        int _hoverButton = -1;

        public event Action<FolderCell> Hovered;
        public event Action<int> Resized;

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr h, string app, string list);

        [DllImport("gdi32.dll")]
        static extern bool BitBlt(IntPtr to, int x, int y, int width, int height, IntPtr from, int fromX, int fromY, uint operation);

        public FolderCanvas(MainForm main, VScrollBar bar)
        {
            _main = main;
            _bar = bar;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            _bar.ValueChanged += (s, e) => { Hover(null); Scrolled(); Later(); };
            _load.Tick += (s, e) => { _load.Stop(); LoadThumbs(); };
            _autoScroll.Tick += (s, e) => { var p = PointToClient(MousePosition); if (!SweepBy(p)) _autoScroll.Stop(); };
            _menu = new ContextMenuStrip { Renderer = new ToolStripProfessionalRenderer(new DarkMenuColors()), ForeColor = Dark.Text, ShowImageMargin = false };
            _menu.Items.Add("Otwórz film", null, (s, e) => _main.OpenFile(_menuCell.File));
            _menu.Items.Add("Pokaż w folderze", null, (s, e) => System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + _menuCell.File.Path + "\""));
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add("", null, (s, e) => _main.Protect(new[] { _menuCell.File }, !_menuCell.File.Protected));
        }

        public int TileHeight
        {
            get => _tile;
            set
            {
                // Ten sam film zostaje na górze po zmianie wielkości
                var top = _panes.SelectMany(p => p).FirstOrDefault(c => Place(c).Bottom > Body(c.Pane).Top);
                _tile = value;
                Arrange();
                if (top != null) _bar.Value = Math.Max(0, Math.Min(MaxScroll, Place(top).Y - Body(top.Pane).Y + _bar.Value - Title));
                Redraw();
                Later();
            }
        }

        public IEnumerable<FileEntry> Files => _panes.SelectMany(p => p).Where(c => c.Group != null).Select(c => c.File);

        // ---------- Zawartość ----------

        public void Load(FolderSet set, List<DupeGroup> all)
        {
            bool same = set != null && _set != null && set.Key == _set.Key;
            _set = set;
            _version++;
            _hover = null;
            _lit.Clear();
            _anchor = null;
            if (!same) _kept = -1;
            _panes = new List<List<FolderCell>>();
            _sections = new List<FolderSection>();
            _groups = new List<DupeGroup>();
            _outside = new List<DupeGroup>();
            if (!same) _singles = null;
            _split = set != null && set.Folders.Count == 1;
            _folders = set == null ? new List<string>() : _split ? new List<string> { set.Folders[0], set.Folders[0] } : set.Folders;
            if (set != null)
            {
                var folders = new HashSet<string>(set.Folders, StringComparer.OrdinalIgnoreCase);
                foreach (var g in all)
                {
                    int inside = g.Files.Count(f => folders.Contains(f.Folder));
                    // Kopie z samego jednego folderu mają własny zestaw
                    if (!_split && inside > 1 && inside == g.Files.Count && g.Files.All(f => string.Equals(f.Folder, g.Files[0].Folder, StringComparison.OrdinalIgnoreCase))) continue;
                    if (inside > 1) _groups.Add(g); else if (inside == 1) _outside.Add(g);
                }
                Compose();
                FindSingles(set, all);
            }
            Arrange();
            if (!same) _bar.Value = 0;
            Redraw();
            Later();
        }

        /// <summary>Układa filmy w części: najpierw te, które są we wszystkich folderach, na końcu te bez kopii.</summary>
        void Compose()
        {
            _hover = _anchor = _from = null;
            _lit.Clear();
            _sections = new List<FolderSection>();
            _panes = _folders.Select(f => new List<FolderCell>()).ToList();
            var pane = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _set.Folders.Count; i++) pane[_set.Folders[i]] = i;

            void Add(FolderSection section, int i, FileEntry file, DupeGroup group, int slot)
            {
                _panes[i].Add(new FolderCell { File = file, Group = group, Elsewhere = section.Elsewhere, Pane = i, Index = _panes[i].Count, Slot = slot, Section = section });
                section.Slots = Math.Max(section.Slots, slot + 1);
            }

            var alone = new List<(FileEntry File, DupeGroup Group)>();
            var shared = new List<(int[] Panes, DupeGroup Group, List<(FileEntry File, int Pane)> Files, List<int> Hidden)>();
            var outside = new List<(FileEntry File, DupeGroup Group)>();
            _hidden = new int[_panes.Count];
            foreach (var g in _groups.Concat(_outside))
                foreach (var same in SameContent(g))
                {
                    var files = same.Where(f => pane.ContainsKey(f.Folder)).ToList();
                    var seen = files.Where(f => !f.Protected).ToList();
                    if (seen.Count == 0) { foreach (var f in files) _hidden[pane[f.Folder]]++; continue; }
                    // Pliki „Nie ruszaj” widać tylko tam, gdzie bez nich film stałby sam, bez kopii obok
                    int Sides(List<FileEntry> l) => _split ? Math.Min(2, l.Count) : l.Select(f => pane[f.Folder]).Distinct().Count();
                    if (Sides(seen) > 1 || Sides(files) < 2)
                    {
                        foreach (var f in files.Where(f => f.Protected)) _hidden[pane[f.Folder]]++;
                        files = seen;
                    }
                    if (same.Count == 1) alone.Add((files[0], g));
                    else if (Sides(files) < 2 && same.Any(f => !pane.ContainsKey(f.Folder))) outside.AddRange(files.Select(f => (f, g)));
                    else
                    {
                        var placed = _split ? files.OrderBy(f => f.Name.Length).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Select((f, i) => (File: f, Pane: Math.Min(i, 1))).ToList()
                            : files.Select(f => (File: f, Pane: pane[f.Folder])).ToList();
                        var homes = placed.Select(x => x.Pane).Distinct().OrderBy(i => i).ToArray();
                        shared.Add((homes, g, placed, same.Where(f => f.Protected && !files.Contains(f) && pane.ContainsKey(f.Folder)).Select(f => pane[f.Folder]).Distinct().ToList()));
                    }
                }
            var singles = new List<(FileEntry File, DupeGroup Group)>();
            foreach (var f in (_singles ?? new List<List<FileEntry>>()).SelectMany(l => l))
                if (_main.IsProtected(f.Path)) _hidden[pane[f.Folder]]++; else singles.Add((f, null));
            _shape = Shape();
            foreach (var part in shared.GroupBy(x => string.Join(",", x.Panes)).OrderByDescending(p => p.First().Panes.Length).ThenBy(p => p.First().Panes[0]).ThenBy(p => p.Key))
            {
                var section = new FolderSection { Panes = part.First().Panes, Films = part.Count(), Hidden = new int[_panes.Count] };
                foreach (var x in part)
                    foreach (var i in x.Hidden) section.Hidden[i]++;
                _sections.Add(section);
                foreach (var x in part.OrderBy(x => x.Files[0].File.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    int start = section.Slots;
                    foreach (var i in x.Panes)
                    {
                        int slot = start;
                        foreach (var f in x.Files.Where(f => f.Pane == i)) Add(section, i, f.File, x.Group, slot++);
                    }
                }
            }

            void Own(FolderSection section, IEnumerable<(FileEntry File, DupeGroup Group)> items)
            {
                section.Count = new int[_panes.Count];
                foreach (var x in items.OrderBy(x => x.File.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    int i = pane[x.File.Folder];
                    Add(section, i, x.File, x.Group, section.Count[i]++);
                }
                if (section.Slots > 0) _sections.Add(section);
            }
            Own(new FolderSection { Elsewhere = true }, outside);
            Own(new FolderSection(), alone.Concat(singles));
        }

        static string Letter(int i) => i < 26 ? ((char)('A' + i)).ToString() : (i + 1).ToString();

        static string Letters(IEnumerable<int> panes)
        {
            var l = panes.Select(Letter).ToList();
            return l.Count < 2 ? string.Concat(l) : string.Join(", ", l.Take(l.Count - 1)) + " i " + l[l.Count - 1];
        }

        /// <summary>Dzieli grupę na pliki o tej samej zawartości. Niesprawdzone zostają razem, dopóki nie wyjdzie różnica.</summary>
        static List<List<FileEntry>> SameContent(DupeGroup g)
        {
            var parts = new List<List<FileEntry>>();
            foreach (var f in g.Files)
            {
                var part = parts.FirstOrDefault(p => p.All(o => Engine.Compare(o, f) != Likeness.Different));
                if (part == null) parts.Add(new List<FileEntry> { f }); else part.Add(f);
            }
            return parts;
        }

        /// <summary>Skrót podziału, żeby zauważyć, że sprawdzanie w tle znalazło różnicę.</summary>
        int Shape()
        {
            int shape = 17;
            foreach (var g in _groups.Concat(_outside))
                foreach (var part in SameContent(g))
                    foreach (var f in part) shape = unchecked(shape * 31 + g.Files.IndexOf(part[0]) * 2 + (f.Protected ? 1 : 0));
            return shape;
        }

        /// <summary>Po nowych wynikach: film, który okazał się inny, przechodzi do właściwej części.</summary>
        public void Recheck()
        {
            if (_set != null && _from == null && Shape() != _shape)
            {
                Compose();
                Arrange();
                Later();
                Redraw();
            }
            else Touch();
        }

        /// <summary>Gdzie są kopie: litera i ścieżka, a w tym samym folderze nazwy.</summary>
        public string Where(FolderCell c) => _split && c.Group.Files.All(f => string.Equals(f.Folder, c.File.Folder, StringComparison.OrdinalIgnoreCase))
            ? "tym samym folderze jako " + string.Join(", ", c.Group.Files.Where(f => f != c.File).Select(f => f.Name)) : string.Join(", ", c.Group.Files.Where(f => f != c.File).Select(f =>
        {
            int i = _set.Folders.FindIndex(d => string.Equals(d, f.Folder, StringComparison.OrdinalIgnoreCase));
            return (i >= 0 ? Letter(i) + " " : "") + f.Folder;
        }).Distinct());

        string SectionText(FolderSection s, int pane)
        {
            if (s.Panes == null) return s.Count[pane] == 0 ? "" : (s.Elsewhere ? "Kopie w innym zestawie: " : "Tylko tutaj: ") + s.Count[pane].ToString("N0");
            if (!s.Panes.Contains(pane)) return s.Hidden[pane] == 0 ? $"Są w {Letters(s.Panes)}, a tutaj nie: {s.Films:N0}" : $"Są w {Letters(s.Panes)}: {s.Films:N0}, tutaj pod „Nie ruszaj”: {s.Hidden[pane]:N0}";
            return (s.Panes.Length == 1 ? "Powtórzone w tym folderze: " : "Te same co w " + Letters(s.Panes.Where(i => i != pane)) + ": ") + s.Films.ToString("N0");
        }

        /// <summary>Pozostałe filmy z tych folderów, czyli takie bez kopii, z bazy Everything.</summary>
        void FindSingles(FolderSet set, List<DupeGroup> all)
        {
            int version = _version;
            var known = new HashSet<string>(all.SelectMany(g => g.Files).Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            var ext = Path.GetExtension(set.Groups[0].Files[0].Name).TrimStart('.');
            var kind = new[] { Engine.VideoExt, Engine.ImageExt, Engine.AudioExt }.FirstOrDefault(k => k.Contains(ext, StringComparer.OrdinalIgnoreCase));
            var t = new Thread(() =>
            {
                var found = new List<List<FileEntry>>();
                try
                {
                    using (var ev = new EverythingClient())
                        foreach (var folder in set.Folders)
                        {
                            if (version != _version) return;
                            found.Add(ev.Search("file: " + (kind == null ? "" : "ext:" + string.Join(";", kind) + " ") + "parent:\"" + folder + "\"", null, CancellationToken.None)
                                .Where(f => f.Size > 0 && !known.Contains(f.Path) && string.Equals(f.Folder, folder, StringComparison.OrdinalIgnoreCase)).ToList());
                        }
                }
                catch (Exception) { return; }   // bez Everything okno nadal pokazuje kopie
                Post(() =>
                {
                    if (version != _version) return;
                    if (_from != null) return;   // nie przestawiaj miniatur w trakcie przeciągania
                    _singles = found;
                    Compose();
                    Arrange();
                    Redraw();
                    Later();
                });
            }) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        void Post(Action a)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); }
            catch (InvalidOperationException) { }
        }

        // ---------- Układ ----------

        int Unit(int px) => px * DeviceDpi / 96;
        int Header => Font.Height * 2 + Unit(18);
        Size Tile => new Size(Unit(_tile) * 16 / 9, Unit(_tile));
        Size Pitch => new Size(Tile.Width + Unit(4), Tile.Height + Unit(4));
        int Across => Math.Max(1, Math.Min(_panes.Count, Math.Max(_panes.Count <= 3 ? _panes.Count : 1, ClientSize.Width / Unit(300))));
        int Down => (_panes.Count + Across - 1) / Across;

        // Policzone raz w Arrange, bo rysowanie i mysz pytają o to dla każdej miniatury
        Rectangle[] _paneAt = new Rectangle[0], _bodyAt = new Rectangle[0], _keepAt = new Rectangle[0];
        Size _tileSize;

        void Measure()
        {
            int n = _panes.Count, across = Across, down = Down;
            int w = ClientSize.Width / across, h = n == 0 ? 0 : ClientSize.Height / down, header = Header;
            int button = TextRenderer.MeasureText("Zostaw ten folder", Font).Width + Unit(18);
            _tileSize = Tile;
            _paneAt = Enumerable.Range(0, n).Select(i => new Rectangle(i % across * w + Unit(4), i / across * h + Unit(2), w - Unit(8), h - Unit(6))).ToArray();
            _bodyAt = _paneAt.Select(p => Rectangle.FromLTRB(p.X + Unit(4), p.Y + header, p.Right - Unit(2), p.Bottom - Unit(2))).ToArray();
            _keepAt = _paneAt.Select(p => new Rectangle(p.Right - button - Unit(6), p.Y + Unit(6), button, Font.Height + Unit(10))).ToArray();
        }

        Rectangle Pane(int i) => _paneAt[i];
        Rectangle Body(int i) => _bodyAt[i];
        Rectangle KeepButton(int i) => _keepAt[i];
        int Title => Font.Height + Unit(8);

        int MaxScroll => Math.Max(0, _bar.Maximum - _bar.LargeChange + 1);

        Rectangle Place(FolderCell c)
        {
            var b = _bodyAt[c.Pane];
            return new Rectangle(b.X + c.X, b.Y + c.Y - _bar.Value, _tileSize.Width, _tileSize.Height);
        }

        void Arrange()
        {
            Measure();
            foreach (var l in _labels.Values) l.Dispose();
            _labels.Clear();
            if (_panes.Count == 0) { _bar.Maximum = 0; _bar.Enabled = false; return; }
            int all = 0, page = Math.Max(1, Body(0).Height), title = Title;
            var pitch = Pitch;
            int row = Math.Max(1, Body(0).Width / pitch.Width);
            foreach (var s in _sections) { s.Top = all; all += title + (s.Slots + row - 1) / row * pitch.Height + Unit(4); }
            foreach (var c in _panes.SelectMany(p => p))
            {
                c.X = c.Slot % row * pitch.Width;
                c.Y = c.Section.Top + title + c.Slot / row * pitch.Height;
            }
            _bar.SmallChange = pitch.Height;
            _bar.LargeChange = page;
            _bar.Maximum = Math.Max(all, page) - 1;
            _bar.Enabled = all > page;
            if (_bar.Value > MaxScroll) _bar.Value = MaxScroll;
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Arrange(); Redraw(); Later(); }

        /// <summary>Odstęp należy do sąsiedniej miniatury, żeby podświetlenie nie migało między nimi.</summary>
        FolderCell CellAt(Point p)
        {
            int gap = Unit(2);
            for (int i = 0; i < _panes.Count; i++)
                if (Body(i).Contains(p)) return _panes[i].FirstOrDefault(c => Rectangle.Inflate(Place(c), gap, gap).Contains(p));
            return null;
        }

        /// <summary>Ostatnia miniatura przed tym miejscem, licząc wierszami.</summary>
        int IndexAt(int pane, Point p)
        {
            int last = 0;
            foreach (var c in _panes[pane])
            {
                var r = Place(c);
                if (r.Bottom < p.Y || r.Top <= p.Y && r.Left <= p.X) last = c.Index;
            }
            return last;
        }

        /// <summary>Coś się zmieniło, narysuj wszystko od nowa.</summary>
        void Redraw() { _drawn = false; Invalidate(); }

        /// <summary>Przesuwa to, co już narysowane, i dorysowuje tylko odsłonięty pasek.</summary>
        void Scrolled()
        {
            int move = _bar.Value - _drawnAt;
            if (!_drawn || move == 0) { Invalidate(); return; }
            var g = _picture.Graphics;
            for (int i = 0; i < _panes.Count; i++)
            {
                var b = Body(i);
                int keep = b.Height - Math.Abs(move);
                if (keep <= 0) { DrawBody(g, i, b); continue; }
                var hdc = g.GetHdc();
                try { BitBlt(hdc, b.X, move > 0 ? b.Y : b.Y - move, b.Width, keep, hdc, b.X, move > 0 ? b.Y + move : b.Y, 0x00CC0020); }
                finally { g.ReleaseHdc(hdc); }
                DrawBody(g, i, new Rectangle(b.X, move > 0 ? b.Y + keep : b.Y, b.Width, Math.Abs(move)));
            }
            _drawnAt = _bar.Value;
            _fadedDrawn = false;
            Invalidate();
        }

        /// <summary>Rysuje tylko miniatury, które wyglądają teraz inaczej, i nagłówki folderów.</summary>
        void Touch()
        {
            if (!_drawn) { Invalidate(); return; }
            using (var letters = LetterFont())
                for (int i = 0; i < _panes.Count; i++)
                {
                    foreach (var c in OnScreen(i))
                    {
                        if (LookOf(c).Equals(c.Drawn)) continue;
                        DrawInto(_picture.Graphics, c, letters);
                        if (_fadedDrawn)
                        {
                            DrawInto(_faded.Graphics, c, letters);
                            using (var fade = new SolidBrush(Fade)) _faded.Graphics.FillRectangle(fade, Rectangle.Intersect(Place(c), Body(i)));
                        }
                        Invalidate(Place(c));
                    }
                    TouchHeader(i);
                }
        }

        void TouchHeaders()
        {
            if (!_drawn) return;
            for (int i = 0; i < _panes.Count; i++) TouchHeader(i);
        }

        void DrawInto(Graphics g, FolderCell c, Font letters)
        {
            g.SetClip(Body(c.Pane));
            DrawTile(g, c, letters);
            g.ResetClip();
        }

        void TouchHeader(int i)
        {
            var p = Pane(i);
            var area = Rectangle.FromLTRB(p.X, p.Y, p.Right, Body(i).Top);
            foreach (var g in new[] { _picture.Graphics, _fadedDrawn ? _faded.Graphics : null }.Where(g => g != null))
            {
                using (var panel = new SolidBrush(Dark.Panel)) g.FillRectangle(panel, area);
                DrawHeader(g, i, p);
            }
            Invalidate(area);
        }

        // ---------- Miniatury ----------

        public void Rest()
        {
            GridThumbs.Want(new string[0], false, null);
            GridThumbs.Ahead(new string[0], new string[0]);
        }

        void Later() { _load.Stop(); _load.Start(); }

        IEnumerable<FolderCell> OnScreen(int pane)
        {
            var b = Body(pane);
            int top = _bar.Value - _tileSize.Height, bottom = _bar.Value + b.Height;
            return _panes[pane].Where(c => c.Y > top && c.Y < bottom);
        }

        static IEnumerable<FileEntry> SameAs(DupeGroup g, FileEntry file) =>
            g == null ? new[] { file } : g.Files.Where(f => f == file || f.Problem == null && Engine.Compare(f, file) >= Likeness.Light);

        /// <summary>Potwierdzone kopie mają ten sam obraz, więc wystarczy jedna miniatura na film: już zapamiętana albo z najszybszego dysku.</summary>
        static string ThumbOf(DupeGroup g, FileEntry file)
        {
            string best = null;
            int rank = 0;
            foreach (var f in SameAs(g, file))
            {
                int r = ThumbStore.Has(f.Path) ? 3 : ThumbStore.OnSsd(f.Path) ? 2 : 1;
                if (r > rank) { best = f.Path; rank = r; }
            }
            return best ?? file.Path;
        }

        static string ThumbOf(FolderCell c) => ThumbOf(c.Group, c.File);

        internal static IEnumerable<string> ThumbsOf(IEnumerable<FolderSet> sets) =>
            sets.SelectMany(s => s.Groups).Distinct().SelectMany(g => g.Files.Select(f => ThumbOf(g, f)).Distinct());

        bool LargeThumbs => Tile.Height > GridThumbs.SmallHeight;

        void LoadThumbs()
        {
            if (!Visible || _panes.Count == 0) return;
            GridThumbs.Want(Enumerable.Range(0, _panes.Count).SelectMany(OnScreen).Select(ThumbOf), LargeThumbs, () =>
            {
                if (Interlocked.Exchange(ref _posted, 1) == 0) { Thread.Sleep(30); Post(() => { _posted = 0; Touch(); }); }
            });
        }

        // ---------- Rysowanie ----------

        static readonly Color Red = Color.FromArgb(235, 70, 70);

        static readonly Color Copy = Color.FromArgb(66, 122, 80), CopyText = Color.FromArgb(135, 185, 145), Single = Color.FromArgb(150, 118, 66), Fade = Color.FromArgb(165, Dark.Back), Stays = Color.FromArgb(85, 155, 255);
        // Kolory liter folderów, inne niż czerwony, pomarańczowy, zielony i niebieski, które coś znaczą
        static readonly Color[] Tints = { Color.FromArgb(245, 135, 210), Color.FromArgb(90, 215, 220), Color.FromArgb(180, 155, 255), Color.FromArgb(232, 224, 130), Color.FromArgb(200, 200, 208) };
        static Color Tint(int pane) => Tints[pane % Tints.Length];

        protected override void OnPaint(PaintEventArgs e)
        {
            if (ClientSize.Width < 1 || ClientSize.Height < 1) return;
            if (_picture == null || _pictureSize != ClientSize)
            {
                _picture?.Dispose();
                _faded?.Dispose();
                _picture = Buffer();
                _faded = null;
                _pictureSize = ClientSize;
                _drawn = false;
            }
            if (!_drawn)
            {
                DrawAll(_picture.Graphics);
                _drawn = true;
                _drawnAt = _bar.Value;
                _fadedDrawn = false;
            }
            if (_hover == null) { _picture.Render(e.Graphics); return; }
            if (!_fadedDrawn)
            {
                if (_faded == null) _faded = Buffer();
                _picture.Render(_faded.Graphics);
                using (var fade = new SolidBrush(Fade))
                    for (int i = 0; i < _panes.Count; i++) _faded.Graphics.FillRectangle(fade, Body(i));
                _fadedDrawn = true;
            }
            // Kopie zostają wyraźne, reszta przygasa
            _faded.Render(e.Graphics);
            using (var edge = new Pen(Color.White, Unit(2)))
            using (var letters = LetterFont())
                foreach (var c in _lit)
                {
                    if (!e.ClipRectangle.IntersectsWith(Place(c))) continue;
                    e.Graphics.SetClip(Rectangle.Intersect(Body(c.Pane), e.ClipRectangle));
                    DrawTile(e.Graphics, c, letters);
                    Frame(e.Graphics, edge, Place(c));
                    e.Graphics.ResetClip();
                }
        }

        BufferedGraphics Buffer()
        {
            using (var g = CreateGraphics()) return BufferedGraphicsManager.Current.Allocate(g, ClientRectangle);
        }

        /// <summary>Podświetla miniaturę i jej kopie. Odświeża tylko te miejsca, a całość dopiero przy wejściu i wyjściu.</summary>
        void Hover(FolderCell c)
        {
            if (c == _hover) return;
            if (c == null || _hover == null) Invalidate(); else foreach (var o in _lit) Invalidate(Place(o));
            _hover = c;
            _lit = c == null ? new List<FolderCell>() : c.Group == null ? new List<FolderCell> { c }
                : _panes.SelectMany(p => p).Where(o => o == c || o.Group == c.Group && Engine.Compare(o.File, c.File) != Likeness.Different).ToList();
            foreach (var o in _lit) Invalidate(Place(o));
            Hovered?.Invoke(c);
        }

        Font LetterFont() => new Font(Font.FontFamily, Math.Max(Unit(9), Math.Min(Unit(14), Tile.Height * 0.28f)), FontStyle.Bold, GraphicsUnit.Pixel);

        void DrawAll(Graphics g)
        {
            g.Clear(Dark.Back);
            using (var panel = new SolidBrush(Dark.Panel))
                for (int i = 0; i < _panes.Count; i++)
                {
                    g.FillRectangle(panel, Pane(i));
                    DrawHeader(g, i, Pane(i));
                    DrawBody(g, i, Body(i));
                }
        }

        void DrawBody(Graphics g, int i, Rectangle part)
        {
            var body = Body(i);
            g.SetClip(part);
            using (var panel = new SolidBrush(Dark.Panel)) g.FillRectangle(panel, part);
            using (var line = new Pen(Dark.Line))
                foreach (var s in _sections)
                {
                    int y = body.Y + s.Top - _bar.Value;
                    if (y > part.Bottom || y + Title < part.Top) continue;
                    var text = SectionText(s, i);
                    if (text == "") continue;
                    bool here = s.Panes == null || s.Panes.Contains(i);
                    g.DrawLine(line, body.X, y + Unit(1), body.Right - Unit(4), y + Unit(1));
                    TextRenderer.DrawText(g, text, Font, new Rectangle(body.X, y + Unit(3), body.Width, Title), !here || s.Elsewhere ? Dark.Muted : s.Panes == null ? Dark.Warning : CopyText,
                        TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping);
                }
            using (var letters = LetterFont())
                foreach (var c in OnScreen(i))
                    if (Place(c).IntersectsWith(part)) DrawTile(g, c, letters);
            g.ResetClip();
        }

        static void Frame(Graphics g, Pen pen, Rectangle r)
        {
            int w = (int)pen.Width;
            g.DrawRectangle(pen, r.X + w / 2, r.Y + w / 2, r.Width - w, r.Height - w);
        }

        Look LookOf(FolderCell c)
        {
            var path = ThumbOf(c);
            var image = GridThumbs.Find(path, LargeThumbs) ?? SameAs(c.Group, c.File).Select(f => GridThumbs.Find(f.Path, LargeThumbs)).FirstOrDefault(i => i != null);
            var best = c.Group?.Best(c.File) ?? Likeness.Different;
            return new Look { Image = image, Missing = image == null && GridThumbs.Missing(path), Marked = c.File.Marked, Alone = best == Likeness.Different, Unknown = best == Likeness.Unknown };
        }

        static Bitmap ScaledTo(FolderCell c, Bitmap image, Size size)
        {
            if (c.Source == image && c.Scaled.Size == size) return c.Scaled;
            var scaled = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(scaled))
            {
                g.Clear(Dark.Band);
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                double k = Math.Min((double)size.Width / image.Width, (double)size.Height / image.Height);
                int w = (int)(image.Width * k), h = (int)(image.Height * k);
                g.DrawImage(image, (size.Width - w) / 2, (size.Height - h) / 2, w, h);
            }
            c.Scaled?.Dispose();
            c.Source = image;
            return c.Scaled = scaled;
        }

        void DrawTile(Graphics g, FolderCell c, Font letters)
        {
            var r = Place(c);
            var look = c.Drawn = LookOf(c);
            if (look.Image != null) g.DrawImageUnscaled(ScaledTo(c, look.Image, r.Size), r.Location);
            else using (var empty = new SolidBrush(Dark.Band)) g.FillRectangle(empty, r);
            if (look.Missing)
                TextRenderer.DrawText(g, Path.GetExtension(c.File.Name).TrimStart('.'), Font, r, Dark.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.PreserveGraphicsClipping);
            if (look.Marked)
            {
                using (var dim = new SolidBrush(Color.FromArgb(150, Dark.Back))) g.FillRectangle(dim, r);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int m = r.Height / 5, x = r.X + r.Width / 2, y = r.Y + r.Height / 2, a = r.Height / 2 - m;
                using (var cross = new Pen(Red, Math.Max(2f, Tile.Height / 14f)))
                {
                    g.DrawLine(cross, x - a, y - a, x + a, y + a);
                    g.DrawLine(cross, x - a, y + a, x + a, y - a);
                }
                g.SmoothingMode = SmoothingMode.Default;
            }
            if (c.File.Protected) using (var pen = new Pen(Stays, Unit(2))) Frame(g, pen, r);
            else if (look.Alone) using (var pen = new Pen(Single, Unit(1))) Frame(g, pen, r);
            else if (c.Elsewhere) using (var pen = new Pen(Dark.Muted, 1) { DashStyle = DashStyle.Dash }) g.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
            else using (var pen = new Pen(Copy, Unit(1)) { DashStyle = look.Unknown ? DashStyle.Dash : DashStyle.Solid }) Frame(g, pen, r);
            DrawLetters(g, c, r, letters);
        }

        /// <summary>Litery folderów, w których jest ten film. Przy dwóch folderach zbędne, bo mówi to nagłówek części.</summary>
        void DrawLetters(Graphics g, FolderCell c, Rectangle r, Font font)
        {
            if (_panes.Count < 3 || c.Section.Panes == null || c.Section.Panes.Length < 2) return;
            if (!_labels.TryGetValue(c.Section, out var label)) _labels[c.Section] = label = MakeLabel(c.Section.Panes, font);
            g.DrawImageUnscaled(label, r.X + Unit(1), r.Bottom - Unit(1) - label.Height);
        }

        Bitmap MakeLabel(int[] homes, Font font)
        {
            var texts = homes.Select(i => (Text: Letter(i), Color: Tint(i))).ToList();
            int step = (int)Math.Ceiling(font.Size * 0.82f), height = (int)Math.Ceiling(font.Size * 1.15f);
            if (step * texts.Count + Unit(2) > _tileSize.Width - Unit(4)) texts = new List<(string, Color)> { ("×" + homes.Length, Color.White) };
            int width = texts.Count == 1 ? step * 2 : step * texts.Count;
            var box = new Rectangle(0, 0, Math.Min(_tileSize.Width - Unit(2), width + Unit(2)), height);
            var label = new Bitmap(box.Width, box.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(label))
            {
                using (var back = new SolidBrush(Color.FromArgb(130, 16, 16, 18))) g.FillRectangle(back, box);
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                using (var center = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    for (int i = 0; i < texts.Count; i++)
                        using (var brush = new SolidBrush(texts[i].Color))
                            g.DrawString(texts[i].Text, font, brush, new RectangleF(box.X + Unit(1) + i * step, box.Y, texts.Count == 1 ? width : step, box.Height), center);
            }
            return label;
        }

        void DrawHeader(Graphics g, int i, Rectangle p)
        {
            var folder = _folders[i];
            bool kept = _kept == i;
            var b = KeepButton(i);
            using (var fill = new SolidBrush(kept ? Color.FromArgb(38, 74, 130) : i == _hoverButton ? Dark.Accent : Dark.Band)) g.FillRectangle(fill, b);
            using (var line = new Pen(kept ? Stays : Dark.Line)) g.DrawRectangle(line, b);
            TextRenderer.DrawText(g, _split ? kept ? "Te zostają" : "Zostaw te pliki" : kept ? "Ten zostaje" : "Zostaw ten folder", Font, b, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            int x = p.X + Unit(6), line1 = p.Y + Unit(6), icon = Unit(16);
            var letter = Letter(i);
            using (var bold = new Font(Font.FontFamily, Font.Size + 2, FontStyle.Bold))
            {
                TextRenderer.DrawText(g, letter, bold, new Point(x, line1 - Unit(2)), kept ? Stays : Tint(i));
                x += TextRenderer.MeasureText(letter, bold).Width + Unit(2);
            }
            var root = folder.Length > 2 ? folder.Substring(0, 3).ToUpperInvariant() : folder + "\\";
            DriveKinds.Draw(g, new Rectangle(x, line1, icon, icon), DriveKinds.Of(root));
            x += icon + Unit(5);
            TextRenderer.DrawText(g, folder, Font, Rectangle.FromLTRB(x, line1, b.X - Unit(6), line1 + Font.Height + Unit(2)), Dark.Text,
                TextFormatFlags.PathEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.Left);
            int files = 0, marked = 0, single = 0;
            foreach (var c in _panes[i]) { files++; if (c.File.Marked) marked++; if (c.Alone) single++; }
            TextRenderer.DrawText(g, (_split && i == 1 ? "Kopie z tego samego folderu: " : "Filmy: ") + files.ToString("N0") + (marked > 0 ? $"   Do usunięcia: {marked:N0}" : "") + (single > 0 ? $"   Tylko tutaj: {single:N0}" : "") + (_hidden[i] > 0 ? $"   Ukryte: {_hidden[i]:N0}" : ""), Font,
                Rectangle.FromLTRB(p.X + Unit(6), line1 + Font.Height + Unit(6), b.X - Unit(6), p.Y + Header), Dark.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.Left);
        }

        // ---------- Mysz ----------

        FolderCell _anchor, _from;
        bool _value;
        readonly List<FileEntry> _swept = new List<FileEntry>();

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (_set == null) return;
            // Boczne przyciski myszy, jak wstecz i dalej w przeglądarce
            if (e.Button == MouseButtons.XButton1 || e.Button == MouseButtons.XButton2) { _main.MoveSet(e.Button == MouseButtons.XButton1 ? -1 : 1); return; }
            var c = CellAt(e.Location);
            if (e.Button == MouseButtons.Right)
            {
                if (c == null) return;
                _menuCell = c;
                var item = _menu.Items[3];
                item.Text = c.File.Protected ? "Zdejmij „Nie ruszaj”" : "Nie ruszaj tego filmu";
                item.Enabled = c.Group != null && !_main.Locked;
                _menu.Show(this, e.Location);
                return;
            }
            if (e.Button != MouseButtons.Left || _main.Locked) return;
            for (int i = 0; i < _panes.Count; i++)
                if (KeepButton(i).Contains(e.Location)) { Keep(i); return; }
            if (c?.Group == null || c.File.Protected) return;
            bool shift = (ModifierKeys & Keys.Shift) != 0 && _anchor != null && _anchor.Pane == c.Pane;
            _from = shift ? _anchor : c;
            _value = shift ? _from.File.Marked : !c.File.Marked;
            _anchor = _from;
            _swept.Clear();
            Sweep(c.Index);
            _autoScroll.Start();
        }

        /// <summary>Jeszcze jedno kliknięcie cofa.</summary>
        void Keep(int pane)
        {
            if (_kept == pane) { Clear(); return; }
            if (_split) KeepSide(pane); else FolderSet.Keep(_groups, _set.Folders, _set.Folders[pane]);
            _kept = pane;
            _main.MarksChanged();
        }

        /// <summary>Kopie w jednym folderze: zostają pliki z tego panelu, zaznacza ich kopie z drugiego.</summary>
        void KeepSide(int pane)
        {
            var stays = _panes[pane].Where(c => c.Group != null).ToLookup(c => c.Group, c => c.File);
            foreach (var c in _panes[pane]) c.File.Marked = false;
            foreach (var c in _panes[1 - pane].Where(c => c.Group != null))
                c.File.Marked = !c.Group.Uncertain && !c.File.Protected && stays[c.Group].Any(k => k.Problem == null && Engine.Compare(c.File, k) != Likeness.Different);
        }

        public void Clear()
        {
            foreach (var f in Files) f.Marked = false;
            _kept = -1;
            _main.MarksChanged();
        }

        // Jak na głównej liście: od pierwszej miniatury do myszy, a cofnięcie myszy cofa zaznaczenie
        void Sweep(int to)
        {
            foreach (var f in _swept) f.Marked = !_value;
            _swept.Clear();
            var pane = _panes[_from.Pane];
            if (pane.Count == 0) return;
            to = Math.Max(0, Math.Min(pane.Count - 1, to));
            int step = to < _from.Index ? -1 : 1;
            for (int i = _from.Index; i != to + step; i += step)
            {
                var c = pane[i];
                if (c.Group == null || c.File.Marked == _value) continue;
                if (_value && (c.File.Protected || c.Group.Uncertain && c != _from || !c.Group.Files.Any(f => f != c.File && !f.Marked))) continue;
                c.File.Marked = _value;
                _swept.Add(c.File);
            }
            if (_swept.Count > 0) _kept = -1;
            _main.MarksChanged();
        }

        bool SweepBy(Point p)
        {
            if (_from == null || (MouseButtons & MouseButtons.Left) == 0 || _main.Locked) { _from = null; return false; }
            var b = Body(_from.Pane);
            int move = p.Y < b.Top ? -1 : p.Y > b.Bottom ? 1 : 0;
            if (move != 0)
            {
                _bar.Value = Math.Max(0, Math.Min(MaxScroll, _bar.Value + move * Pitch.Height));
                Sweep(IndexAt(_from.Pane, new Point(p.X, move < 0 ? b.Top : b.Bottom - 1)));
            }
            return true;
        }

        int _last = -1;

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_set == null) return;
            if (_from != null)
            {
                if (!SweepBy(e.Location)) return;
                int n = IndexAt(_from.Pane, e.Location);
                if (n != _last && e.Y >= Body(_from.Pane).Top && e.Y <= Body(_from.Pane).Bottom) { _last = n; Sweep(n); }
                return;
            }
            int button = Enumerable.Range(0, _panes.Count).Where(i => KeepButton(i).Contains(e.Location)).DefaultIfEmpty(-1).First();
            var c = CellAt(e.Location);
            Cursor = button >= 0 || c?.Group != null && !c.File.Protected ? Cursors.Hand : Cursors.Default;
            if (button != _hoverButton) { _hoverButton = button; TouchHeaders(); }
            Hover(c);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _from = null;
            _last = -1;
            _autoScroll.Stop();
            Hovered?.Invoke(_hover);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverButton >= 0) { _hoverButton = -1; TouchHeaders(); }
            Hover(null);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            var c = CellAt(e.Location);   // oba kliknięcia razem nie zmieniają zaznaczenia
            if (c != null && e.Button == MouseButtons.Left) _main.OpenFile(c.File);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_panes.Count == 0) return;
            if ((ModifierKeys & Keys.Control) != 0) { Resized?.Invoke(_tile + Math.Sign(e.Delta) * Math.Max(2, _tile / 8)); return; }
            _bar.Value = Math.Max(0, Math.Min(MaxScroll, _bar.Value - e.Delta * Math.Max(Pitch.Height, Unit(80)) / 120));
        }
    }
}

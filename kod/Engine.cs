using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace DupeFinder
{
    public sealed class FileEntry
    {
        public readonly string Path;
        public readonly long Size;
        public long Modified;      // FILETIME (UTC)
        public bool Marked;        // zaznaczony do usunięcia
        public bool Protected;     // nie wolno go zaznaczyć ani usunąć
        public string FullHash;    // SHA-256 całej zawartości, gdy policzony
        internal string Sample;    // SHA-256 fragmentów z całej długości pliku
        internal string Quick;     // SHA-256 początku i końca
        internal string Print;     // szybki odcisk: spis klatek i kilka miejsc; „W:” na początku, gdy niczego nie dowodzi
        internal string Problem;   // dlaczego pliku nie dało się sprawdzić
        internal bool Fresh;       // sprawdzić od nowa, bez zapamiętanych wyników
        internal int Percent = -1; // ile już przeczytane w pełnym porównaniu
        internal bool Checked;     // sprawdzony w bieżącym usuwaniu
        internal bool Weak;        // próbki niczego nie dowodzą (puste fragmenty, dziury): trzeba przeczytać całość
        internal string FileId;
        internal long Changed;     // czas zmiany z NTFS; łapie podmianę treści z zachowaną datą

        public FileEntry(string path, long size, long modified) { Path = path; Size = size; Modified = modified; }

        public string Name => Path.Substring(Path.LastIndexOf('\\') + 1);
        // Dopiski, które system i przeglądarki dodają kopiom: "film (1)", "film - kopia (2)", "film - Copy"
        static readonly Regex CopySuffix = new Regex(@"(\s*\(\d+\)|\s+[-\u2013\u2014]\s+(kopia|copy))+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Nazwa bez dopisków kopii, do porównywania.</summary>
        public string BaseName
        {
            get
            {
                int dot = Name.LastIndexOf('.');
                var stem = dot > 0 ? Name.Substring(0, dot) : Name;
                var clean = CopySuffix.Replace(stem, "");
                return ((clean == "" ? stem : clean) + (dot > 0 ? Name.Substring(dot) : "")).ToUpperInvariant();
            }
        }

        public string Folder => Path.Substring(0, Math.Max(0, Path.LastIndexOf('\\')));
        public string Root => Path.StartsWith(@"\\") ? @"\\" : Path.Substring(0, Math.Min(3, Path.Length)).ToUpperInvariant();
        internal void Forget() { FullHash = Sample = Quick = Print = Problem = null; Weak = false; }
        public DateTime ModifiedLocal => Modified > 0 ? DateTime.FromFileTimeUtc(Modified).ToLocalTime() : DateTime.MinValue;
    }

    /// <summary>Od najsłabszego do najmocniejszego wyniku.</summary>
    public enum Likeness { Different, Unknown, Light, Quick, Full }

    public sealed class DupeGroup
    {
        public List<FileEntry> Files;
        public bool Done;             // wszystkie pliki przeszły bieżące sprawdzanie
        public bool Uncertain;        // części plików nie dało się przeczytać, więc hash niczego nie rozstrzygnął
        public long Size => Files[0].Size;
        public long Wasted => Size * (Files.Count - 1);
        public bool Verified => Files[0].FullHash != null && Files.All(f => f.FullHash == Files[0].FullHash);
        /// <summary>Zgodne nazwa, rozmiar i wszystkie porównane fragmenty (albo cała zawartość).</summary>
        public bool Matched => !Uncertain && (Verified || Files[0].Sample != null && Files.All(f => f.Sample == Files[0].Sample)
            && Files.Where(f => f.Quick != null).Select(f => f.Quick).Distinct().Count() < 2);
        /// <summary>Porównane tylko w kilku miejscach, bo zgadza się też data. Przed usunięciem program sprawdza dokładniej.</summary>
        public bool Light => Matched && !Verified && Files[0].Sample.StartsWith("L:");
        public bool SameName => Files.All(f => f.BaseName == Files[0].BaseName);

        /// <summary>Największe podobieństwo do innego pliku z grupy. Different tylko wtedy, gdy na pewno różni się od wszystkich.</summary>
        public Likeness Best(FileEntry f)
        {
            var best = Likeness.Different;
            foreach (var o in Files)
            {
                if (o == f) continue;
                var l = Engine.Compare(f, o);
                if (l > best) best = l;
            }
            return best;
        }

        /// <summary>Zaznaczony plik ma zostającą kopię o tej samej całej zawartości.</summary>
        public bool Ready(FileEntry f) => f.Marked && f.FullHash != null && Files.Any(k => !k.Marked && Engine.Compare(f, k) == Likeness.Full);

        /// <summary>Szybkie sprawdzenie jeszcze coś da.</summary>
        public bool NeedsQuick => Files.Any(f => f.Print == null && f.Problem == null)
            && Files.Any(f => { var b = Best(f); return b == Likeness.Unknown || b == Likeness.Light; });

        static bool Alike(FileEntry a, FileEntry b)
        {
            var l = Engine.Compare(a, b);
            return l >= Likeness.Quick || l == Likeness.Light && a.Print != null && b.Print != null;
        }

        /// <summary>Co trzeba przeczytać w całości: zaznaczone i jedną zostającą kopię (all: całą grupę). Tylko pliki zgodne w szybkim sprawdzeniu.</summary>
        public IEnumerable<FileEntry> NeedsFull(bool all)
        {
            foreach (var m in Files.Where(f => (all || f.Marked) && f.Problem == null && !Ready(f)))
            {
                var same = Files.Where(k => k != m && (all || !k.Marked) && k.Problem == null && Alike(m, k)).ToList();
                if (same.Count == 0) continue;
                if (m.FullHash == null) yield return m;
                if (!all && same.All(k => k.FullHash == null)) yield return same[0];
            }
        }
    }

    public sealed class ScanOptions
    {
        public bool SameNameOnly;
        public bool SkipSystem;
    }

    public sealed class ScanProgress
    {
        public string Stage;
        public long Done, Total;
        public bool Bytes;
    }

    public sealed class ConfirmResult
    {
        public List<DupeGroup> Groups = new List<DupeGroup>();  // zgodne we wszystkich porównanych fragmentach
        public List<DupeGroup> Uncertain = new List<DupeGroup>(); // nazwa i rozmiar pasują, ale czegoś nie dało się przeczytać
        public List<DupeGroup> Left = new List<DupeGroup>();      // nietknięte albo niedokończone, gdy zatrzymano
        public int Checked, Different;
    }

    public sealed partial class Engine
    {
        const int Block = 64 * 1024;
        const int Samples = 32;
        static readonly Regex TrimmedByShell = new Regex(@"[. ](\\|$)");

        public static readonly string[] VideoExt = ("mp4 mov mkv avi mxf m4v mts m2ts ts webm wmv flv mpg mpeg vob 3gp 3g2 " +
            "insv lrv lrf braw r3d crm ogv divx f4v asf m2v dv rm rmvb").Split(' ');
        public static readonly string[] ImageExt = "jpg jpeg png gif bmp tif tiff webp heic heif dng cr2 cr3 nef arw raf rw2 orf psd insp svg".Split(' ');
        public static readonly string[] AudioExt = "mp3 wav flac aac m4a ogg opus wma aif aiff".Split(' ');

        readonly Action<ScanProgress> _report;

        long _done, _total, _lastTick;
        string _stage;
        bool _bytes;

        readonly HashCache _cache;

        public Engine(Action<ScanProgress> report, string cacheFile = null) : this(report, cacheFile == null ? null : new HashCache(cacheFile)) { }

        internal Engine(Action<ScanProgress> report, HashCache cache)
        {
            _report = report ?? (_ => { });
            _cache = cache;
        }

        void Begin(string stage, long total, bool bytes)
        {
            _stage = stage; _total = total; _bytes = bytes;
            Interlocked.Exchange(ref _done, 0);
            _report(new ScanProgress { Stage = stage, Total = total, Bytes = bytes });
        }

        void Advance(long n)
        {
            long done = Interlocked.Add(ref _done, n), now = Environment.TickCount, last = Interlocked.Read(ref _lastTick);
            if (Math.Abs(now - last) > 100 && Interlocked.CompareExchange(ref _lastTick, now, last) == last)
                _report(new ScanProgress { Stage = _stage, Done = done, Total = _total, Bytes = _bytes });
        }

        public static bool IsSystemPath(string path)
        {
            if (path.IndexOf(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf(@"\System Volume Information\", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf(@"\AppData\", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (path.Length < 4) return false;
            var rest = path.Substring(3);
            foreach (var p in new[] { @"Windows\", @"Windows.old\", @"Program Files\", @"Program Files (x86)\", @"ProgramData\" })
                if (rest.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static bool IsRecycled(string path) => path.IndexOf(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>Kandydaci z samej bazy Everything: ten sam rozmiar (i ewentualnie nazwa). Nie dotyka dysków.</summary>
        public static List<DupeGroup> FromIndex(IEnumerable<FileEntry> files, ScanOptions opt) =>
            files.Where(f => !IsRecycled(f.Path) && !(opt.SkipSystem && IsSystemPath(f.Path)))
                .GroupBy(f => f.Size + (opt.SameNameOnly ? "|" + f.BaseName : ""))
                .Where(g => g.Count() > 1).Select(ToGroup)
                .OrderByDescending(g => g.Wasted).ToList();

        static DupeGroup ToGroup(IEnumerable<FileEntry> files) => new DupeGroup
        {
            Files = files.OrderBy(f => f.Modified).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList()
        };

        sealed class Job { public DupeGroup Group; public int Left; public char Kind; }

        /// <summary>
        /// Sprawdza grupy po kolei, każdy plik otwiera raz. Po każdej skończonej grupie woła finished (z wątku roboczego).
        /// Po zatrzymaniu nie rzuca wyjątku: zwraca grupy skończone, a pozostałe w Left. fresh: nie ufaj dacie z Everything.
        /// </summary>
        public ConfirmResult Confirm(IEnumerable<DupeGroup> input, CancellationToken ct, Action<DupeGroup> finished = null, bool fresh = false)
        {
            var source = input.ToList();
            var failed = new ConcurrentDictionary<FileEntry, bool>();
            var gone = new ConcurrentDictionary<FileEntry, bool>();
            var links = new HashSet<FileEntry>();
            var jobs = new Dictionary<FileEntry, Job>();
            foreach (var g in source.OrderByDescending(g => g.Wasted))
            {
                var job = new Job { Group = g, Left = g.Files.Count, Kind = fresh ? 'S' : Scheme(g) };
                g.Done = false;
                foreach (var f in g.Files) jobs[f] = job;
            }

            var again = new ConcurrentBag<Job>();
            Pass(jobs.Keys.ToList());
            if (again.Count > 0 && !ct.IsCancellationRequested)
            {
                // Data z bazy była nieaktualna, więc skrócone porównanie nie wystarcza
                foreach (var job in again) { job.Kind = 'S'; job.Left = job.Group.Files.Count; }
                Pass(again.SelectMany(job => job.Group.Files).ToList());
            }

            void Pass(List<FileEntry> files)
            {
                Begin("Porównuję fragmenty plików", files.Count, false);
                PerDrive(files, ct, f =>
                {
                    var job = jobs[f];
                    try
                    {
                        if (fresh || _cache == null || !_cache.Recall(f, job.Kind, f.Size <= 2 * Block))
                        {
                            f.Quick = f.Sample = f.FullHash = null;
                            var a = Native.Attributes(f.Path);
                            if (a == null && Native.Missing(f.Path)) gone[f] = true;       // zniknął od czasu indeksowania
                            else if (a == null || (a.Value & Native.CloudOnly) != 0) failed[f] = true;
                            else ReadParts(f, job.Kind, ct);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (ChangedException) { gone[f] = true; }
                    catch (Exception) { failed[f] = true; }
                    Advance(1);
                    if (Interlocked.Decrement(ref job.Left) > 0) return;
                    if (job.Kind == 'L' && !SameDate(job.Group)) { again.Add(job); return; }
                    if (job.Group.Files.Any(failed.ContainsKey)) job.Group.Uncertain = true;
                    job.Group.Done = true;
                    finished?.Invoke(job.Group);
                }, f => { });
            }

            var result = new ConfirmResult { Left = source.Where(g => !g.Done).ToList() };
            source.RemoveAll(g => !g.Done);
            var candidates = source.SelectMany(g => g.Files).ToList();
            result.Checked = candidates.Count;
            // Skład grup jak dotąd ustalany razem dla całej listy: kopie o różnych nazwach też się łączą
            result.Groups = candidates.Where(f => f.Quick != null && !failed.ContainsKey(f) && !gone.ContainsKey(f))
                .GroupBy(f => f.Size + "|" + f.Quick + "|" + (f.FullHash ?? f.Sample))
                .Select(g => { var l = DropHardLinks(g.ToList()); links.UnionWith(g.Except(l)); return l; })
                .Where(g => g.Count > 1).Select(ToGroup).OrderByDescending(g => g.Wasted).ToList();

            foreach (var g in source)
            {
                var unsure = g.Files.Where(failed.ContainsKey).ToList();
                if (unsure.Count == 0) continue;
                // Nieczytelny plik może być kopią każdego z pozostałych, więc grupa wraca do oceny człowieka
                var others = g.Files.Where(f => f.Quick != null && !failed.ContainsKey(f) && !gone.ContainsKey(f) && !links.Contains(f)).ToList();
                if (unsure.Count + others.Count < 2) continue;
                result.Groups.RemoveAll(c => c.Files.Any(others.Contains));
                var group = ToGroup(unsure.Concat(others));
                group.Uncertain = true;
                result.Uncertain.Add(group);
            }
            var shown = new HashSet<FileEntry>(result.Groups.Concat(result.Uncertain).SelectMany(g => g.Files));
            result.Different = candidates.Count(f => !shown.Contains(f) && !failed.ContainsKey(f) && !gone.ContainsKey(f) && !links.Contains(f));
            return result;
        }

        // Rodzaje wyników w pamięci: F cała zawartość, Q początek i koniec, S 32 próbki, L skrócony zestaw (początek, 4 miejsca, koniec).
        // Układ próbek żadnej litery nie może się zmienić, nowy musi dostać nową. „L:” na początku Sample pilnuje,
        // żeby skrócony wynik nigdy nie był równy dokładnemu.
        const int LightSamples = 4;
        static int Count(char kind) => kind == 'S' ? Samples : LightSamples;
        internal static string Tag(char kind, string hash) => hash == null ? null : kind == 'S' ? hash : kind + ":" + hash;

        /// <summary>Czy wszystkie pliki grupy mają tę samą datę modyfikacji (co do 2 s, bo tak zapisuje ją FAT). Kopiowanie zachowuje datę.</summary>
        static bool SameDate(DupeGroup g)
        {
            long min = g.Files.Min(f => f.Modified), max = g.Files.Max(f => f.Modified);
            return min > 0 && max - min <= 20000000;
        }

        /// <summary>
        /// Jeden sposób na całą grupę. Skrócony tylko przy zgodnej nazwie i dacie, i gdy dokładny nie jest prawie gotowy z poprzednich sprawdzeń.
        /// </summary>
        char Scheme(DupeGroup g)
        {
            if (!SameDate(g) || !g.SameName) return 'S';
            int full = g.Files.Sum(f => _cache == null ? Samples + 2 : (_cache.Knows(f, 'S') ? 0 : Samples) + (_cache.Knows(f, 'Q') ? 0 : 2));
            int light = g.Files.Count(f => _cache == null || !_cache.Knows(f, 'L')) * (LightSamples + 2);
            return full < light || full == 0 ? 'S' : 'L';
        }

        /// <summary>Wszystkie potrzebne miejsca przy jednym otwarciu pliku. Czyta tylko to, czego nie ma w pamięci.</summary>
        void ReadParts(FileEntry f, char kind, CancellationToken ct)
        {
            using (var s = OpenChecked(f, out var info, true))
            {
                ct.ThrowIfCancellationRequested();
                f.Modified = info.Modified;
                f.FileId = info.Id;
                f.Changed = Native.ChangeTime(s.SafeFileHandle);
                bool whole = f.Size <= 2 * Block, light = kind == 'L' && !whole;
                string quick = light ? null : _cache?.Get(f, 'Q'), sample = whole ? null : _cache?.Get(f, kind);
                bool newQuick = quick == null && !light, newSample = sample == null && !whole;
                using (SHA256Cng ends = new SHA256Cng(), middle = new SHA256Cng())
                {
                    if (whole && newQuick)
                    {
                        var all = new byte[(int)f.Size];
                        Fill(s, all, all.Length);
                        quick = Hex(ends.ComputeHash(all));
                    }
                    else if (newQuick || newSample)
                    {
                        // Od początku pliku do końca, żeby głowica nie wracała
                        var places = new List<long>();
                        if (newQuick || light) places.Add(0);
                        int first = places.Count, n = newSample ? Count(kind) : 0;
                        for (int i = 0; i < n; i++) places.Add((long)((f.Size - Block) * ((i + 0.5) / n)));
                        if (newQuick || light) places.Add(f.Size - Block);
                        ReadBlocks(f.Path, s, places.ToArray(), (i, buf) =>
                        {
                            bool mid = i >= first && i < first + n;
                            if (mid && kind == 'S' && Uniform(buf)) f.Weak = true;
                            (mid || light ? middle : ends).TransformBlock(buf, 0, Block, null, 0);
                        });
                        ends.TransformFinalBlock(new byte[0], 0, 0);
                        middle.TransformFinalBlock(new byte[0], 0, 0);
                        if (newQuick) quick = Hex(ends.Hash);
                        if (newSample) sample = Hex(middle.Hash);
                    }
                }
                // Nie zapamiętuj, jeśli ktoś zapisał plik w trakcie czytania
                if (Native.ChangeTime(s.SafeFileHandle) != f.Changed) throw new ChangedException("Plik zmienił się w trakcie czytania.");
                if (newQuick) _cache?.Put(f, 'Q', quick);
                if (newSample && !f.Weak) _cache?.Put(f, kind, sample);   // puste próbki oceniane za każdym razem od nowa
                f.Sample = Tag(kind, sample);
                if (whole) f.FullHash = quick;
                f.Quick = light ? f.Sample : quick;
            }
        }

        static bool Uniform(byte[] b)
        {
            int same = 1;
            while (same < b.Length && b[same] == b[0]) same++;
            return same == b.Length;
        }

        static readonly ConcurrentBag<Burst> Bursts = new ConcurrentBag<Burst>();

        /// <summary>Bloki z podanych miejsc, wszystkie zlecone dyskowi naraz. Gdzie się nie da, po kolei zwykłym odczytem.</summary>
        static void ReadBlocks(string path, FileStream s, long[] places, Action<int, byte[]> use)
        {
            var blocks = new byte[places.Length][];
            bool ok = false;
            if (Bursts.TryTake(out var burst) || (burst = new Burst(Samples + 2, Block)) != null)
                try
                {
                    using (var h = Burst.Open(Native.Long(path)))
                        burst.Read(h, places, (i, p) => { blocks[i] = new byte[Block]; Marshal.Copy(p, blocks[i], 0, Block); });
                    ok = true;
                }
                catch (IOException) { }
                finally { Bursts.Add(burst); }
            for (int i = 0; i < places.Length; i++)
            {
                if (!ok)
                {
                    s.Position = places[i];
                    Fill(s, blocks[i] = new byte[Block], Block);
                }
                use(i, blocks[i]);
            }
        }

        /// <summary>Zamknięta, gdy użytkownik czeka na miniatury: sprawdzanie na chwilę ustępuje im dysku.</summary>
        internal static readonly ManualResetEventSlim Gate = new ManualResetEventSlim(true);
        static readonly HashSet<object> Waiting = new HashSet<object>();

        /// <summary>Podczas przenoszenia do Kosza miniatury nie czytają dysków. Zlecenia czekają, zob. Thumbnails.Hush.</summary>
        internal static bool Hushed => Volatile.Read(ref _hushed) > 0;
        internal static int _hushed;

        internal static void Yield(object who, bool wait)
        {
            lock (Waiting)
            {
                if (wait) Waiting.Add(who); else Waiting.Remove(who);
                if (Waiting.Count > 0) Gate.Reset(); else Gate.Set();
            }
        }

        /// <summary>Każdy fizyczny dysk czytany osobno; talerzowy jednym wątkiem i w kolejności ścieżek, SSD ośmioma. Po anulowaniu wraca bez wyjątku.</summary>
        void PerDrive(List<FileEntry> files, CancellationToken ct, Action<FileEntry> work, Action<FileEntry> fail, bool urgent = false)
        {
            var tasks = new List<Task>();
            foreach (var drive in Disks(files))
            {
                bool ssd = drive.Select(f => f.Root).Distinct().All(Native.IsSsd);
                // Pliki z jednego folderu leżą zwykle blisko siebie, więc głowica mniej skacze
                var queue = new ConcurrentQueue<FileEntry>(ssd ? drive : (IEnumerable<FileEntry>)drive.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase));
                int threads = ssd ? 8 : urgent ? 4 : 1;   // urgent: same metadane, bez czytania zawartości
                for (int i = 0; i < threads; i++)
                    tasks.Add(Task.Factory.StartNew(() =>
                    {
                        while (!ct.IsCancellationRequested && queue.TryDequeue(out var f))
                            try { if (!Hushed) Gate.Wait(3000); work(f); }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                            catch (Exception) { fail(f); }   // jeden zły plik nie przerywa reszty
                    }, TaskCreationOptions.LongRunning));
            }
            Task.WaitAll(tasks.ToArray());
            _cache?.Flush();
        }

        // Kolejność z listy zostaje, także gdy na jednym dysku są dwie partycje
        static IEnumerable<IGrouping<string, FileEntry>> Disks(List<FileEntry> files)
        {
            var key = files.Select(f => f.Root).Distinct().ToDictionary(r => r, Native.DiskKey);
            return files.GroupBy(f => key[f.Root]);
        }

        static List<FileEntry> DropHardLinks(List<FileEntry> files) =>
            files.Select(f => f.FileId).Distinct().Count() == files.Count ? files :   // zwykle: bez pytania dysku
            files.OrderBy(f => ((Native.Attributes(f.Path) ?? 0) & Native.ReparsePoint) != 0)
                 .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                 .GroupBy(f => f.FileId).Select(g => g.First()).ToList();

        internal sealed class ChangedException : IOException { public ChangedException(string m) : base(m) { } }

        static FileStream OpenChecked(FileEntry f, out Native.FileInfo info, bool random = false)
        {
            var s = Native.Open(f.Path, out info, random: random);
            if (info.Size == f.Size) return s;
            s.Dispose();
            throw new ChangedException("Plik zmienił się od czasu indeksowania.");
        }

        static int Fill(Stream s, byte[] buf, int count)
        {
            int n = 0, r;
            while (n < count && (r = s.Read(buf, n, count - n)) > 0) n += r;
            if (n < count) throw new IOException("Plik jest krótszy, niż powinien.");
            return n;
        }

        static string Hex(byte[] b) => BitConverter.ToString(b).Replace("-", "");

        /// <summary>Hash całego pliku. Niezmienione pliki bierze z pamięci poprzednich uruchomień.</summary>
        string FullHash(FileEntry f, CancellationToken ct)
        {
            string hash;
            using (var s = OpenChecked(f, out var info))
            using (var sha = new SHA256Cng())
            {
                if (info.Modified != f.Modified) throw new ChangedException("Plik zmienił się w trakcie szukania.");
                f.FileId = info.Id;
                f.Changed = Native.ChangeTime(s.SafeFileHandle);
                hash = _cache?.Get(f, 'F');
                if (hash != null)
                {
                    Advance(f.Size);
                    return hash;
                }
                var buf = new byte[1024 * 1024];
                int r;
                while ((r = s.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    sha.TransformBlock(buf, 0, r, null, 0);
                    Advance(r);
                }
                sha.TransformFinalBlock(buf, 0, 0);
                hash = Hex(sha.Hash);
                // Nie zapamiętuj, jeśli ktoś zapisał plik w trakcie czytania
                if (Native.ChangeTime(s.SafeFileHandle) != f.Changed) throw new ChangedException("Plik zmienił się w trakcie czytania.");
            }
            _cache?.Put(f, 'F', hash);
            return hash;
        }

        /// <summary>Bierze datę z dysku, bo ta z bazy może być nieaktualna. False, gdy pliku nie da się bezpiecznie sprawdzić.</summary>
        static bool Refresh(FileEntry f)
        {
            try
            {
                var a = Native.Attributes(f.Path);
                if (a == null || (a.Value & Native.CloudOnly) != 0) return false;
                using (OpenChecked(f, out var i)) f.Modified = i.Modified;
                return true;
            }
            catch (IOException) { return false; }
        }

        static bool Unchanged(FileEntry f)
        {
            try
            {
                using (var s = Native.Open(f.Path, out var i))
                {
                    f.FileId = i.Id;
                    return f.Changed != 0 && i.Size == f.Size && i.Modified == f.Modified && Native.ChangeTime(s.SafeFileHandle) == f.Changed;
                }
            }
            catch (IOException) { return false; }
        }

        /// <summary>
        /// Oddaje grupom wyniki zapamiętane przy wcześniejszym sprawdzaniu. Zawartości plików nie czyta,
        /// tylko porównuje ich numer, rozmiar i daty z zapisem; zmienione zostają niesprawdzone.
        /// </summary>
        public void Remember(IEnumerable<DupeGroup> groups, CancellationToken ct)
        {
            var kinds = new Dictionary<FileEntry, char>();
            foreach (var g in groups) { char k = Scheme(g); foreach (var f in g.Files) kinds[f] = k; }
            var files = kinds.Keys.ToList();
            Begin("Odczytuję zapamiętane wyniki", files.Count, false);
            PerDrive(files, ct, f =>
            {
                try
                {
                    var a = Native.Attributes(f.Path);
                    if (a == null || (a.Value & Native.CloudOnly) != 0) return;
                    using (var s = OpenChecked(f, out var info))
                    {
                        f.Modified = info.Modified;
                        f.FileId = info.Id;
                        f.Changed = Native.ChangeTime(s.SafeFileHandle);
                    }
                    f.Quick = _cache?.Get(f, 'Q');
                    f.Sample = Tag(kinds[f], _cache?.Get(f, kinds[f]));
                    if (kinds[f] == 'L') f.Quick = f.Sample;
                    f.FullHash = _cache?.Get(f, 'F');
                }
                finally { Advance(1); }
            }, f => { });
        }

        /// <summary>Przenosi do Kosza na wszystkich dyskach naraz, małymi porcjami, żeby było widać postęp i dało się zatrzymać. Zwraca przeniesione.</summary>
        public HashSet<FileEntry> Recycle(List<FileEntry> files, IntPtr owner, CancellationToken ct)
        {
            const int Portion = 50;
            var gone = new HashSet<FileEntry>();
            Begin("Przenoszę do Kosza", files.Count, false);
            var threads = Disks(files).Select(d => d.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList()).Select(disk =>
            {
                // Nie w tle: zamknięcie programu czeka na koniec porcji, więc Windows nie zostaje w połowie pliku
                var t = new Thread(() =>
                {
                    for (int i = 0; i < disk.Count && !ct.IsCancellationRequested; i += Portion)
                    {
                        var part = disk.Skip(i).Take(Portion).ToList();
                        Native.Recycle(owner, part.Select(f => f.Path));
                        var moved = part.Where(f => Native.Missing(f.Path)).ToList();
                        lock (gone) gone.UnionWith(moved);
                        Advance(part.Count);
                    }
                });
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
                return t;
            }).ToList();
            foreach (var t in threads) t.Join();
            return gone;
        }

        static bool Alive(FileEntry f) => f.FullHash != null || f.Sample != null;

        static bool Same(FileEntry a, FileEntry b, bool full) => a.FullHash != null && b.FullHash != null ? a.FullHash == b.FullHash
            : !full && a.Sample != null && a.Quick != null && a.Sample == b.Sample && a.Quick == b.Quick;

        /// <summary>Końce i 32 próbki, z pamięci albo z dysku. Plik otwarty przez kogoś do zapisu rzuca wyjątek.</summary>
        void Prove(FileEntry f, CancellationToken ct)
        {
            f.Sample = f.Quick = null;
            f.Weak = false;
            if (!Refresh(f)) { f.FullHash = null; return; }
            using (var s = Native.Open(f.Path, out _, Native.ReadOnlyShare))
            {
                long changed = Native.ChangeTime(s.SafeFileHandle);
                if (changed == 0 || changed != f.Changed) f.FullHash = null;
                f.Changed = changed;
                f.Weak = Native.HasHoles(s.SafeFileHandle, f.Size);
                ReadParts(f, 'S', ct);   // także gdy cały plik jest już przeczytany, bo druga kopia może jeszcze nie być
            }
        }

        readonly Dictionary<FileEntry, FileStream> _held = new Dictionary<FileEntry, FileStream>();

        bool Hold(FileEntry f)
        {
            try
            {
                var s = Native.Open(f.Path, out var i, Native.ReadOnlyShare);
                if (i.Size == f.Size && i.Modified == f.Modified && i.Id == f.FileId) { _held[f] = s; return true; }
                s.Dispose();
            }
            catch (IOException) { }
            return false;
        }

        /// <summary>Zwalnia zostające kopie, po przeniesieniu do Kosza.</summary>
        public void Release()
        {
            foreach (var s in _held.Values) s.Dispose();
            _held.Clear();
        }

        // Tuż po sprawdzeniu porównujemy też numer pliku; bez czasu zmiany (exFAT) wystarcza, bo treść była przed chwilą czytana
        static bool StillSame(FileEntry f)
        {
            try
            {
                using (var s = Native.Open(f.Path, out var i, Native.ReadOnlyShare))
                    return i.Id == f.FileId && i.Size == f.Size && i.Modified == f.Modified && Native.ChangeTime(s.SafeFileHandle) == f.Changed;
            }
            catch (IOException) { return false; }
        }

        /// <summary>
        /// Jak VerifyMarked, ale nie czyta zawartości: ufa wynikom, które już są, co najmniej szybkiemu sprawdzeniu.
        /// Pyta dysk tylko, czy plik i zostająca kopia nadal istnieją, są te same co przy sprawdzaniu i nie są jednym plikiem.
        /// </summary>
        public List<FileEntry> AcceptMarked(IEnumerable<DupeGroup> groups, HashSet<FileEntry> chosen, List<string> refused, CancellationToken ct)
        {
            var work = groups.Where(g => g.Files.Any(f => f.Marked && chosen.Contains(f))).ToList();
            var there = new HashSet<FileEntry>();
            var why = new ConcurrentDictionary<FileEntry, string>();   // czemu pliku nie ma w there
            var files = work.SelectMany(g => g.Files).Distinct().ToList();
            Begin("Sprawdzam, czy pliki są na miejscu", files.Count, false);
            PerDrive(files, ct, f =>
            {
                try
                {
                    if (f.Problem != null) { why[f] = f.Problem; return; }
                    // Próbki z końcami, czyli wynik z wcześniejszych wersji, też są szybkim sprawdzeniem
                    bool old = f.Print == null && f.FullHash == null;
                    if (old && (f.Sample == null || f.Quick == null)) { why[f] = "jeszcze niesprawdzony"; return; }
                    if (!f.Marked)
                    {
                        // Uchwyt trzyma zostającą kopię do końca przenoszenia
                        var s = Native.Open(f.Path, out var i, Native.ReadOnlyShare);
                        var bad = Reason(s, i);
                        if (bad != null) { s.Dispose(); why[f] = bad; return; }
                        f.FileId = i.Id;
                        lock (there) { _held[f] = s; there.Add(f); }
                    }
                    else using (var s = Native.Open(f.Path, out var i))
                    {
                        var bad = Reason(s, i);
                        if (bad != null) { why[f] = bad; return; }
                        f.FileId = i.Id;
                        lock (there) there.Add(f);
                    }

                    string Reason(FileStream s, Native.FileInfo i) =>
                        i.Size != f.Size || i.Modified != f.Modified ? "zmieniony od czasu sprawdzenia"
                        : old && Native.HasHoles(s.SafeFileHandle, f.Size) ? "ma puste fragmenty, więc potrzebne jest pełne porównanie" : null;
                }
                catch (IOException ex) { why[f] = Native.Missing(f.Path) ? "nie ma go już na dysku" : ex.Message.TrimEnd('.'); }
                finally { Advance(1); }
            }, f => { }, true);
            ct.ThrowIfCancellationRequested();

            var keptIds = new HashSet<string>(there.Where(f => !f.Marked).Select(f => f.FileId));
            var ok = new List<FileEntry>();
            foreach (var g in work)
                foreach (var f in g.Files.Where(f => f.Marked && chosen.Contains(f)))
                {
                    if (f.Protected) refused.Add(f.Path + "  (oznaczony „Nie ruszaj”)");
                    else if (f.Path.Length >= 260) refused.Add(f.Path + "  (zbyt długa ścieżka dla Kosza)");
                    else if (TrimmedByShell.IsMatch(f.Path)) refused.Add(f.Path + "  (nazwa z kropką lub spacją na końcu, Kosz mógłby trafić w inny plik)");
                    else if (!there.Contains(f)) refused.Add(f.Path + $"  ({(why.TryGetValue(f, out var w) ? w : "nie do odczytania")})");
                    else if (keptIds.Contains(f.FileId)) refused.Add(f.Path + "  (to ten sam plik na dysku, co kopia, która zostaje)");
                    else if (!g.Files.Any(k => !k.Marked && there.Contains(k) && Compare(f, k) >= Likeness.Quick))
                    {
                        var kept = g.Files.FirstOrDefault(k => !k.Marked && why.ContainsKey(k));
                        refused.Add(f.Path + "  (kopia, która zostaje: " + (kept != null ? why[kept] : "nie jest taka sama") + ")");
                    }
                    else ok.Add(f);
                }
            return ok;
        }

        /// <summary>
        /// Zwraca zaznaczone pliki, które wolno usunąć: każdy ma w grupie niezaznaczoną kopię,
        /// która nadal istnieje i ma tę samą zawartość: całą (full) albo na początku, na końcu i w 32 miejscach.
        /// Zostające kopie są potem trzymane otwarte; po przeniesieniu do Kosza zawołaj Release.
        /// </summary>
        public List<FileEntry> VerifyMarked(IEnumerable<DupeGroup> groups, bool full, List<string> refused, CancellationToken ct, bool ready = false, Func<FileEntry, bool> skip = null)
        {
            // ready: tylko pliki już porównane w całości; reszta zostaje zaznaczona i nie jest odmową
            var chosen = new HashSet<FileEntry>(groups.SelectMany(g => g.Files.Where(f => f.Marked && (!ready || g.Ready(f)) && skip?.Invoke(f) != true)));
            var work = groups.Where(g => g.Files.Any(chosen.Contains)).ToList();
            var toHash = new List<FileEntry>();
            if (ready)
            {
                var check = work.SelectMany(g => g.Files.Where(f => chosen.Contains(f) || !f.Marked && f.FullHash != null)).Distinct().ToList();
                Begin("Upewniam się, że pliki się nie zmieniły", check.Count, false);
                PerDrive(check, ct, f => { if (!Untouched(f)) f.Forget(); Advance(1); }, f => f.Forget());
                ct.ThrowIfCancellationRequested();
                full = true;
            }
            else if (full) foreach (var g in work)
            {
                // Nieaktualny hash liczymy od nowa
                foreach (var f in g.Files.Where(f => f.FullHash != null && !Unchanged(f))) f.FullHash = null;
                var kept = new HashSet<string>(g.Files.Where(f => !f.Marked && f.FullHash != null).Select(f => f.FullHash));
                bool all = g.Files.Any(f => f.Marked && (f.FullHash == null || !kept.Contains(f.FullHash)));
                toHash.AddRange(g.Files.Where(f => f.FullHash == null && (f.Marked || all) && Refresh(f)));
            }
            else
            {
                // Dowód do usunięcia: początek, koniec i 32 próbki; zaznaczone i jedna zostająca kopia, następne tylko gdy ta zawiedzie
                foreach (var f in work.SelectMany(g => g.Files)) f.Checked = false;
                for (;;)
                {
                    var round = work.Where(g => !g.Uncertain).SelectMany(g =>
                    {
                        var m = g.Files.Where(f => chosen.Contains(f) && !f.Protected).ToList();
                        var kept = g.Files.Where(f => !f.Marked).ToList();
                        bool open = m.Any(f => !f.Checked || Alive(f) && !kept.Any(k => k.Checked && Alive(k) && Same(f, k, false)));
                        return open ? m.Concat(kept.OrderBy(k => k.Checked).Take(1)) : m;
                    }).Where(f => !f.Checked).Distinct().ToList();
                    if (round.Count == 0) break;
                    Begin("Porównuję fragmenty plików", round.Count, false);
                    PerDrive(round, ct, f => { try { Prove(f, ct); } finally { f.Checked = true; Advance(1); } }, f => f.Sample = f.Quick = f.FullHash = null);
                    ct.ThrowIfCancellationRequested();
                }
            }
            toHash = toHash.Distinct().ToList();
            // Puste próbki niczego nie dowodzą, więc taki plik liczy się tylko, gdy był już porównany w całości
            var weak = new HashSet<FileEntry>(full ? new List<FileEntry>() : work.SelectMany(g => g.Files).Where(f => f.Checked && f.Weak));
            Begin("Sprawdzam pełną zawartość przed usunięciem", toHash.Sum(f => f.Size), true);
            PerDrive(toHash, ct, f =>
            {
                f.FullHash = FullHash(f, ct);
            }, f => { });
            ct.ThrowIfCancellationRequested();

            if (toHash.Count > 0) _cache?.Flush();
            // Plik, który zostaje, nie może zniknąć pod inną ścieżką (subst, dowiązanie, druga grupa)
            var valid = new HashSet<FileEntry>(work.SelectMany(g => g.Files).Where(f => (f.FullHash != null || !full && f.Checked && f.Sample != null) && StillSame(f)));
            var keptIds = new HashSet<string>(valid.Where(f => !f.Marked).Select(f => f.FileId));

            var ok = new List<FileEntry>();
            foreach (var g in work)
            {
                var kept = g.Files.Where(f => !f.Marked && valid.Contains(f)).ToList();
                foreach (var f in g.Files.Where(chosen.Contains))
                {
                    if (f.Protected) refused.Add(f.Path + "  (oznaczony „Nie ruszaj”)");
                    else if (f.Path.Length >= 260) refused.Add(f.Path + "  (zbyt długa ścieżka dla Kosza)");
                    else if (TrimmedByShell.IsMatch(f.Path)) refused.Add(f.Path + "  (nazwa z kropką lub spacją na końcu, Kosz mógłby trafić w inny plik)");
                    else if (!valid.Contains(f)) refused.Add(f.Path + "  (plik niedostępny lub zmieniony)");
                    else if (keptIds.Contains(f.FileId)) refused.Add(f.Path + "  (to ten sam plik na dysku, co kopia, która zostaje)");
                    else if (!kept.Any(k => Same(f, k, full || weak.Contains(f) || weak.Contains(k))))
                        refused.Add(f.Path + (kept.Count == 0 ? "  (zostająca kopia jest niedostępna albo zmieniona)"
                            : !full && kept.Any(k => Same(f, k, false)) ? "  (ma puste fragmenty, więc potrzebne jest pełne porównanie)" : "  (brak identycznej kopii, która zostaje)"));
                    else
                    {
                        // Uchwyt trzyma zostającą kopię do końca przenoszenia: nikt jej nie zmieni ani nie usunie, także inną ścieżką
                        bool held = kept.Where(k => Same(f, k, full || weak.Contains(f) || weak.Contains(k)))
                            .OrderByDescending(_held.ContainsKey).Any(k => _held.ContainsKey(k) || Hold(k));
                        if (held) ok.Add(f); else refused.Add(f.Path + "  (zostająca kopia jest używana przez inny program)");
                    }
                }
            }
            return ok;
        }

    }
}

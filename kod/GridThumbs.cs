using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Threading;

namespace DupeFinder
{
    /// <summary>Małe miniatury dla okna folderów: tylko widoczne, najpierw te, które Windows ma gotowe.</summary>
    static class GridThumbs
    {
        public const int SmallHeight = 48;
/// <summary>Tyle filmów naraz czytanych z jednego dysku. Talerzowy przy dwóch tylko szarpie głowicą. Dekodowanie już się tu nie liczy.</summary>
        static int PerDisk(string path) => ThumbStore.OnSsd(path) ? 6 : 1;

        sealed class Store
        {
            readonly Dictionary<string, Bitmap> _map = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
            readonly Queue<string> _order = new Queue<string>();
            readonly int _max;
            public Store(int max) { _max = max; }
            public Bitmap Get(string path) => _map.TryGetValue(path, out var b) ? b : null;
            public void Add(string path, Bitmap image)
            {
                if (!_map.ContainsKey(path)) _order.Enqueue(path);
                _map[path] = image;
                while (_order.Count > _max) _map.Remove(_order.Dequeue());   // bez Dispose: obraz może być właśnie rysowany
            }
        }

        static readonly object Lock = new object();
        static readonly Store Small = new Store(8000), Large = new Store(800);
        static readonly HashSet<string> None = new HashSet<string>(StringComparer.OrdinalIgnoreCase), Making = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> Odd = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // tych sami nie umiemy, robi je Windows
        static readonly LinkedList<string> Quick = new LinkedList<string>(), Slow = new LinkedList<string>();
        // Na zapas: Near trafiają do pamięci, Far, na życzenie, tylko na dysk systemowy i gdy nic innego nie czyta filmów
        static readonly LinkedList<string> Near = new LinkedList<string>();
        static readonly Dictionary<string, Queue<string>> Far = new Dictionary<string, Queue<string>>();   // dysk -> pliki
        static volatile bool _idle, _all;
        static int _urgent;   // ile z robionych teraz jest na ekranie
        static readonly Dictionary<string, int> Reading = new Dictionary<string, int>();
        static bool _large, _started;
        static Action _changed;

        public static Bitmap Find(string path, bool large)
        {
            lock (Lock) return large ? Large.Get(path) ?? Small.Get(path) : Small.Get(path) ?? Large.Get(path);
        }

        /// <summary>Miniatury, które za chwilę mogą się przydać: następne zestawy, a potem reszta listy.</summary>
        public static void Ahead(IEnumerable<string> near, IEnumerable<string> far)
        {
            lock (Lock)
            {
                Near.Clear();
                Far.Clear();
                foreach (var p in near.Distinct(StringComparer.OrdinalIgnoreCase)) if (!None.Contains(p) && Small.Get(p) == null) Near.AddLast(p);
                foreach (var p in far.Distinct(StringComparer.OrdinalIgnoreCase)) 
                {
                    if (None.Contains(p) || ThumbStore.Has(p)) continue;
                    var disk = ThumbStore.Disk(p);
                    if (!Far.TryGetValue(disk, out var q)) Far[disk] = q = new Queue<string>();
                    q.Enqueue(p);
                }
                Monitor.PulseAll(Lock);
            }
        }

        /// <summary>Ile miniatur z całej listy zostało do zrobienia.</summary>
        public static int Left { get { lock (Lock) return Far.Values.Sum(q => q.Count); } }

        /// <summary>Czy robić miniatury całej listy. Tylko na życzenie, bo czyta wszystkie dyski.</summary>
        public static bool All { get => _all; set { _all = value; if (value) Wake(); } }

        /// <summary>Czy dyski są wolne, więc można robić miniatury z reszty listy.</summary>
        public static bool Idle { set { if (_idle == value) return; _idle = value; if (value) Wake(); } }

        public static bool Missing(string path) { lock (Lock) return None.Contains(path); }

        /// <summary>Miniatury widoczne teraz. Poprzednie, jeszcze nierozpoczęte zlecenia przepadają.</summary>
        public static void Want(IEnumerable<string> paths, bool large, Action changed)
        {
            lock (Lock)
            {
                _large = large;
                _changed = changed;
                Quick.Clear();
                Slow.Clear();
                foreach (var p in paths.Distinct(StringComparer.OrdinalIgnoreCase))
                    if (!None.Contains(p) && (large ? Large : Small).Get(p) == null) Quick.AddLast(p);
                Update();
                Monitor.PulseAll(Lock);
                if (_started) return;
                _started = true;
            }
            for (int i = 0; i < 2 + Math.Max(14, Environment.ProcessorCount); i++)   // tyle filmów naraz się dekoduje
            {
                bool quickOnly = i < 2;
                var t = new Thread(() => Work(quickOnly)) { IsBackground = true };
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
            }
        }

        internal static bool Working { get { lock (Lock) return Making.Count > 0; } }

        internal static void Wake() { lock (Lock) Monitor.PulseAll(Lock); }

        static void Update() => Engine.Yield(typeof(GridThumbs), Slow.Count + _urgent > 0);

        static string Take(LinkedList<string> list, bool slow)
        {
            for (var n = list.First; n != null; n = n.Next)
            {
                if (Making.Contains(n.Value) || slow && Reading.TryGetValue(ThumbStore.Disk(n.Value), out int busy) && busy >= PerDisk(n.Value)) continue;
                list.Remove(n);
                return n.Value;
            }
            return null;
        }

        static string TakeFar()
        {
            foreach (var p in Far)
            {
                if (p.Value.Count == 0 || Reading.TryGetValue(p.Key, out int busy) && busy >= PerDisk(p.Value.Peek())) continue;
                while (p.Value.Count > 0)
                {
                    var path = p.Value.Dequeue();
                    if (!Making.Contains(path) && !ThumbStore.Has(path)) return path;
                }
            }
            return null;
        }

        static void Work(bool quickOnly)
        {
            for (;;)
            {
                string path, disk = null;
                bool quick, large, odd = false, ahead = false, far = false;
                lock (Lock)
                {
                    for (;;)
                    {
                        if (Engine.Hushed) { Monitor.Wait(Lock); continue; }
                        ahead = far = false;
                        path = Take(Quick, false);
                        quick = path != null;
                        if (path == null && !quickOnly)
                        {
                            path = Take(Slow, true);
                            ahead = path == null;
                            if (ahead) path = Take(Near, true);
                            far = ahead && path == null && _idle && _all;
                            if (far) path = TakeFar();
                        }
                        if (path != null) break;
                        Monitor.Wait(Lock);
                    }
                    large = _large;
                    Making.Add(path);
                    if (!quick)
                    {
                        odd = Odd.Contains(path);
                        disk = ThumbStore.Disk(path);
                        Reading.TryGetValue(disk, out int n);
                        Reading[disk] = n + 1;
                        if (!ahead) _urgent++;
                    }
                }
                Bitmap image = null, small = null;
                try
                {
                    if (quick || ahead && !odd) image = Thumbnails.Cached(path, !large);
                    if (image == null && !quick)
                    {
                        if (odd) image = Thumbnails.FromWindows(path);
                        else
                        {
                            var frame = KeyFrame.Read(path);
                            // Dysk skończył swoje: następny film może się już czytać, gdy ten się dekoduje
                            lock (Lock) { Reading[disk]--; disk = null; Monitor.PulseAll(Lock); }
                            image = Thumbnails.FromFrame(path, frame);
                        }
                    }
                    if (image != null) small = Shrink(image);
                }
                catch (Exception) { }   // dodatek do Eksploratora, który robi miniatury, może zawieść dowolnie
                Action changed;
                lock (Lock)
                {
                    Making.Remove(path);
                    if (disk != null) Reading[disk]--;
                    if (!quick && !ahead) _urgent--;
                    if (far && small != null)
                    {
                        if (small != image) small.Dispose();
                        image.Dispose();   // zostaje na dysku systemowym
                    }
                    else if (small != null)
                    {
                        Small.Add(path, small);
                        if (large || !quick && !ahead && image.Width >= 200) Large.Add(path, image);
                    }
                    else if (quick) Slow.AddLast(path);
                    else if (!odd)
                    {
                        Odd.Add(path);
                        if (!far) (ahead ? Near : Slow).AddLast(path);
                        else if (Far.TryGetValue(ThumbStore.Disk(path), out var rest)) rest.Enqueue(path);
                    }
                    else None.Add(path);
                    Update();
                    Monitor.PulseAll(Lock);
                    changed = _changed;
                }
                if (small != null || odd) changed?.Invoke();
            }
        }

        static Bitmap Shrink(Bitmap image)
        {
            if (image.Height <= SmallHeight) return image;
            var small = new Bitmap(Math.Max(1, image.Width * SmallHeight / image.Height), SmallHeight, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(image, 0, 0, small.Width, small.Height);
            }
            return small;
        }
    }
}

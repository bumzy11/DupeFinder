using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace DupeFinder
{
    /// <summary>Miniatury z Windows, te same, które pokazuje Eksplorator. Wywoływać z wątku STA.</summary>
    static class Thumbnails
    {
        [StructLayout(LayoutKind.Sequential)]
        struct SIZE { public int W, H; }

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemImageFactory
        {
            [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr bitmap);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr ctx, [In] ref Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);
        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr h);

        const int ThumbnailOnly = 0x8, InCacheOnly = 0x10, BiggerOk = 0x1;   // bez zwykłej ikony pliku, gdy miniatury nie ma
        const int Size = 256;

        sealed class Job
        {
            public string Path;
            public int Index;
            public Action<int, Bitmap, bool> Done;   // null: tylko na zapas
        }

        static readonly object Lock = new object();
        static readonly LinkedList<Job> Quick = new LinkedList<Job>();   // wyjęcie z pamięci Windows
        static readonly LinkedList<Job> Slow = new LinkedList<Job>();    // robienie miniatury z pliku
        static readonly Dictionary<string, Bitmap> Ready = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        static readonly Queue<string> Order = new Queue<string>();
        static readonly HashSet<string> Making = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static int _waiting;   // ile miniatur, na które ktoś patrzy, jeszcze się robi
        static bool _started;

        /// <summary>
        /// Miniatury do pokazania teraz. done(numer, obraz, czyOstatnia) woła wątek roboczy; najpierw to, co Windows ma gotowe.
        /// Poprzednie, jeszcze nierozpoczęte zlecenia przepadają.
        /// </summary>
        public static void Show(List<string> paths, Action<int, Bitmap, bool> done)
        {
            var ready = new List<(int, Bitmap)>();
            lock (Lock)
            {
                Start();
                Quick.Clear();
                Slow.Clear();
                for (int i = 0; i < paths.Count; i++)
                    if (Ready.TryGetValue(paths[i], out var image)) ready.Add((i, image));
                    else Quick.AddLast(new Job { Path = paths[i], Index = i, Done = done });
                Update();
                Monitor.PulseAll(Lock);
            }
            foreach (var (i, image) in ready) done(i, image, true);
        }

        /// <summary>Miniatury, które za chwilę mogą się przydać. Czekają, aż będą gotowe te z Show.</summary>
        public static void Prepare(List<string> paths)
        {
            lock (Lock)
            {
                foreach (var p in paths.Where(p => !Ready.ContainsKey(p))) Quick.AddLast(new Job { Path = p });
                Monitor.PulseAll(Lock);
            }
        }

        /// <summary>Wstrzymuje robienie miniatur do Dispose.</summary>
        internal static IDisposable Hush() => new Silence();

        sealed class Silence : IDisposable
        {
            public Silence()
            {
                Interlocked.Increment(ref Engine._hushed);
                // Zaczęte miniatury trzymają otwarte pliki, więc dajemy im chwilę na skończenie
                var limit = Environment.TickCount + 3000;
                while ((Working || GridThumbs.Working) && Environment.TickCount - limit < 0) Thread.Sleep(20);
            }

            public void Dispose()
            {
                if (Interlocked.Decrement(ref Engine._hushed) > 0) return;
                Wake();
                GridThumbs.Wake();
            }
        }

        internal static bool Working { get { lock (Lock) return Making.Count > 0; } }

        internal static void Wake() { lock (Lock) Monitor.PulseAll(Lock); }

        static void Start()
        {
            if (_started) return;
            _started = true;
            // Jeden wątek tylko do gotowych, żeby nie czekały za powolnymi
            for (int i = 0; i < 4; i++)
            {
                bool quickOnly = i == 0;
                var t = new Thread(() => Work(quickOnly)) { IsBackground = true };
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
            }
        }

        /// <summary>Gdy ktoś patrzy na pustą miniaturę, sprawdzanie plików ustępuje jej dysku.</summary>
        static void Update()
        {
            Engine.Yield(typeof(Thumbnails), _waiting > 0 || Slow.Any(j => j.Done != null));
        }

        static Job Take(LinkedList<Job> list)
        {
            for (var n = list.First; n != null; n = n.Next)
                if (!Making.Contains(n.Value.Path)) { list.Remove(n); return n.Value; }
            return null;
        }

        static void Work(bool quickOnly)
        {
            for (;;)
            {
                Job job;
                bool quick;
                lock (Lock)
                {
                    for (;;)
                    {
                        if (Engine.Hushed) { Monitor.Wait(Lock); continue; }
                        job = Take(Quick);
                        quick = job != null;
                        if (job == null && !quickOnly) job = Take(Slow);
                        if (job != null) break;
                        Monitor.Wait(Lock);
                    }
                    if (Ready.TryGetValue(job.Path, out var known))
                    {
                        Update();
                        job.Done?.Invoke(job.Index, known, true);
                        continue;
                    }
                    Making.Add(job.Path);
                    if (!quick && job.Done != null) _waiting++;
                }
                Bitmap image = null;
                try { image = quick ? Cached(job.Path) : Make(job.Path); }
                catch (Exception) { }   // dodatek do Eksploratora, który robi miniatury, może zawieść dowolnie
                finally
                {
                    lock (Lock)
                    {
                        Making.Remove(job.Path);
                        if (!quick && job.Done != null) _waiting--;
                        if (image != null)
                        {
                            Ready[job.Path] = image;
                            Order.Enqueue(job.Path);
                            // Stare zostawiamy odśmiecaniu: mogą być jeszcze na ekranie
                            if (Order.Count > 400) Ready.Remove(Order.Dequeue());
                        }
                        else if (quick)
                        {
                            if (job.Done != null)
                            {
                                var n = Slow.First;
                                while (n != null && n.Value.Done != null) n = n.Next;
                                if (n == null) Slow.AddLast(job); else Slow.AddBefore(n, job);
                            }
                            else Slow.AddLast(job);
                        }
                        Update();
                        Monitor.PulseAll(Lock);
                    }
                }
                if (image != null || !quick) job.Done?.Invoke(job.Index, image, true);
            }
        }

        /// <summary>Gotowa miniatura: nasza zapamiętana albo ta, którą ma Windows. Nie czyta zawartości pliku.</summary>
        internal static Bitmap Cached(string path, bool smallest = false)
        {
            var known = ThumbStore.Get(path, smallest ? 0 : 200);
            if (known != null) return known;
            // Jedno pytanie zamiast czterech: Windows sam wybiera najbliższy większy rozmiar
            var image = Get(path, smallest ? 96 : Size, ThumbnailOnly | InCacheOnly | BiggerOk);
            return image != null ? Keep(path, image) : smallest ? null : ThumbStore.Get(path);
        }

        /// <summary>Robi miniaturę z zawartości pliku.</summary>
        internal static Bitmap Make(string path) => FromFrame(path, KeyFrame.Read(path)) ?? FromWindows(path);

        /// <summary>Miniatura z wczytanej już klatki. Null, gdy nie da się jej rozkodować albo nic na niej nie widać.</summary>
        internal static Bitmap FromFrame(string path, KeyFrame frame)
        {
            var image = Decoder.Decode(frame, Size);
            if (image == null) return null;
            if (!Blank(image)) return Keep(path, image);
            image.Dispose();
            return null;
        }

        /// <summary>Miniatura zrobiona przez Windows. Wolna, bo Windows robi je prawie po jednej, ale umie więcej formatów.</summary>
        internal static Bitmap FromWindows(string path)
        {
            var image = Get(path, Size, ThumbnailOnly | BiggerOk);
            return image == null ? null : Keep(path, image);
        }

        /// <summary>Czy obraz jest prawie jednolity, na przykład czarny początek filmu.</summary>
        static bool Blank(Bitmap image)
        {
            int min = 255, max = 0;
            for (int y = 0; y < 12; y++)
                for (int x = 0; x < 16; x++)
                {
                    var c = image.GetPixel((2 * x + 1) * image.Width / 32, (2 * y + 1) * image.Height / 24);
                    int light = (c.R * 3 + c.G * 6 + c.B) / 10;
                    min = Math.Min(min, light);
                    max = Math.Max(max, light);
                }
            return max - min < 12;
        }

        /// <summary>Zmniejsza do Size i zapamiętuje.</summary>
        static Bitmap Keep(string path, Bitmap image)
        {
            if (image.Width > Size || image.Height > Size)
            {
                double k = Math.Min((double)Size / image.Width, (double)Size / image.Height);
                var small = new Bitmap(Math.Max(1, (int)(image.Width * k)), Math.Max(1, (int)(image.Height * k)));
                using (var g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.DrawImage(image, 0, 0, small.Width, small.Height);
                }
                image.Dispose();
                image = small;
            }
            ThumbStore.Put(path, image);
            return image;
        }

        /// <summary>Miniatura albo null, gdy Windows nie umie jej zrobić.</summary>
        static Bitmap Get(string path, int size, int flags)
        {
            var attributes = Native.Attributes(path);
            if (attributes == null || (attributes.Value & Native.CloudOnly) != 0) return null;
            IShellItemImageFactory item = null;
            var h = IntPtr.Zero;
            try
            {
                var iid = typeof(IShellItemImageFactory).GUID;
                SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out item);
                return item.GetImage(new SIZE { W = size, H = size }, flags, out h) == 0 && h != IntPtr.Zero ? Image.FromHbitmap(h) : null;
            }
            catch (Exception ex) when (ex is COMException || ex is InvalidCastException || ex is NotImplementedException
                || ex is ExternalException || ex is System.IO.IOException || ex is ArgumentException || ex is UnauthorizedAccessException)
            {
                return null;
            }
            finally
            {
                if (h != IntPtr.Zero) DeleteObject(h);
                if (item != null) Marshal.ReleaseComObject(item);
            }
        }

    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DupeFinder
{
    /// <summary>
    /// Sprawdza pliki w tle, gdy użytkownik przegląda listę. Szybkie rozpoznanie ma pierwszeństwo i wchodzi
    /// w środek długiego czytania. Każdy fizyczny dysk pracuje osobno: talerzowy jednym wątkiem, SSD czterema.
    /// </summary>
    sealed class Checker
    {
        sealed class Disk
        {
            public readonly Queue<FileEntry> Quick = new Queue<FileEntry>(), Full = new Queue<FileEntry>();
            public long Read;                                                  // bajty przeczytane od startu programu
            public readonly Queue<(DateTime Time, long Read)> Speed = new Queue<(DateTime, long)>();
        }

        public struct State
        {
            public int Quick, Full;      // ile plików czeka lub jest czytanych
            public long Bytes;           // ile zostało do przeczytania w całości
            public double Seconds;       // przewidywany czas, 0 gdy jeszcze nie wiadomo
            public double Rate;          // bajty na sekundę, wszystkie dyski razem
        }

        readonly Engine _engine;
        readonly HashCache _cache;
        readonly Action _changed;
        readonly object _lock = new object();
        readonly Dictionary<string, Disk> _roots = new Dictionary<string, Disk>(), _disks = new Dictionary<string, Disk>();
        readonly HashSet<FileEntry> _busy = new HashSet<FileEntry>();
        HashSet<FileEntry> _wantFull = new HashSet<FileEntry>(), _wantQuick = new HashSet<FileEntry>();
        List<FileEntry> _newQuick, _newFull;
        int _suspended;

        public Checker(HashCache cache, Action changed)
        {
            _cache = cache;
            _engine = new Engine(null, cache);
            _changed = changed;
            Start(Planner);
        }

        static void Start(ThreadStart work) => new Thread(work) { IsBackground = true }.Start();

        /// <summary>Nowa kolejka zastępuje poprzednią. Czytany właśnie plik jest przerywany tylko, gdy nie ma go w nowej.</summary>
        public void Plan(List<FileEntry> quick, List<FileEntry> full)
        {
            lock (_lock)
            {
                _newQuick = quick;
                _newFull = full;
                _wantQuick = new HashSet<FileEntry>(quick);
                _wantFull = new HashSet<FileEntry>(full);
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>Wstrzymuje czytanie i czeka, aż wszystkie pliki będą zamknięte. Nie wołać z wątku okna.</summary>
        public void Suspend()
        {
            lock (_lock)
            {
                _suspended++;
                while (_busy.Count > 0) Monitor.Wait(_lock);
            }
        }

        public void Resume() { lock (_lock) { _suspended--; Monitor.PulseAll(_lock); } }

        // Rozdziela pliki na dyski poza wątkiem okna, bo pytanie o numer dysku może chwilę trwać
        void Planner()
        {
            for (;;)
            {
                List<FileEntry> quick, full;
                lock (_lock)
                {
                    while (_newQuick == null) Monitor.Wait(_lock);
                    quick = _newQuick; full = _newFull;
                    _newQuick = _newFull = null;
                }
                foreach (var root in quick.Concat(full).Select(f => f.Root).Distinct().Where(r => !_roots.ContainsKey(r)).ToList())
                {
                    var key = Native.DiskKey(root);
                    int threads = Native.IsSsd(root) ? 4 : 1;
                    lock (_lock)
                    {
                        if (!_disks.TryGetValue(key, out var disk))
                        {
                            _disks[key] = disk = new Disk();
                            var d = disk;
                            for (int i = 0; i < threads; i++) Start(() => Work(d));
                        }
                        _roots[root] = disk;
                    }
                }
                lock (_lock)
                {
                    if (_newQuick != null) continue;   // jest już nowszy plan
                    foreach (var d in _disks.Values) { d.Quick.Clear(); d.Full.Clear(); }
                    foreach (var f in quick) _roots[f.Root].Quick.Enqueue(f);
                    foreach (var f in full) _roots[f.Root].Full.Enqueue(f);
                    Monitor.PulseAll(_lock);
                }
            }
        }

        // Wołać z _lock. Plany nakładają się na trwającą pracę, więc gotowe i zajęte pliki są tu pomijane
        FileEntry Take(Queue<FileEntry> queue, HashSet<FileEntry> wanted, Func<FileEntry, bool> open)
        {
            while (_suspended == 0 && queue.Count > 0)
            {
                var f = queue.Dequeue();
                if (wanted.Contains(f) && open(f) && _busy.Add(f)) return f;
            }
            return null;
        }

        FileEntry TakeQuick(Disk d) => Take(d.Quick, _wantQuick, f => f.Problem == null && (f.Print == null || f.Fresh));
        FileEntry TakeFull(Disk d) => Take(d.Full, _wantFull, f => f.Problem == null && f.FullHash == null);

        void Work(Disk d)
        {
            for (;;)
            {
                FileEntry quick, full = null;
                lock (_lock)
                    while ((quick = TakeQuick(d)) == null && (full = TakeFull(d)) == null) Monitor.Wait(_lock);
                if (quick != null) RunQuick(quick); else RunFull(d, full);
            }
        }

        void RunQuick(FileEntry f)
        {
            try { _engine.Look(f); }
            catch (Exception ex) { Fail(f, ex); }
            Finish(f);
        }

        void RunFull(Disk d, FileEntry f)
        {
            for (int attempt = 0; ; attempt++)
                try
                {
                    _engine.ReadWhole(f, n =>
                    {
                        if (_suspended == 0) Engine.Gate.Wait(3000);   // miniatury, na które ktoś czeka, idą pierwsze
                        for (;;)
                        {
                            FileEntry q;
                            lock (_lock)
                            {
                                if (n > 0) { d.Read += n; n = 0; }
                                q = TakeQuick(d);
                                if (q == null) return _suspended == 0 && _wantFull.Contains(f);
                            }
                            RunQuick(q);
                        }
                    });
                    break;
                }
                catch (Exception ex)
                {
                    // Dysk na USB potrafi się na chwilę rozłączyć, więc jeden błąd niczego nie przesądza
                    if (attempt == 0 && !(ex is Engine.ProblemException) && !(ex is Engine.ChangedException)) { Thread.Sleep(1500); continue; }
                    Fail(f, ex);
                    break;
                }
            Finish(f);
        }

        static void Fail(FileEntry f, Exception ex)
        {
            f.Forget();
            f.Fresh = false;
            f.Problem = ex is Engine.ProblemException ? ex.Message : ex is Engine.ChangedException ? "plik zmieniony" : "nie do odczytania";
        }

        void Finish(FileEntry f)
        {
            bool idle;
            f.Percent = -1;
            lock (_lock)
            {
                _busy.Remove(f);
                idle = _busy.Count == 0;
                Monitor.PulseAll(_lock);
            }
            if (idle) _cache.Flush();
            _changed();
        }

        public bool IsBusy(FileEntry f) { lock (_lock) return _busy.Contains(f); }

        public State Now()
        {
            lock (_lock)
            {
                var s = new State();
                var now = DateTime.UtcNow;
                var left = new Dictionary<Disk, long>();
                foreach (var f in _wantQuick) if (f.Problem == null && (f.Print == null || f.Fresh)) s.Quick++;
                foreach (var f in _wantFull)
                {
                    if (f.Problem != null || f.FullHash != null) continue;
                    s.Full++;
                    int percent = f.Percent;
                    long bytes = percent > 0 ? f.Size - f.Size / 100 * percent : f.Size;
                    s.Bytes += bytes;
                    if (_roots.TryGetValue(f.Root, out var d)) { left.TryGetValue(d, out long b); left[d] = b + bytes; }
                }
                foreach (var d in _disks.Values)
                {
                    if (!left.ContainsKey(d)) { d.Speed.Clear(); continue; }   // bezczynność nie zaniża prędkości
                    d.Speed.Enqueue((now, d.Read));
                    while (d.Speed.Count > 2 && (now - d.Speed.Peek().Time).TotalSeconds > 20) d.Speed.Dequeue();
                    double seconds = (now - d.Speed.Peek().Time).TotalSeconds;
                    double rate = seconds >= 2 ? (d.Read - d.Speed.Peek().Read) / seconds : 0;
                    s.Rate += rate;
                    if (rate > 0 && left.TryGetValue(d, out long b)) s.Seconds = Math.Max(s.Seconds, b / rate);
                }
                return s;
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace DupeFinder
{
    // Szybkie rozpoznanie (odcisk M) i pełne porównanie pojedynczych plików, wołane przez Checker.
    public sealed partial class Engine
    {
        const int MaxIndex = 16 * 1024 * 1024;

        /// <summary>
        /// Co wiadomo o dwóch plikach. Pełna zawartość rozstrzyga, inaczej każda znaleziona różnica wygrywa ze zgodnością.
        /// Wyniki różnych rodzajów nie są ze sobą porównywane.
        /// </summary>
        public static Likeness Compare(FileEntry a, FileEntry b)
        {
            // Ten sam plik pod dwiema ścieżkami nie jest kopią
            if (a.FileId != null && a.FileId == b.FileId && a.FileId != "-" && !a.FileId.EndsWith(":0:0")) return Likeness.Different;
            if (a.FullHash != null && b.FullHash != null) return a.FullHash == b.FullHash ? Likeness.Full : Likeness.Different;
            var best = Likeness.Unknown;
            if (a.Sample != null && b.Sample != null && a.Sample.StartsWith("L:") == b.Sample.StartsWith("L:"))
            {
                bool ends = a.Quick != null && b.Quick != null;
                if (a.Sample != b.Sample || ends && a.Quick != b.Quick) return Likeness.Different;
                best = ends && !a.Sample.StartsWith("L:") ? Likeness.Quick : Likeness.Light;
            }
            if (a.Print != null && b.Print != null)
            {
                if (a.Print != b.Print) return Likeness.Different;
                if (best < Likeness.Quick) best = a.Print[0] == 'W' ? Likeness.Light : Likeness.Quick;
            }
            return best;
        }

        /// <summary>Wpisuje zapamiętane wyniki. Nie dotyka dysków z filmami.</summary>
        public void Recall(IEnumerable<DupeGroup> groups)
        {
            if (_cache == null) return;
            foreach (var f in groups.SelectMany(g => g.Files)) _cache.Fill(f);
        }

        /// <summary>
        /// Dzieli grupy, w których wiadomo, że zawartość jest różna, i odrzuca pliki bez żadnej możliwej kopii. Zwraca, ile odrzucono.
        /// </summary>
        public static int Split(List<DupeGroup> groups)
        {
            int dropped = 0;
            for (int n = groups.Count - 1; n >= 0; n--)
            {
                var g = groups[n];
                var parts = new List<List<FileEntry>>();
                foreach (var f in g.Files)
                {
                    // Plik niesprawdzony łączy części, bo może być kopią każdego z nich
                    var fits = parts.Where(p => p.Any(o => Compare(f, o) != Likeness.Different)).ToList();
                    if (fits.Count == 0) { parts.Add(new List<FileEntry> { f }); continue; }
                    fits[0].Add(f);
                    foreach (var p in fits.Skip(1)) { fits[0].AddRange(p); parts.Remove(p); }
                }
                if (parts.Count == 1) continue;
                dropped += parts.Count(p => p.Count == 1);
                groups.RemoveAt(n);
                groups.InsertRange(n, parts.Where(p => p.Count > 1).Select(p =>
                {
                    var part = ToGroup(p);
                    if (part.Files.All(f => f.Marked)) part.Files[0].Marked = false;
                    part.Uncertain = g.Uncertain;
                    return part;
                }));
            }
            return dropped;
        }

        /// <summary>Numer i daty z dysku. Wyniki pliku, który się zmienił, przestają obowiązywać.</summary>
        static void Identify(FileEntry f, FileStream s, Native.FileInfo info)
        {
            long changed = Native.ChangeTime(s.SafeFileHandle);
            if (f.FileId != null && (info.Modified != f.Modified || changed != f.Changed || changed != 0 && info.Id != f.FileId)) f.Forget();
            f.Modified = info.Modified;
            f.FileId = info.Id;
            f.Changed = changed;
        }

        static void CheckPresent(FileEntry f)
        {
            var a = Native.Attributes(f.Path);
            if (a == null) throw new ProblemException(Native.Missing(f.Path) ? "brak pliku" : "nie do odczytania");
            if ((a.Value & Native.CloudOnly) != 0) throw new ProblemException("tylko w chmurze");
        }

        internal sealed class ProblemException : IOException { public ProblemException(string m) : base(m) { } }

        /// <summary>Szybkie rozpoznanie: spis klatek i kilka krótkich miejsc. Wynik zostaje w pliku i w pamięci programu.</summary>
        internal void Look(FileEntry f)
        {
            CheckPresent(f);
            using (var s = OpenChecked(f, out var info, true))
            {
                if (f.Fresh) f.Forget();
                Identify(f, s, info);
                if (!f.Fresh) _cache?.Fill(f);
                f.Fresh = false;
                if (f.Print == null) TakePrint(f, s);
            }
        }

        void TakePrint(FileEntry f, FileStream s)
        {
            var print = ReadPrint(s, f.Size);
            if (Native.ChangeTime(s.SafeFileHandle) != f.Changed) throw new ChangedException("Plik zmienił się w trakcie czytania.");
            f.Print = print;
            if (print[0] == 'M') _cache?.Put(f, 'M', print.Substring(2));
        }

        /// <summary>
        /// Odcisk M: początek, spis klatek (moov), miejsca w 5% i 50% długości i koniec. Bez spisu ze zmiennymi rozmiarami klatek
        /// dochodzi 16 miejsc. Układ nie może się zmienić, nowy musi dostać nową literę w pamięci wyników.
        /// </summary>
        static string ReadPrint(FileStream s, long size)
        {
            using (var sha = new SHA256Cng())
            {
                void Add(byte[] b) => sha.TransformBlock(b, 0, b.Length, null, 0);
                byte[] At(long pos, int n)
                {
                    var b = new byte[n];
                    s.Position = pos;
                    Fill(s, b, n);
                    return b;
                }
                bool proof = !Native.HasHoles(s.SafeFileHandle, size);
                if (size <= 2 * Block) { Add(At(0, (int)size)); proof = true; }
                else
                {
                    var head = At(0, Block);
                    Add(head);
                    var index = FindIndex(head, size, At, out long at, out long length) ? At(at, (int)Math.Min(length, MaxIndex)) : new byte[0];
                    bool frames = HasFrameSizes(index);
                    Add(BitConverter.GetBytes((long)index.Length));
                    Add(index);
                    var places = new List<long> { (long)((size - Block) * 0.05), (size - Block) / 2 };
                    if (!frames) for (int i = 0; i < 16; i++) places.Add((long)((size - Block) * ((i + 0.5) / 16)));
                    bool empty = true;
                    foreach (var p in places.OrderBy(p => p))
                    {
                        var b = At(p, Block);
                        empty &= Uniform(b);
                        Add(b);
                    }
                    Add(At(size - Block, Block));
                    if (empty) proof = false;   // same zera w środku niczego nie dowodzą
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                return (proof ? "M:" : "W:") + Hex(sha.Hash);
            }
        }

        static long Big(byte[] b, int i) => (long)b[i] << 24 | (long)b[i + 1] << 16 | (long)b[i + 2] << 8 | b[i + 3];

        /// <summary>Szuka części moov, skacząc po nagłówkach MP4 i MOV.</summary>
        static bool FindIndex(byte[] head, long size, Func<long, int, byte[]> read, out long at, out long length)
        {
            at = length = 0;
            long pos = 0;
            for (int hop = 0; hop < 32 && pos + 16 <= size; hop++)
            {
                byte[] b;
                if (pos + 16 <= head.Length) { b = new byte[16]; Buffer.BlockCopy(head, (int)pos, b, 0, 16); }
                else b = read(pos, 16);
                var type = Encoding.ASCII.GetString(b, 4, 4);
                if (pos == 0 && !new[] { "ftyp", "wide", "moov", "mdat", "free", "skip" }.Contains(type)) return false;
                long n = Big(b, 0);
                if (n == 1) n = Big(b, 8) << 32 | Big(b, 12);
                if (n == 0) n = size - pos;
                if (n < 8 || n > size - pos) return false;
                if (type == "moov") { at = pos; length = n; return true; }
                pos += n;
            }
            return false;
        }

        /// <summary>Czy spis podaje rozmiar każdej klatki osobno. Tylko wtedy odróżnia filmy o tej samej długości.</summary>
        static bool HasFrameSizes(byte[] m)
        {
            for (int i = 4; i + 16 <= m.Length; i++)
                if (m[i] == 's' && m[i + 1] == 't' && m[i + 2] == 's' && m[i + 3] == 'z' && Big(m, i + 8) == 0 && Big(m, i + 12) >= 30) return true;
            return false;
        }

        /// <summary>Czyta cały plik i zapamiętuje jego SHA-256. step(bajty) wołane co 1 MB, false przerywa bez wyniku.</summary>
        internal void ReadWhole(FileEntry f, Func<long, bool> step)
        {
            CheckPresent(f);
            using (var s = OpenChecked(f, out var info))
            using (var sha = new SHA256Cng())
            {
                Identify(f, s, info);
                _cache?.Fill(f);
                if (f.Print == null) TakePrint(f, s);   // na exFAT po nim poznajemy przed usunięciem, że to dalej ten sam plik
                if (f.FullHash != null) return;
                s.Position = 0;
                var buf = new byte[1024 * 1024];
                long done = 0;
                int r;
                while ((r = s.Read(buf, 0, buf.Length)) > 0)
                {
                    sha.TransformBlock(buf, 0, r, null, 0);
                    done += r;
                    f.Percent = (int)(done * 100 / f.Size);
                    if (!step(r)) return;
                }
                if (done != f.Size) throw new IOException("Plik jest krótszy, niż powinien.");
                sha.TransformFinalBlock(buf, 0, 0);
                if (Native.ChangeTime(s.SafeFileHandle) != f.Changed || !SameTime(f)) throw new ChangedException("Plik zmienił się w trakcie czytania.");
                f.FullHash = Hex(sha.Hash);
                _cache?.Put(f, 'F', f.FullHash);
            }
        }

        // exFAT nie ma czasu zmiany, więc zapis w trakcie czytania widać tylko po dacie i rozmiarze
        static bool SameTime(FileEntry f)
        {
            using (Native.Open(f.Path, out var i)) return i.Size == f.Size && i.Modified == f.Modified;
        }

        /// <summary>
        /// Czy plik porównany w całości jest nadal taki sam. NTFS mówi to czasem zmiany; na exFAT czytamy od nowa szybki odcisk.
        /// </summary>
        static bool Untouched(FileEntry f)
        {
            using (var s = Native.Open(f.Path, out var i, Native.ReadOnlyShare))
            {
                long changed = Native.ChangeTime(s.SafeFileHandle);
                if (f.FullHash == null || i.Size != f.Size || i.Modified != f.Modified || changed != f.Changed) return false;
                if (changed != 0) return i.Id == f.FileId;
                f.FileId = i.Id;
                return f.Print != null && ReadPrint(s, f.Size) == f.Print;
            }
        }
    }
}

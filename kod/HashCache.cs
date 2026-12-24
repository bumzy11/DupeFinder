using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace DupeFinder
{
    /// <summary>
    /// Pamięta policzone hashe między uruchomieniami. Wpis pasuje tylko, gdy zgadzają się ścieżka, numer pliku na dysku,
    /// rozmiar, data modyfikacji i czas zmiany z NTFS. Bez czasu zmiany (np. exFAT) zapamiętywane są tylko
    /// L, M i F, a przed usunięciem szybki odcisk takich plików (M) jest czytany od nowa.
    /// </summary>
    sealed class HashCache
    {
        public static string DefaultFile => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DupeFinder", "hashe-v1.txt");

        readonly ConcurrentDictionary<string, string> _map = new ConcurrentDictionary<string, string>();
        // To samo po ścieżce, rozmiarze i dacie, czyli po tym, co podaje Everything: bez otwierania pliku
        readonly ConcurrentDictionary<string, string> _byPath = new ConcurrentDictionary<string, string>();
        readonly string _file;
        readonly object _lock = new object();
        readonly StringBuilder _pending = new StringBuilder();
        int _written = Environment.TickCount;

        public HashCache(string file)
        {
            _file = file;
            try
            {
                if (!File.Exists(file)) return;
                foreach (var line in File.ReadLines(file, Encoding.UTF8))
                {
                    int tab = line.IndexOf('\t');
                    if (tab == 64) Add(line.Substring(65), line.Substring(0, 64));   // ucięty wiersz nie pasuje i odpada
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        void Add(string key, string hash)
        {
            _map[key] = hash;
            var p = key.Split('|');   // rodzaj, numer, rozmiar, data, zmiana, ścieżka, kropka
            if (p.Length == 7 && p[6] == ".") _byPath[p[0] + "|" + p[2] + "|" + p[3] + "|" + p[5]] = hash + "|" + p[1] + "|" + p[4];
        }

        string[] ByPath(FileEntry f, char kind) =>
            _byPath.TryGetValue(kind + "|" + f.Size + "|" + f.Modified + "|" + f.Path.ToUpperInvariant(), out var v) ? v.Split('|') : null;

        public bool Knows(FileEntry f, char kind) => ByPath(f, kind) != null;

        /// <summary>
        /// Wynik bez dotykania dysku. Podmianę z zachowaną datą wykrywa dopiero Engine.Unchanged przed usunięciem,
        /// bo dostaje stąd numer pliku i czas zmiany z chwili czytania.
        /// </summary>
        public bool Recall(FileEntry f, char kind, bool whole)
        {
            // Skrócony wynik (L) obejmuje już początek i koniec pliku
            var s = whole ? null : ByPath(f, kind);
            var q = whole || kind == 'S' ? ByPath(f, 'Q') : s;
            if (whole) s = q;
            if (q == null || s == null || q[1] != s[1] || q[2] != s[2] || !long.TryParse(q[2], out var changed)) return false;
            f.FileId = q[1];
            f.Changed = changed;
            f.FullHash = whole ? q[0] : null;
            f.Sample = whole ? null : Engine.Tag(kind, s[0]);
            f.Quick = kind == 'S' || whole ? q[0] : f.Sample;
            return true;
        }

        // Numer pliku na exFAT może się zmienić po podłączeniu dysku, więc M i F go tam nie używają
        /// <summary>Wszystkie pasujące wyniki naraz, bez dotykania dysku.</summary>
        public void Fill(FileEntry f)
        {
            string Take(char kind)
            {
                var v = ByPath(f, kind);
                if (v == null || !long.TryParse(v[2], out var changed)) return null;
                if (f.FileId == null) { f.FileId = v[1]; f.Changed = changed; }
                return changed == f.Changed && (changed == 0 || v[1] == f.FileId) ? v[0] : null;
            }
            f.FullHash = f.FullHash ?? Take('F');
            f.Print = f.Print ?? Take('M');
            if (f.Print != null && !f.Print.Contains(":")) f.Print = "M:" + f.Print;
            string s = Take('S'), q = s == null ? null : Take('Q');
            if (q != null) { f.Sample = s; f.Quick = q; }
            else if (f.Sample == null && (s = Take('L')) != null) f.Sample = f.Quick = Engine.Tag('L', s);
        }

        static string Key(FileEntry f, char kind) =>
            f.FileId == null || f.Changed == 0 && kind != 'L' && kind != 'M' && kind != 'F' ? null
                : $"{kind}|{(f.Changed == 0 && kind != 'L' ? "-" : f.FileId)}|{f.Size}|{f.Modified}|{f.Changed}|{f.Path.ToUpperInvariant()}|.";

        public string Get(FileEntry f, char kind)
        {
            var k = Key(f, kind);
            return k != null && _map.TryGetValue(k, out var h) ? h : null;
        }

        public void Put(FileEntry f, char kind, string hash)
        {
            var k = Key(f, kind);
            if (k == null) return;
            Add(k, hash);
            lock (_lock)
            {
                // Otwieranie pliku przy każdym wyniku wstrzymywałoby wszystkie dyski
                _pending.Append(hash).Append('\t').Append(k).Append('\n');
                if (Math.Abs(Environment.TickCount - _written) < 2000) return;
            }
            Flush();
        }

        /// <summary>Dopisuje zebrane wyniki na dysk.</summary>
        public void Flush()
        {
            lock (_lock)
            {
                _written = Environment.TickCount;
                if (_pending.Length == 0) return;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_file));
                    File.AppendAllText(_file, _pending.ToString(), new UTF8Encoding(false));
                    _pending.Clear();
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}

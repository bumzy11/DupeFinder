using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DupeFinder
{
    /// <summary>
    /// Lista duplikatów i zaznaczenia między uruchomieniami i wersjami programu.
    /// Format: wiersze z polami rozdzielonymi tabulatorem. Nowe wersje mogą tylko dopisywać pola na końcu wiersza
    /// i nowe rodzaje wierszy; nieznane są pomijane, więc plik czytają też starsze wersje.
    /// </summary>
    static class StateStore
    {
        const string Header = "DupeFinder-lista";

        static string InData(string name) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DupeFinder", name);

        /// <summary>Każda wersja ma osobny plik, żeby otwarte jeszcze okno starszej nie nadpisało go przy zamykaniu.</summary>
        public static string DefaultFile => InData("lista-" + typeof(StateStore).Assembly.GetName().Version.ToString(2) + ".txt");

        /// <summary>Skąd wczytać listę: własna albo, przy pierwszym uruchomieniu, ostatnio zapisana przez inną wersję.</summary>
        public static string SavedFile
        {
            get
            {
                var folder = Path.GetDirectoryName(DefaultFile);
                if (File.Exists(DefaultFile) || !Directory.Exists(folder)) return DefaultFile;
                return Directory.GetFiles(folder, "lista-*.txt").Where(f => f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() ?? DefaultFile;
            }
        }

        public static void Save(string file, IEnumerable<DupeGroup> groups)
        {
            var sb = new StringBuilder();
            sb.Append(Header).Append('\t').Append(DateTime.UtcNow.Ticks).Append('\n');
            foreach (var g in groups)
            {
                sb.Append("G\t").Append(g.Uncertain ? "1" : "0").Append('\n');
                foreach (var f in g.Files)
                    sb.Append("F\t").Append(string.Join("\t", f.Marked ? "1" : "0", f.Size, f.Modified, f.Changed, f.FileId, f.Sample, f.FullHash, f.Path, f.Print)).Append('\n');
            }
            sb.Append("KONIEC\n");
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            // Najpierw obok, potem podmiana: przerwany zapis nie zniszczy poprzedniej listy
            var temp = file + ".tmp";
            File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
            if (File.Exists(file)) File.Replace(temp, file, file + ".poprzednia");
            else File.Move(temp, file);
        }

        /// <summary>Zapisana lista albo null, gdy jej nie ma lub jest uszkodzona.</summary>
        public static List<DupeGroup> Load(string file, out DateTime saved)
        {
            saved = DateTime.MinValue;
            if (!File.Exists(file)) return null;
            var lines = File.ReadAllLines(file, Encoding.UTF8);
            var head = lines.Length > 0 ? lines[0].Split('\t') : new string[0];
            if (head.Length < 2 || head[0] != Header || !lines.Contains("KONIEC") || !long.TryParse(head[1], out var ticks)) return null;
            saved = new DateTime(ticks, DateTimeKind.Utc).ToLocalTime();

            string Text(string s) => s == "" ? null : s;
            var groups = new List<DupeGroup>();
            foreach (var line in lines.Skip(1))
            {
                var p = line.Split('\t');
                if (p[0] == "G" && p.Length >= 2) groups.Add(new DupeGroup { Uncertain = p[1] == "1", Files = new List<FileEntry>() });
                else if (p[0] == "F" && p.Length >= 9 && groups.Count > 0
                    && long.TryParse(p[2], out var size) && long.TryParse(p[3], out var modified) && long.TryParse(p[4], out var changed))
                    groups[groups.Count - 1].Files.Add(new FileEntry(p[8], size, modified)
                    { Marked = p[1] == "1", Changed = changed, FileId = Text(p[5]), Sample = Text(p[6]), FullHash = Text(p[7]), Print = p.Length > 9 ? Text(p[9]) : null });
            }
            return Clean(groups);
        }

        public const string UncertainText = "niepewne";

        static readonly Regex CsvLine = new Regex("^(\\d+);(tak)?;\"([^\"]+)\";(\\d+);([^;]*)(;.*)?$");

        /// <summary>Lista z „Zapisz listę CSV”, także ze starszych wersji. Hashe z CSV nie są brane, wyniki oddaje Engine.Remember.</summary>
        public static List<DupeGroup> LoadCsv(string file)
        {
            var groups = new Dictionary<int, DupeGroup>();
            foreach (var line in File.ReadAllLines(file, Encoding.UTF8))
            {
                var m = CsvLine.Match(line);
                if (!m.Success || !int.TryParse(m.Groups[1].Value, out int number) || !long.TryParse(m.Groups[4].Value, out long size) || size <= 0) continue;
                long modified = DateTime.TryParseExact(m.Groups[5].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                    && d.Year > 1601 ? d.ToFileTimeUtc() : 0;
                if (!groups.TryGetValue(number, out var g)) groups[number] = g = new DupeGroup { Files = new List<FileEntry>() };
                if (m.Groups[6].Value.EndsWith(";" + UncertainText)) g.Uncertain = true;
                g.Files.Add(new FileEntry(m.Groups[3].Value, size, modified) { Marked = m.Groups[2].Success });
            }
            return Clean(groups.OrderBy(g => g.Key).Select(g => g.Value).ToList());
        }

        static List<DupeGroup> Clean(List<DupeGroup> groups)
        {
            var result = groups.Where(g => g.Files.Count > 1).ToList();
            foreach (var g in result.Where(g => g.Files.All(f => f.Marked))) g.Files[0].Marked = false;   // jedna kopia zawsze zostaje
            return result;
        }

        /// <summary>Usuwa z listy pliki, których już nie ma. Pliki z odłączonych dysków zostają. Zwraca, ile ubyło.</summary>
        public static int DropMissing(List<DupeGroup> groups)
        {
            var gone = FindMissing(groups.SelectMany(g => g.Files).ToList());
            Remove(groups, gone);
            return gone.Count;
        }

        public static HashSet<FileEntry> FindMissing(List<FileEntry> files)
        {
            // Dyski równolegle, bo każdy budzi się osobno
            var found = files.GroupBy(f => f.Root).AsParallel().SelectMany(d => IsReady(d.Key) ? d.Where(f => Native.Missing(f.Path)).ToList() : new List<FileEntry>());
            return new HashSet<FileEntry>(found);
        }

        public static void Remove(List<DupeGroup> groups, HashSet<FileEntry> gone)
        {
            foreach (var g in groups) g.Files.RemoveAll(gone.Contains);
            groups.RemoveAll(g => g.Files.Count < 2);
            Clean(groups);
        }

        static bool IsReady(string root)
        {
            try { return !root.StartsWith(@"\\") && new DriveInfo(root).IsReady; }
            catch (ArgumentException) { return false; }
            catch (IOException) { return false; }
        }
    }
}

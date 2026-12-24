using System;
using System.Collections.Generic;
using System.Linq;

namespace DupeFinder
{
    /// <summary>Foldery, w których leżą kopie tych samych plików.</summary>
    sealed class FolderSet
    {
        public List<string> Folders;
        public List<DupeGroup> Groups = new List<DupeGroup>();
        public int Copies => Groups.Sum(g => g.Files.Count - 1);
        public long Wasted => Groups.Sum(g => g.Wasted);
        public int Marked => Groups.Sum(g => g.Files.Count(f => f.Marked));

        // Bez plików, których daty nie znamy
        IEnumerable<FileEntry> Dated => Groups.SelectMany(g => g.Files).Where(f => f.Modified > 0);
        public DateTime Oldest => Dated.Select(f => f.ModifiedLocal).DefaultIfEmpty(DateTime.MinValue).Min();
        public DateTime Newest => Dated.Select(f => f.ModifiedLocal).DefaultIfEmpty(DateTime.MinValue).Max();

        /// <summary>„2023-05-01” albo „2023-05-01 do 2023-05-03”.</summary>
        public string Dates
        {
            get
            {
                string from = Oldest.ToString("yyyy-MM-dd"), to = Newest.ToString("yyyy-MM-dd");
                return Newest == DateTime.MinValue ? "" : from == to ? from : from + " do " + to;
            }
        }

        public string Key => string.Join("|", Folders).ToUpperInvariant();

        public string Name
        {
            get
            {
                var names = Folders.Select(f => f.Substring(f.LastIndexOf('\\') + 1)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                return string.Join(" / ", names.Take(3)) + (names.Count > 3 ? " ..." : "");
            }
        }

        /// <summary>
        /// Łączy grupy leżące w tych samych folderach. Zestaw, który mieści się w większym, dołącza do niego,
        /// ale zestawy tylko częściowo wspólne zostają osobno, bo inaczej pół dysku trafiłoby do jednego.
        /// Kopie z jednego folderu też zostają osobno: ich okno pokazuje ten folder dwa razy, z kopiami po drugiej stronie.
        /// </summary>
        public static List<FolderSet> Build(List<DupeGroup> groups)
        {
            var sets = new Dictionary<string, FolderSet>();
            foreach (var g in groups.Where(g => g.Files.Any(f => !f.Protected)))   // gdy wszystko jest pod „Nie ruszaj”, nie ma czego porównywać
            {
                var folders = g.Files.Select(f => f.Folder).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
                var key = string.Join("|", folders).ToUpperInvariant();
                if (!sets.TryGetValue(key, out var set)) sets[key] = set = new FolderSet { Folders = folders };
                set.Groups.Add(g);
            }
            var byFolder = new Dictionary<string, List<FolderSet>>(StringComparer.OrdinalIgnoreCase);
            var result = new List<FolderSet>();
            foreach (var s in sets.Values.OrderByDescending(s => s.Folders.Count).ThenByDescending(s => s.Groups.Count))
            {
                FolderSet larger = null;
                if (s.Folders.Count > 1 && byFolder.TryGetValue(s.Folders[0], out var near))
                    larger = near.Where(o => s.Folders.All(f => o.Folders.Contains(f, StringComparer.OrdinalIgnoreCase))).OrderByDescending(o => o.Groups.Count).FirstOrDefault();
                if (larger != null) { larger.Groups.AddRange(s.Groups); continue; }
                result.Add(s);
                foreach (var f in s.Folders)
                {
                    if (!byFolder.TryGetValue(f, out var list)) byFolder[f] = list = new List<FolderSet>();
                    list.Add(s);
                }
            }
            return result.OrderByDescending(s => s.Wasted).ToList();
        }

        /// <summary>Folder keep zostaje: zaznacza jego kopie w pozostałych folderach zestawu, resztę zaznaczeń w nich zdejmuje.</summary>
        public static void Keep(IEnumerable<DupeGroup> groups, List<string> folders, string keep)
        {
            var set = new HashSet<string>(folders, StringComparer.OrdinalIgnoreCase);
            foreach (var g in groups)
            {
                foreach (var f in g.Files.Where(f => set.Contains(f.Folder))) f.Marked = false;
                if (g.Uncertain) continue;
                var stays = g.Files.Where(f => string.Equals(f.Folder, keep, StringComparison.OrdinalIgnoreCase) && f.Problem == null).ToList();
                foreach (var f in g.Files.Where(f => set.Contains(f.Folder) && !f.Protected && !string.Equals(f.Folder, keep, StringComparison.OrdinalIgnoreCase)))
                    f.Marked = stays.Any(k => Engine.Compare(f, k) != Likeness.Different);
            }
        }
    }
}

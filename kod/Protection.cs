using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace DupeFinder
{
    /// <summary>
    /// Pliki i całe foldery, których program nie może usunąć. Zapisane osobno od listy duplikatów,
    /// więc działają też po nowym szukaniu i w następnych wersjach.
    /// </summary>
    sealed class Protection
    {
        public static string DefaultFile => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DupeFinder", "chronione-v1.txt");

        const string Header = "DupeFinder-chronione";
        readonly string _file;
        HashSet<string> _files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> _folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // z \ na końcu

        public Protection(string file) { _file = file; }

        /// <summary>Czyta zapis z dysku. Rzuca wyjątek, gdy plik istnieje, ale nie da się go odczytać w całości.</summary>
        public void Load()
        {
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(_file))
            {
                var lines = File.ReadAllLines(_file, Encoding.UTF8);
                if (lines.Length < 2 || lines[0] != Header || lines[lines.Length - 1] != "KONIEC")
                    throw new IOException("Lista chronionych plików jest uszkodzona: " + _file);
                foreach (var line in lines)
                {
                    if (line.StartsWith("P\t")) files.Add(line.Substring(2));
                    else if (line.StartsWith("D\t")) folders.Add(line.Substring(2));
                }
            }
            _files = files;
            _folders = folders;
        }

        void Save()
        {
            var text = new StringBuilder(Header + "\n");
            foreach (var f in _folders) text.Append("D\t").Append(f).Append('\n');
            foreach (var f in _files) text.Append("P\t").Append(f).Append('\n');
            text.Append("KONIEC\n");
            Directory.CreateDirectory(Path.GetDirectoryName(_file));
            var temp = _file + ".tmp";
            File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));
            if (File.Exists(_file)) File.Replace(temp, _file, _file + ".poprzednia");
            else File.Move(temp, _file);
        }

        /// <summary>Chroniony folder, w którym leży plik, albo null.</summary>
        public string FolderOf(string path) => _folders.FirstOrDefault(d => path.StartsWith(d, StringComparison.OrdinalIgnoreCase));

        public bool Covers(string path) => _files.Contains(path) || FolderOf(path) != null;

        public void SetFiles(IEnumerable<string> paths, bool on)
        {
            foreach (var p in paths) if (on) _files.Add(p); else _files.Remove(p);
            Save();
        }

        public void SetFolder(string folder, bool on)
        {
            if (on) _folders.Add(folder); else _folders.Remove(folder);
            Save();
        }
    }
}

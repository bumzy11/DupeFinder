using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace DupeFinder
{
    /// <summary>
    /// Miniatury zapamiętane na dysku systemowym. Raz zrobiona pokazuje się od razu, także po ponownym uruchomieniu
    /// i bez budzenia dysku z filmem. Plik tylko rośnie: nagłówek, potem wpisy (skrót 16 bajtów, szerokość, długość, JPEG).
    /// </summary>
    static class ThumbStore
    {
        const long Limit = 500L * 1024 * 1024;
        static readonly byte[] Header = Encoding.ASCII.GetBytes("DFmini01");

        struct Place { public long At; public int Length, Side; }

        static readonly object Lock = new object();
        static readonly Dictionary<Guid, Place> Index = new Dictionary<Guid, Place>();
        static FileStream _file;
        static bool _writable, _opened;

        // Miniatury są zamawiane po ścieżce, a klucz obejmuje też rozmiar i datę
        static Dictionary<string, FileEntry> _known = new Dictionary<string, FileEntry>();
        static readonly ConcurrentDictionary<string, bool> Ssd = new ConcurrentDictionary<string, bool>();
        static readonly ConcurrentDictionary<string, string> Disks = new ConcurrentDictionary<string, string>();

        static string DefaultFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DupeFinder", "miniatury-v1.dat");

        /// <summary>Pliki z listy. Rodzaje dysków sprawdza w tle, bo uśpiony dysk odpowiada po kilku sekundach.</summary>
        public static void Know(IEnumerable<DupeGroup> groups)
        {
            var known = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in groups.SelectMany(g => g.Files)) known[f.Path] = f;
            _known = known;
            var roots = known.Values.Select(f => f.Root).Distinct().Where(r => !Disks.ContainsKey(Letter(r))).ToList();
            Task.Run(() =>
            {
                foreach (var r in roots) { Ssd[Letter(r)] = Native.IsSsd(r); Disks[Letter(r)] = Native.DiskKey(r); }
                lock (Lock) Open();
            });
        }

        static string Letter(string path) => path.Substring(0, Math.Min(2, path.Length)).ToUpperInvariant();

        public static bool OnSsd(string path) => Ssd.TryGetValue(Letter(path), out var ssd) && ssd;

        /// <summary>Fizyczny dysk, a dopóki nieznany, litera.</summary>
        public static string Disk(string path) => Disks.TryGetValue(Letter(path), out var d) ? d : Letter(path);

        static bool Key(string path, out Guid key)
        {
            key = default;
            if (!_known.TryGetValue(path, out var f)) return false;
            using (var md5 = new MD5Cng())
                key = new Guid(md5.ComputeHash(Encoding.UTF8.GetBytes(f.Path.ToUpperInvariant() + "|" + f.Size + "|" + f.Modified)));
            return true;
        }

        static void Open()
        {
            if (_opened) return;
            _opened = true;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(DefaultFile));
                // Dopisuje tylko pierwsze otwarte okno programu, następne czytają
                try { _file = new FileStream(DefaultFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read); _writable = true; }
                catch (IOException) { _file = new FileStream(DefaultFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); }
                if (_writable && (_file.Length > Limit || !Read())) { Index.Clear(); _file.SetLength(0); _file.Write(Header, 0, Header.Length); _file.Flush(); }
                else if (!_writable) Read();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _file = null; _writable = false; }
        }

        /// <summary>Spis wpisów. Ucięty koniec, po nagłym wyłączeniu, odcina. False, gdy to nie nasz plik.</summary>
        static bool Read()
        {
            var r = new BinaryReader(_file);
            _file.Position = 0;
            if (_file.Length < Header.Length || !r.ReadBytes(Header.Length).SequenceEqual(Header)) return false;
            long end = _file.Length, at = Header.Length;
            while (at + 24 <= end)
            {
                _file.Position = at;
                var key = new Guid(r.ReadBytes(16));
                int side = r.ReadInt32(), length = r.ReadInt32();
                if (side <= 0 || length <= 0 || length > 1 << 20 || at + 24 + length > end) break;
                Index[key] = new Place { At = at + 24, Length = length, Side = side };
                at += 24 + length;
            }
            if (_writable && at < end) _file.SetLength(at);
            return true;
        }

        public static bool Has(string path) { lock (Lock) return _opened && Key(path, out var key) && Index.ContainsKey(key); }

        /// <summary>Zapamiętana miniatura albo null. side: najmniejszy dłuższy bok, jaki wystarczy.</summary>
        public static Bitmap Get(string path, int side = 0)
        {
            byte[] data;
            lock (Lock)
            {
                Open();
                if (_file == null || !Key(path, out var key) || !Index.TryGetValue(key, out var p) || p.Side < side) return null;
                data = new byte[p.Length];
                try
                {
                    _file.Position = p.At;
                    for (int n = 0, k; n < data.Length; n += k) if ((k = _file.Read(data, n, data.Length - n)) == 0) return null;
                }
                catch (IOException) { return null; }
            }
            try { using (var s = new MemoryStream(data)) using (var image = Image.FromStream(s)) return new Bitmap(image); }
            catch (ArgumentException) { return null; }
        }

        public static void Put(string path, Bitmap image)
        {
            int side = Math.Max(image.Width, image.Height);
            lock (Lock)
            {
                Open();
                if (!_writable || !Key(path, out var known) || Index.TryGetValue(known, out var old) && old.Side >= side) return;
            }
            byte[] data;
            using (var s = new MemoryStream())
            using (var options = new EncoderParameters(1))
            {
                options.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 82L);
                image.Save(s, Jpeg, options);
                data = s.ToArray();
            }
            lock (Lock)
            {
                if (!Key(path, out var key)) return;
                try
                {
                    long at = _file.Length;
                    var entry = key.ToByteArray().Concat(BitConverter.GetBytes(side)).Concat(BitConverter.GetBytes(data.Length)).Concat(data).ToArray();
                    _file.Position = at;
                    _file.Write(entry, 0, entry.Length);
                    _file.Flush();
                    Index[key] = new Place { At = at + 24, Length = data.Length, Side = side };
                }
                catch (IOException) { _writable = false; }   // np. pełny dysk; reszta działa bez zapisu
            }
        }

        static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
    }
}

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;

namespace DupeFinder
{
    /// <summary>
    /// Obraz, który kamera zapisała w samym filmie MP4 lub MOV (np. DJI, Panasonic, GoPro). Wystarczy przeczytać
    /// kilka nagłówków i jeden JPEG, bez dekodowania filmu.
    /// </summary>
    static class Embedded
    {
        const int MaxData = 8 * 1024 * 1024;

        sealed class Tally { public int Tried, Found; }
        static readonly Dictionary<string, Tally> Folders = new Dictionary<string, Tally>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Największy obraz z filmu albo null. side: najmniejszy dłuższy bok, jaki wystarczy.</summary>
        public static Bitmap Find(string path, int side)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".mp4" && ext != ".mov" && ext != ".lrf" && ext != ".m4v") return null;
            Tally t;
            lock (Folders)
            {
                var folder = Path.GetDirectoryName(path);
                if (!Folders.TryGetValue(folder, out t)) Folders[folder] = t = new Tally();
                // Filmy z jednego folderu są zwykle z jednej kamery, więc po kilku pudłach nie szukamy dalej
                if (t.Tried >= 4 && t.Found == 0) return null;
                t.Tried++;
            }
            try
            {
                using (var s = Native.Open(path, out var info, random: true))
                {
                    var best = Largest(s, info.Size);
                    if (best == null) return null;
                    lock (Folders) t.Found++;
                    if (Math.Max(best.Width, best.Height) >= side) return best;
                    best.Dispose();
                }
            }
            catch (IOException) { }
            return null;
        }

        static Bitmap Largest(Stream s, long size)
        {
            Bitmap best = null;
            foreach (var moov in Boxes(s, 0, size, 64))
            {
                if (moov.Type != "moov") continue;
                foreach (var b in Boxes(s, moov.At, moov.At + moov.Length, 64))
                {
                    if (b.Type != "udta" && b.Type != "meta" || b.Length > MaxData) continue;
                    var data = new byte[b.Length];
                    s.Position = b.At;
                    for (int n = 0, k; n < data.Length; n += k) if ((k = s.Read(data, n, data.Length - n)) == 0) return best;
                    int tries = 0;
                    for (int i = 0; i + 2048 < data.Length && tries < 8; i++)
                    {
                        if (data[i] != 0xFF || data[i + 1] != 0xD8 || data[i + 2] != 0xFF) continue;
                        tries++;
                        try
                        {
                            using (var m = new MemoryStream(data, i, data.Length - i))
                            using (var image = Image.FromStream(m))
                                if (best == null || image.Width > best.Width) { var old = best; best = new Bitmap(image); old?.Dispose(); }
                        }
                        catch (Exception ex) when (ex is ArgumentException || ex is OutOfMemoryException || ex is System.Runtime.InteropServices.ExternalException) { }
                    }
                }
                break;
            }
            return best;
        }

        struct Box { public string Type; public long At, Length; }   // sama zawartość, bez nagłówka

        static IEnumerable<Box> Boxes(Stream s, long at, long end, int max)
        {
            var h = new byte[16];
            for (int i = 0; i < max && at + 16 <= end; i++)
            {
                s.Position = at;
                for (int n = 0, k; n < 16; n += k) if ((k = s.Read(h, n, 16 - n)) == 0) yield break;
                long length = Big(h, 0);
                int head = 8;
                if (length == 1) { length = Big(h, 8) << 32 | Big(h, 12); head = 16; }
                else if (length == 0) length = end - at;
                if (length < head || length > end - at) yield break;
                yield return new Box { Type = Encoding.ASCII.GetString(h, 4, 4), At = at + head, Length = length - head };
                at += length;
            }
        }

        static long Big(byte[] b, int i) => (long)b[i] << 24 | (long)b[i + 1] << 16 | (long)b[i + 2] << 8 | b[i + 3];
    }
}

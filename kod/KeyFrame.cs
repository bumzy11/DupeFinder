using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace DupeFinder
{
    /// <summary>
    /// Pierwsza klatka filmu MP4 lub MOV wyjęta dwoma krótkimi odczytami: początek pliku i spis (moov).
    /// Mp4 to samodzielny film z tą jedną klatką, więc dekoder nie dotyka już dysku.
    /// </summary>
    sealed class KeyFrame
    {
        const int Head = 256 * 1024, Ahead = 1536 * 1024, MaxFrame = 24 * 1024 * 1024;

        public byte[] Mp4;
        public int Width, Height, Turn;   // Turn: o ile stopni obrócić w prawo przy pokazywaniu

        /// <summary>Null, gdy to nie jest zwykły MP4 lub MOV z H.264 albo HEVC.</summary>
        public static KeyFrame Read(string path)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".mp4" && ext != ".mov" && ext != ".lrf" && ext != ".m4v") return null;
            try
            {
                using (var s = Native.Open(path, out var info, random: true)) return Read(s, info.Size);
            }
            catch (IOException) { return null; }
            catch (ArgumentOutOfRangeException) { return null; }   // spis nie trzyma się kupy
        }

        internal static KeyFrame Read(Stream s, long size)
        {
            var d = new Disk(s, size);
            d.Load(0, Head);
            Box moov = default;
            bool media = false;
            foreach (var b in Boxes(d, 0, size))
            {
                if (b.Type == "moov") { moov = b; break; }
                // Klatka leży zwykle zaraz na początku danych: dociągnięcie jej teraz oszczędza powrót głowicy
                if (b.Type == "mdat" && !media) { media = true; d.Load(0, Ahead); }
            }
            if (moov.Type == null) return null;
            d.Load(moov.At, (int)Math.Min(moov.Length, 512 * 1024));
            foreach (var trak in Boxes(d, moov.At, moov.End).Where(b => b.Type == "trak"))
            {
                Box mdia = Child(d, trak, "mdia"), hdlr = Child(d, mdia, "hdlr");
                if (hdlr.Type == null || d.Text(hdlr.At + 8, 4) != "vide") continue;
                Box tkhd = Child(d, trak, "tkhd"), mdhd = Child(d, mdia, "mdhd"), stbl = Child(d, Child(d, mdia, "minf"), "stbl");
                Box stsd = Child(d, stbl, "stsd"), stsz = Child(d, stbl, "stsz"), stss = Child(d, stbl, "stss"), stco = Child(d, stbl, "stco"), co64 = Child(d, stbl, "co64");
                if (tkhd.Type == null || mdhd.Type == null || stsd.Type == null || stsz.Type == null || stco.Type == null && co64.Type == null) return null;
                var codec = d.Text(stsd.At + 12, 4);
                if (!new[] { "avc1", "avc3", "hvc1", "hev1" }.Contains(codec) || stsd.Length > 64 * 1024) continue;
                if (stss.Type != null && (d.Int(stss.At + 4) == 0 || d.Int(stss.At + 8) != 1)) return null;   // nie zaczyna się od pełnej klatki
                long frame = d.Int(stsz.At + 4);
                if (frame == 0) frame = d.Int(stsz.At + 8) > 0 ? d.Int(stsz.At + 12) : 0;
                bool any = d.Int((stco.Type != null ? stco : co64).At + 4) > 0;
                if (!any || frame <= 0 || frame > MaxFrame) return null;
                long at = stco.Type != null ? d.Int(stco.At + 8) : d.Int(co64.At + 8) << 32 | d.Int(co64.At + 12);
                if (at <= 0 || at + frame > size) return null;
                int matrix = d.Bytes(tkhd.At, 1)[0] == 1 ? 52 : 40;
                int a = (int)d.Int(tkhd.At + matrix), b = (int)d.Int(tkhd.At + matrix + 4);
                return new KeyFrame
                {
                    Width = (int)(d.Int(stsd.At + 40) >> 16), Height = (int)(d.Int(stsd.At + 40) & 0xFFFF),
                    Turn = a == 0 ? (b > 0 ? 90 : b < 0 ? 270 : 0) : a < 0 && b == 0 ? 180 : 0,
                    Mp4 = Build(d.Bytes(stsd.At, (int)stsd.Length), d.Bytes(at, (int)frame), codec)
                };
            }
            return null;
        }

        static byte[] Build(byte[] stsd, byte[] frame, string codec)
        {
            int width = stsd[40] << 8 | stsd[41], height = stsd[42] << 8 | stsd[43];
            byte[] unity = Join(I(0x10000), I(0), I(0), I(0), I(0x10000), I(0), I(0), I(0), I(0x40000000));
            byte[] Moov(int offset)
            {
                var stbl = B("stbl", B("stsd", stsd), B("stts", I(0), I(1), I(1), I(1000)), B("stss", I(0), I(1), I(1)), B("stsc", I(0), I(1), I(1), I(1), I(1)),
                    B("stsz", I(0), I(0), I(1), I(frame.Length)), B("stco", I(0), I(1), I(offset)));
                var minf = B("minf", B("vmhd", I(1), I(0), I(0)), B("dinf", B("dref", I(0), I(1), B("url ", I(1)))), stbl);
                var mdia = B("mdia", B("mdhd", I(0), I(0), I(0), I(1000), I(1000), I(0x55C40000)), B("hdlr", I(0), I(0), Encoding.ASCII.GetBytes("vide"), I(0), I(0), I(0), new byte[1]), minf);
                var trak = B("trak", B("tkhd", I(7), I(0), I(0), I(1), I(0), I(1000), I(0), I(0), I(0), I(0), unity, I(width << 16), I(height << 16)), mdia);
                return B("moov", B("mvhd", I(0), I(0), I(0), I(1000), I(1000), I(0x10000), I(0x1000000), I(0), I(0), unity, new byte[24], I(2)), trak);
            }
            var ftyp = B("ftyp", Encoding.ASCII.GetBytes("isom"), I(512), Encoding.ASCII.GetBytes("isomiso2mp41"));
            int start = ftyp.Length + Moov(0).Length + 8;
            return Join(ftyp, Moov(start), B("mdat", frame));
        }

        static byte[] I(int v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };

        static byte[] B(string type, params byte[][] parts) => Join(new[] { I(8 + parts.Sum(p => p.Length)), Encoding.ASCII.GetBytes(type) }.Concat(parts).ToArray());

        static byte[] Join(params byte[][] parts)
        {
            var all = new byte[parts.Sum(p => p.Length)];
            int at = 0;
            foreach (var p in parts) { Buffer.BlockCopy(p, 0, all, at, p.Length); at += p.Length; }
            return all;
        }

        struct Box { public string Type; public long At, Length; public long End => At + Length; }   // sama zawartość, bez nagłówka

        static Box Child(Disk d, Box parent, string type) => parent.Type == null ? default : Boxes(d, parent.At, parent.End).FirstOrDefault(b => b.Type == type);

        static IEnumerable<Box> Boxes(Disk d, long at, long end)
        {
            for (int i = 0; i < 64 && at + 8 <= end; i++)
            {
                long length = d.Int(at);
                int head = 8;
                if (length == 1) { length = d.Int(at + 8) << 32 | d.Int(at + 12); head = 16; }
                else if (length == 0) length = end - at;
                if (length < head || length > end - at) yield break;
                yield return new Box { Type = d.Text(at + 4, 4), At = at + head, Length = length - head };
                at += length;
            }
        }

        /// <summary>Raz przeczytane kawałki pliku zostają w pamięci.</summary>
        sealed class Disk
        {
            readonly Stream _s;
            readonly long _size;
            readonly List<KeyValuePair<long, byte[]>> _parts = new List<KeyValuePair<long, byte[]>>();

            public Disk(Stream s, long size) { _s = s; _size = size; }

            byte[] Have(long at, int count, out int from)
            {
                foreach (var p in _parts)
                    if (at >= p.Key && at + count <= p.Key + p.Value.Length) { from = (int)(at - p.Key); return p.Value; }
                from = 0;
                return null;
            }

            public void Load(long at, int count)
            {
                if (at < 0 || at >= _size) throw new ArgumentOutOfRangeException();
                count = (int)Math.Min(count, _size - at);
                if (Have(at, count, out _) != null) return;
                var b = new byte[count];
                int done = 0;
                // Początek tego kawałka może już być wczytany
                foreach (var p in _parts) if (p.Key == at && p.Value.Length < count) { Buffer.BlockCopy(p.Value, 0, b, 0, p.Value.Length); done = Math.Max(done, p.Value.Length); }
                _s.Position = at + done;
                for (int k; done < count; done += k) if ((k = _s.Read(b, done, count - done)) == 0) throw new IOException("Plik jest krótszy, niż powinien.");
                _parts.Insert(0, new KeyValuePair<long, byte[]>(at, b));
            }

            public byte[] Bytes(long at, int count)
            {
                if (at < 0 || count < 0 || at + count > _size) throw new ArgumentOutOfRangeException();
                var part = Have(at, count, out int from);
                if (part == null) { Load(at, Math.Max(count, 64 * 1024)); part = Have(at, count, out from); }
                var b = new byte[count];
                Buffer.BlockCopy(part, from, b, 0, count);
                return b;
            }

            public long Int(long at) { var b = Bytes(at, 4); return (long)b[0] << 24 | (long)b[1] << 16 | (long)b[2] << 8 | b[3]; }

            public string Text(long at, int count) => Encoding.ASCII.GetString(Bytes(at, count));
        }
    }
}

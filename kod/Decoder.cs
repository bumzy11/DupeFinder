using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DupeFinder
{
    /// <summary>Zamienia KeyFrame na obraz dekoderem wbudowanym w Windows (Media Foundation), w tym programie i w pamięci.</summary>
    static class Decoder
    {
        [DllImport("mfplat.dll")] static extern int MFStartup(int version, int flags);
        [DllImport("mfplat.dll")] static extern int MFCreateAttributes(out IMFAttributes a, int size);
        [DllImport("mfplat.dll")] static extern int MFCreateMediaType(out IMFAttributes type);
        [DllImport("mfplat.dll")] static extern int MFCreateMFByteStreamOnStream(IntPtr stream, [MarshalAs(UnmanagedType.IUnknown)] out object bytes);
        [DllImport("mfreadwrite.dll")] static extern int MFCreateSourceReaderFromByteStream([MarshalAs(UnmanagedType.IUnknown)] object bytes, IMFAttributes a, out IMFSourceReader reader);
        [DllImport("shlwapi.dll")] static extern IntPtr SHCreateMemStream(byte[] data, int size);

        static Guid ContentType = new Guid("fc358289-3cb6-460c-a424-b6681260375a"), 
            LowLatency = new Guid("9c27891a-ed7a-40e1-88e8-b22727a024ee"), Major = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"),
            Subtype = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5"), FrameSize = new Guid("1652c33d-d6b2-4012-b834-72030849a37d"),
            Stride = new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6"), Video = new Guid("73646976-0000-0010-8000-00aa00389b71"),
            Aperture = new Guid("d7388766-18fe-48c6-a177-ee894867c8c4"), Nv12 = new Guid("3231564e-0000-0010-8000-00aa00389b71"),
            P010 = new Guid("30313050-0000-0010-8000-00aa00389b71");

        const int FirstVideo = unchecked((int)0xFFFFFFFC), EndOfStream = 2, Failed = 1;
        static readonly Lazy<bool> Started = new Lazy<bool>(() => { try { return MFStartup(0x20070, 1) >= 0; } catch (DllNotFoundException) { return false; } catch (EntryPointNotFoundException) { return false; } });

        internal static string LastError;   // do pomiarów

        /// <summary>Obraz o dłuższym boku side albo null, gdy Windows nie ma dekodera do tego filmu.</summary>
        public static Bitmap Decode(KeyFrame f, int side)
        {
            if (f == null || f.Width < 16 || f.Height < 16 || !Started.Value) return null;
            var stream = SHCreateMemStream(f.Mp4, f.Mp4.Length);
            try { return First(stream, side, f.Turn); }
            finally { if (stream != IntPtr.Zero) Marshal.Release(stream); }
        }

        /// <summary>Pierwsza klatka filmu ze strumienia, prosto z dekodera (NV12 albo 10-bitowe P010), zmniejszona już tutaj.</summary>
        internal static Bitmap First(IntPtr stream, int side, int turn)
        {
            object bytes = null;
            IMFAttributes options = null, type = null, actual = null;
            IMFSourceReader reader = null;
            IMFSample sample = null;
            IMFMediaBuffer buffer = null;
            try
            {
                Check(MFCreateMFByteStreamOnStream(stream, out bytes), "strumień");
                ((IMFAttributes)bytes).SetString(ref ContentType, "video/mp4");
                Check(MFCreateAttributes(out options, 1), "opcje");
                options.SetUINT32(ref LowLatency, 1);
                Check(MFCreateSourceReaderFromByteStream(bytes, options, out reader), "czytnik");
                Check(MFCreateMediaType(out type), "format");
                type.SetGUID(ref Major, ref Video);
                type.SetGUID(ref Subtype, ref Nv12);
                bool deep = reader.SetCurrentMediaType(FirstVideo, IntPtr.Zero, type) < 0;
                if (deep)
                {
                    type.SetGUID(ref Subtype, ref P010);
                    Check(reader.SetCurrentMediaType(FirstVideo, IntPtr.Zero, type), "dekoder");
                }
                for (int i = 0; i < 20 && sample == null; i++)
                {
                    Check(reader.ReadSample(FirstVideo, 0, out _, out int flags, out _, out sample), "klatka");
                    if (sample == null && (flags & (EndOfStream | Failed)) != 0) { LastError = "brak klatki"; return null; }
                }
                if (sample == null) return null;
                // Dopiero teraz znany jest prawdziwy rozmiar, na przykład 1920 na 1088
                Check(reader.GetCurrentMediaType(FirstVideo, out actual), "wynik");
                Check(actual.GetUINT64(ref FrameSize, out long size), "rozmiar");
                int w = (int)(size >> 32), h = (int)size;
                Check(sample.ConvertToContiguousBuffer(out buffer), "bufor");
                Check(buffer.Lock(out var data, out _, out int length), "bufor");
                try
                {
                    int row = actual.GetUINT32(ref Stride, out int given) >= 0 && given > 0 ? given : w * (deep ? 2 : 1);
                    if (w < 16 || h < 16 || row < w * (deep ? 2 : 1) || (long)row * h * 3 / 2 > length) { LastError = "rozmiar bufora"; return null; }
                    var all = new byte[row * h * 3 / 2];
                    Marshal.Copy(data, all, 0, all.Length);
                    int shownW = w, shownH = h;
                    if (actual.GetBlob(ref Aperture, out var area) && area.W > 0 && area.H > 0 && area.W <= w && area.H <= h) { shownW = area.W; shownH = area.H; }
                    var image = Shrink(all, row, h, shownW, shownH, deep, side);
                    if (turn != 0) image.RotateFlip(turn == 90 ? RotateFlipType.Rotate90FlipNone : turn == 180 ? RotateFlipType.Rotate180FlipNone : RotateFlipType.Rotate270FlipNone);
                    return image;
                }
                finally { buffer.Unlock(); }
            }
            catch (COMException ex) { LastError = ex.Message; return null; }
            catch (InvalidCastException ex) { LastError = ex.Message; return null; }
            finally
            {
                foreach (var o in new object[] { buffer, sample, actual, type, reader, options, bytes }) if (o != null) Marshal.ReleaseComObject(o);
            }
        }

        /// <summary>Jasność rows wierszy, pod nią kolory co drugi punkt. Każdy punkt wyniku to średnia z kilku punktów filmu.</summary>
        internal static unsafe Bitmap Shrink(byte[] all, int row, int rows, int w, int h, bool deep, int side)
        {
            double k = Math.Min(1, (double)side / Math.Max(w, h));
            int tw = Math.Max(1, (int)(w * k)), th = Math.Max(1, (int)(h * k)), unit = deep ? 2 : 1, high = deep ? 1 : 0;   // P010: starszy bajt jest drugi
            const int Taps = 4;
            var image = new Bitmap(tw, th, PixelFormat.Format32bppRgb);
            var bits = image.LockBits(new Rectangle(0, 0, tw, th), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            for (int y = 0; y < th; y++)
            {
                var o = (byte*)bits.Scan0 + bits.Stride * y;
                for (int x = 0; x < tw; x++, o += 4)
                {
                    int light = 0;
                    for (int j = 0; j < Taps; j++)
                    {
                        int line = row * (int)((y * Taps + j) * (long)h / (th * Taps));
                        for (int i = 0; i < Taps; i++) light += all[line + (int)((x * Taps + i) * (long)w / (tw * Taps)) * unit + high];
                    }
                    int at = row * (rows + (int)((2 * y + 1) * (long)h / (th * 2)) / 2) + (int)((2 * x + 1) * (long)w / (tw * 2)) / 2 * 2 * unit;
                    double l = 1.164 * (light / (double)(Taps * Taps) - 16), u = all[at + high] - 128, v = all[at + unit + high] - 128;
                    o[0] = Byte(l + 2.112 * u);
                    o[1] = Byte(l - 0.213 * u - 0.533 * v);
                    o[2] = Byte(l + 1.793 * v);
                }
            }
            image.UnlockBits(bits);
            return image;
        }

        static byte Byte(double v) => v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)v;

        /// <summary>Widoczna część klatki (MFVideoArea).</summary>
        struct Area { public int X, Y, W, H; }

        static bool GetBlob(this IMFAttributes a, ref Guid key, out Area area)
        {
            var b = new int[4];
            area = default;
            if (a.GetBlob(ref key, b, 16, out int size) < 0 || size != 16) return false;
            area = new Area { X = b[0], Y = b[1], W = b[2], H = b[3] };
            return true;
        }

        static void Check(int hr, string what) { if (hr < 0) throw new COMException(what + " 0x" + hr.ToString("X8"), hr); }

        // Nieużywane metody trzymają tylko miejsce w tablicy funkcji

        [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFAttributes
        {
            void GetItem(); void GetItemType(); void CompareItem(); void Compare();
            [PreserveSig] int GetUINT32(ref Guid key, out int value);
            [PreserveSig] int GetUINT64(ref Guid key, out long value);
            void GetDouble(); void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize();
            [PreserveSig] int GetBlob(ref Guid key, [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 4)] int[] data, int max, out int size);
            void GetAllocatedBlob(); void GetUnknown();
            void SetItem(); void DeleteItem(); void DeleteAllItems();
            void SetUINT32(ref Guid key, int value);
            void SetUINT64(ref Guid key, long value);
            void SetDouble();
            void SetGUID(ref Guid key, ref Guid value);
            void SetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
        }

        [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFSourceReader
        {
            void GetStreamSelection(); void SetStreamSelection(); void GetNativeMediaType();
            [PreserveSig] int GetCurrentMediaType(int stream, out IMFAttributes type);
            [PreserveSig] int SetCurrentMediaType(int stream, IntPtr reserved, IMFAttributes type);
            void SetCurrentPosition();
            [PreserveSig] int ReadSample(int stream, int control, out int actual, out int flags, out long time, out IMFSample sample);
        }

        [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFSample
        {
            void A0(); void A1(); void A2(); void A3(); void A4(); void A5(); void A6(); void A7(); void A8(); void A9();
            void B0(); void B1(); void B2(); void B3(); void B4(); void B5(); void B6(); void B7(); void B8(); void B9();
            void C0(); void C1(); void C2(); void C3(); void C4(); void C5(); void C6(); void C7(); void C8(); void C9();
            void GetSampleFlags(); void SetSampleFlags(); void GetSampleTime(); void SetSampleTime(); void GetSampleDuration(); void SetSampleDuration(); void GetBufferCount(); void GetBufferByIndex();
            [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
        }

        [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFMediaBuffer
        {
            [PreserveSig] int Lock(out IntPtr data, out int max, out int length);
            [PreserveSig] int Unlock();
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DupeFinder
{
    public sealed class EverythingException : Exception
    {
        public EverythingException(string message) : base(message) { }
    }

    /// <summary>
    /// Czyta indeks działającego programu Everything przez jego oficjalne IPC (WM_COPYDATA, QUERY2).
    /// Obiekt musi być używany tylko w wątku, który go utworzył.
    /// </summary>
    public sealed class EverythingClient : NativeWindow, IDisposable
    {
        const int WM_USER = 0x400, WM_COPYDATA = 0x4A;
        const int IPC_IS_DB_LOADED = 401, IPC_IS_FILE_INFO_INDEXED = 411;
        const int COPYDATA_QUERY2W = 18;
        const int REPLY_ID = 0x4455;
        const uint REQ_FULL_PATH = 0x4, REQ_SIZE = 0x10, REQ_DATE_MODIFIED = 0x40;
        const uint SORT_SIZE_DESC = 6;
        const uint ITEM_FOLDER = 1, ITEM_DRIVE = 2;
        const uint SMTO_ABORTIFHUNG = 2;
        const int PageSize = 50000;

        // Nazwane instancje (np. domyślna w 1.5 alfa) dopisują do klasy "_(nazwa)"
        const string WindowClass = "EVERYTHING_TASKBAR_NOTIFICATION";

        [StructLayout(LayoutKind.Sequential)]
        struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindow(string cls, string title);
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumProc proc, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr h, StringBuilder name, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SendMessageTimeoutW")]
        static extern IntPtr SendCopyData(IntPtr h, int msg, IntPtr w, ref COPYDATASTRUCT l, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool ChangeWindowMessageFilterEx(IntPtr h, uint msg, uint action, IntPtr info);

        byte[] _reply;

        public EverythingClient()
        {
            CreateHandle(new CreateParams { Caption = "DupeFinderIpc" });
            // Everything może działać z innymi uprawnieniami niż my
            ChangeWindowMessageFilterEx(Handle, WM_COPYDATA, 1, IntPtr.Zero);
        }

        static IntPtr FindServer()
        {
            var found = FindWindow(WindowClass, null);
            if (found != IntPtr.Zero) return found;
            EnumWindows((h, l) =>
            {
                var name = new StringBuilder(256);
                GetClassName(h, name, name.Capacity);
                if (!name.ToString().StartsWith(WindowClass + "_(", StringComparison.Ordinal)) return true;
                found = h;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        public static bool IsRunning => FindServer() != IntPtr.Zero;

        public static bool IsLoaded
        {
            get
            {
                var h = FindServer();
                return h != IntPtr.Zero
                    && SendMessageTimeout(h, WM_USER, (IntPtr)IPC_IS_DB_LOADED, IntPtr.Zero, SMTO_ABORTIFHUNG, 5000, out var r) != IntPtr.Zero
                    && r != IntPtr.Zero;
            }
        }

        public static string FindExecutable()
        {
            foreach (var root in new[] {
                Environment.GetEnvironmentVariable("ProgramW6432"),
                Environment.GetEnvironmentVariable("ProgramFiles"),
                Environment.GetEnvironmentVariable("ProgramFiles(x86)") })
            {
                if (string.IsNullOrEmpty(root)) continue;
                foreach (var name in new[] { @"Everything\Everything.exe", @"Everything\Everything64.exe", @"Everything 1.5a\Everything64.exe" })
                {
                    var p = Path.Combine(root, name);
                    if (File.Exists(p)) return p;
                }
            }
            return null;
        }

        /// <summary>Uruchamia Everything w zasobniku i czeka na wczytanie bazy.</summary>
        public static void EnsureReady(CancellationToken ct)
        {
            if (!IsRunning)
            {
                var exe = FindExecutable();
                if (exe == null)
                    throw new EverythingException("Program Everything nie jest uruchomiony. Włącz go i spróbuj ponownie.");
                Process.Start(new ProcessStartInfo(exe, "-startup") { UseShellExecute = true });
            }
            var sw = Stopwatch.StartNew();
            while (!IsLoaded)
            {
                ct.ThrowIfCancellationRequested();
                if (SendMessageTimeout(FindServer(), WM_USER, (IntPtr)IPC_IS_DB_LOADED, IntPtr.Zero, SMTO_ABORTIFHUNG, 5000, out _) == IntPtr.Zero
                    && Marshal.GetLastWin32Error() == 5)
                    throw new EverythingException("Everything działa jako administrator. Uruchom DupeFinder też jako administrator.");
                if (sw.Elapsed.TotalSeconds > 90)
                    throw new EverythingException("Everything nie wczytał swojej bazy. Sprawdź, czy sam wyszukuje pliki, i spróbuj ponownie.");
                Thread.Sleep(200);
            }
            // Bez rozmiarów w bazie Everything sam czytałby je z dysków
            if (SendMessageTimeout(FindServer(), WM_USER, (IntPtr)IPC_IS_FILE_INFO_INDEXED, (IntPtr)1, SMTO_ABORTIFHUNG, 5000, out var sizes) != IntPtr.Zero
                && sizes == IntPtr.Zero)
                throw new EverythingException("Everything nie ma w bazie rozmiarów plików. Włącz w nim: Opcje > Indeksy > Indeksuj rozmiar pliku.");
        }

        /// <summary>Liczba wyników zapytania, bez pobierania ich.</summary>
        public long Count(string search, CancellationToken ct)
        {
            return BitConverter.ToUInt32(Query(search, 0, 1, ct), 0);
        }

        /// <summary>Wszystkie pliki pasujące do zapytania.</summary>
        public List<FileEntry> Search(string search, Action<int, long> progress, CancellationToken ct)
        {
            var result = new List<FileEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (uint offset = 0; ;)
            {
                var data = Query(search, offset, PageSize, ct);
                long total = BitConverter.ToUInt32(data, 0);
                uint got = BitConverter.ToUInt32(data, 4);
                Parse(data, result, seen);
                progress?.Invoke(result.Count, total);
                if (got == 0 || offset + got >= total) return result;
                offset += got - Math.Min(1000, got / 2);   // zakładka: usunięcia między stronami przesuwają wyniki
            }
        }

        byte[] Query(string search, uint offset, uint max, CancellationToken ct)
        {
            var server = FindServer();
            if (server == IntPtr.Zero) throw new EverythingException("Everything został zamknięty w trakcie szukania.");

            var text = Encoding.Unicode.GetBytes(search + "\0");
            var buf = new byte[28 + text.Length];
            void Put(int index, uint v) => BitConverter.GetBytes(v).CopyTo(buf, index * 4);
            Put(0, (uint)Handle.ToInt64());
            Put(1, REPLY_ID);
            Put(2, 0);
            Put(3, offset);
            Put(4, max);
            Put(5, REQ_FULL_PATH | REQ_SIZE | REQ_DATE_MODIFIED);
            Put(6, SORT_SIZE_DESC);
            text.CopyTo(buf, 28);

            _reply = null;
            var pin = GCHandle.Alloc(buf, GCHandleType.Pinned);
            try
            {
                var cds = new COPYDATASTRUCT { dwData = (IntPtr)COPYDATA_QUERY2W, cbData = buf.Length, lpData = pin.AddrOfPinnedObject() };
                if (SendCopyData(server, WM_COPYDATA, Handle, ref cds, SMTO_ABORTIFHUNG, 30000, out var ok) == IntPtr.Zero || ok == IntPtr.Zero)
                    throw new EverythingException("Everything odrzucił zapytanie. Potrzebna jest wersja 1.4.1 lub nowsza.");
            }
            finally { pin.Free(); }

            var sw = Stopwatch.StartNew();
            while (_reply == null)
            {
                ct.ThrowIfCancellationRequested();
                if (sw.Elapsed.TotalMinutes > 3) throw new EverythingException("Everything nie odpowiedział na zapytanie.");
                Application.DoEvents();
                if (_reply == null) Thread.Sleep(2);
            }
            var r = _reply;
            _reply = null;
            if (r.Length < 20) throw new EverythingException("Everything zwrócił niepoprawną odpowiedź.");
            return r;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_COPYDATA)
            {
                var cds = (COPYDATASTRUCT)Marshal.PtrToStructure(m.LParam, typeof(COPYDATASTRUCT));
                if (cds.dwData.ToInt64() == REPLY_ID)
                {
                    var b = new byte[cds.cbData];
                    if (b.Length > 0) Marshal.Copy(cds.lpData, b, 0, b.Length);
                    _reply = b;
                    m.Result = (IntPtr)1;
                    return;
                }
            }
            base.WndProc(ref m);
        }

        static void Parse(byte[] d, List<FileEntry> result, HashSet<string> seen)
        {
            uint count = BitConverter.ToUInt32(d, 4), flags = BitConverter.ToUInt32(d, 12);
            if ((flags & (REQ_FULL_PATH | REQ_SIZE)) != (REQ_FULL_PATH | REQ_SIZE))
                throw new EverythingException("Everything nie podał rozmiarów plików. Włącz w nim: Opcje > Indeksy > Indeksuj rozmiar pliku.");
            for (int i = 0; i < count; i++)
            {
                int head = 20 + i * 8;
                if ((BitConverter.ToUInt32(d, head) & (ITEM_FOLDER | ITEM_DRIVE)) != 0) continue;
                int p = (int)BitConverter.ToUInt32(d, head + 4);
                int len = (int)BitConverter.ToUInt32(d, p) * 2;
                var path = Encoding.Unicode.GetString(d, p + 4, len);
                p += 4 + len + 2;
                long size = BitConverter.ToInt64(d, p);
                long modified = (flags & REQ_DATE_MODIFIED) != 0 ? BitConverter.ToInt64(d, p + 8) : 0;
                if (size > 0 && seen.Add(path)) result.Add(new FileEntry(path, size, modified));
            }
        }

        public void Dispose() => DestroyHandle();
    }
}

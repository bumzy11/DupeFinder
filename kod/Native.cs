using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DupeFinder
{
    static class Native
    {
        const uint GENERIC_READ = 0x80000000, SHARE_ALL = 7, OPEN_EXISTING = 3, SEQUENTIAL = 0x08000000, RANDOM = 0x10000000;

        // Plik jest tylko w chmurze: odczyt wymusiłby pobieranie
        public const uint CloudOnly = 0x1000 | 0x40000 | 0x400000;
        public const uint ReparsePoint = 0x400;

        [StructLayout(LayoutKind.Sequential)]
        public struct FileInfo
        {
            public uint Attributes;
            public uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
            public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
            public long Size => ((long)SizeHigh << 32) | SizeLow;
            public long Modified => ((long)WrittenHigh << 32) | WrittenLow;
            public string Id => VolumeSerial + ":" + IndexHigh + ":" + IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle h, out FileInfo info);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFileAttributesW(string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, uint[] input, int inSize, byte[] output, int outSize, out int returned, IntPtr overlapped);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom, pTo;
            public ushort fFlags;
            public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHFileOperationW(ref SHFILEOPSTRUCT op);

        // Zawsze zamyka uchwyt od razu, żeby plik nie był zablokowany przy usuwaniu
        sealed class OwnedStream : FileStream
        {
            readonly SafeFileHandle _file;
            public OwnedStream(SafeFileHandle file) : base(file, FileAccess.Read, 1) { _file = file; }
            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing) _file.Dispose();
            }
        }

        public static string Long(string path) =>
            path.StartsWith(@"\\") ? @"\\?\UNC\" + path.Substring(2) : @"\\?\" + path;

        /// <summary>Atrybuty pliku albo null, gdy plik nie istnieje.</summary>
        public static uint? Attributes(string path)
        {
            uint a = GetFileAttributesW(Long(path));
            return a == 0xFFFFFFFF ? (uint?)null : a;
        }

        /// <summary>Czy pliku na pewno nie ma (a nie: brak dostępu lub błąd dysku).</summary>
        public static bool Missing(string path)
        {
            if (GetFileAttributesW(Long(path)) != 0xFFFFFFFF) return false;
            int e = Marshal.GetLastWin32Error();
            return e == 2 || e == 3;   // FILE_NOT_FOUND, PATH_NOT_FOUND
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int cls, [Out] long[] basic, int size);

        /// <summary>Czas ostatniej zmiany pliku (NTFS); 0, gdy system plików go nie podaje.</summary>
        public static long ChangeTime(SafeFileHandle h)
        {
            var b = new long[5];   // FILE_BASIC_INFO
            return GetFileInformationByHandleEx(h, 0, b, 40) ? b[3] : 0;
        }

        /// <summary>Czy plik zajmuje mniej miejsca, niż ma rozmiaru: niedokończone pobieranie albo kopiowanie. Nie czyta treści.</summary>
        public static bool HasHoles(SafeFileHandle h, long size)
        {
            var std = new long[3];   // FILE_STANDARD_INFO: przydzielone, rozmiar, ...
            return GetFileInformationByHandleEx(h, 1, std, 24) && std[0] < size;
        }

        public const uint ReadOnlyShare = 1;   // nikt nie może pisać, usunąć ani przenieść, dopóki uchwyt jest otwarty

        /// <summary>random: czytane będą pojedyncze fragmenty, więc Windows nie ma doczytywać na zapas.</summary>
        public static FileStream Open(string path, out FileInfo info, uint share = SHARE_ALL, bool random = false)
        {
            var h = CreateFileW(Long(path), GENERIC_READ, share, IntPtr.Zero, OPEN_EXISTING, random ? RANDOM : SEQUENTIAL, IntPtr.Zero);
            if (h.IsInvalid) throw new IOException(new Win32Exception(Marshal.GetLastWin32Error()).Message);
            if (!GetFileInformationByHandle(h, out info))
            {
                h.Dispose();
                throw new IOException("Nie można odczytać informacji o pliku.");
            }
            try { return new OwnedStream(h); }
            catch { h.Dispose(); throw; }
        }

        /// <summary>Czy dysk nie ma głowicy (SSD). Gdy nie wiadomo, zakłada dysk talerzowy.</summary>
        public static bool IsSsd(string root)
        {
            if (root.Length < 2 || root[1] != ':') return false;
            using (var h = CreateFileW(@"\\.\" + root.Substring(0, 2), 0, SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return false;
                var output = new byte[12];
                // IOCTL_STORAGE_QUERY_PROPERTY, StorageDeviceSeekPenaltyProperty
                return DeviceIoControl(h, 0x2D1400, new uint[] { 7, 0, 0 }, 12, output, 12, out int n, IntPtr.Zero)
                    && n >= 9 && output[8] == 0;
            }
        }

        /// <summary>Sposób podłączenia dysku (STORAGE_BUS_TYPE), 0 gdy nieznany.</summary>
        public static int BusType(string root)
        {
            if (root.Length < 2 || root[1] != ':') return 0;
            using (var h = CreateFileW(@"\\.\" + root.Substring(0, 2), 0, SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                var o = new byte[1024]; // STORAGE_DEVICE_DESCRIPTOR
                return !h.IsInvalid && DeviceIoControl(h, 0x2D1400, new uint[] { 0, 0, 0 }, 12, o, o.Length, out int n, IntPtr.Zero) && n >= 32
                    ? BitConverter.ToInt32(o, 28) : 0;
            }
        }

        /// <summary>Numer fizycznego dysku, a gdy nieznany, sama litera.</summary>
        public static string DiskKey(string root)
        {
            if (root.Length < 2 || root[1] != ':') return root;
            using (var h = CreateFileW(@"\\.\" + root.Substring(0, 2), 0, SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                var o = new byte[12]; // STORAGE_DEVICE_NUMBER: typ, numer, partycja
                return !h.IsInvalid && DeviceIoControl(h, 0x2D1080, null, 0, o, 12, out int n, IntPtr.Zero) && n >= 8
                    ? BitConverter.ToInt32(o, 0) + ":" + BitConverter.ToInt32(o, 4) : root;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumeNameForVolumeMountPointW(string root, System.Text.StringBuilder name, int size);

        /// <summary>Ile bajtów mieści Kosz na dysku: 0, gdy go nie ma, long.MaxValue, gdy Windows nie podaje.</summary>
        public static long BinCapacity(string root)
        {
            try { if (root.StartsWith(@"\\") || new DriveInfo(root).DriveType != DriveType.Fixed) return 0; }
            catch (ArgumentException) { return 0; }
            var name = new System.Text.StringBuilder(64);
            if (!GetVolumeNameForVolumeMountPointW(root, name, 64)) return long.MaxValue;
            var guid = name.ToString();
            int open = guid.IndexOf('{'), close = guid.IndexOf('}');
            if (open < 0 || close < open) return long.MaxValue;
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + guid.Substring(open, close - open + 1)))
            {
                if (key?.GetValue("NukeOnDelete") is int nuke && nuke == 1) return 0;
                return key?.GetValue("MaxCapacity") is int mb && mb > 0 ? (long)mb * 1024 * 1024 : long.MaxValue;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SHQUERYRBINFO { public int cbSize; public long i64Size, i64NumItems; }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHQueryRecycleBinW(string root, ref SHQUERYRBINFO info);

        /// <summary>Ile bajtów jeszcze wejdzie do Kosza na dysku, zanim Windows zacznie usuwać z niego najstarsze rzeczy.</summary>
        public static long BinRoom(string root)
        {
            long capacity = BinCapacity(root);
            if (capacity == 0 || capacity == long.MaxValue) return capacity;
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf(typeof(SHQUERYRBINFO)) };
            return SHQueryRecycleBinW(root, ref info) == 0 ? Math.Max(0, capacity - info.i64Size) : capacity;
        }

        /// <summary>Przenosi pliki do Kosza. Windows zapyta, jeśli dysk nie ma Kosza.</summary>
        public static void Recycle(IntPtr owner, IEnumerable<string> paths)
        {
            var op = new SHFILEOPSTRUCT
            {
                hwnd = owner,
                wFunc = 3, // FO_DELETE
                pFrom = string.Join("\0", paths) + "\0\0",
                fFlags = 0x40 | 0x10 | 0x4000 // ALLOWUNDO | NOCONFIRMATION | WANTNUKEWARNING
            };
            SHFileOperationW(ref op);
        }
    }
}

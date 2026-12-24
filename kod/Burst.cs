using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DupeFinder
{
    /// <summary>
    /// Zleca wszystkie odczyty z jednego pliku naraz, z pominięciem pamięci Windows. Dysk sam układa je w najkrótszą drogę głowicy,
    /// zamiast czekać na nie po kolei.
    /// </summary>
    unsafe sealed class Burst : IDisposable
    {
        const int Align = 4096;
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string n, uint acc, uint share, IntPtr sec, uint disp, uint flags, IntPtr t);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadFile(SafeFileHandle h, byte* buf, int n, IntPtr read, NativeOverlapped* o);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetOverlappedResult(SafeFileHandle h, NativeOverlapped* o, out int n, bool wait);
        [DllImport("kernel32.dll")] static extern bool CancelIoEx(SafeFileHandle h, NativeOverlapped* o);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr VirtualAlloc(IntPtr a, UIntPtr n, uint type, uint prot);
        [DllImport("kernel32.dll")] static extern bool VirtualFree(IntPtr a, UIntPtr n, uint type);

        readonly int _max, _block, _slot;
        readonly byte* _mem; readonly NativeOverlapped* _ov;
        readonly ManualResetEvent[] _ev;

        public Burst(int max, int block)
        {
            _max = max; _block = block; _slot = block + Align;     // niewyrównany blok zahacza najwyżej o jedno dodatkowe 4 KB
            _mem = (byte*)VirtualAlloc(IntPtr.Zero, (UIntPtr)(ulong)((long)max * _slot + max * sizeof(NativeOverlapped)), 0x3000, 4);
            if (_mem == null) throw new Win32Exception();
            _ov = (NativeOverlapped*)(_mem + (long)max * _slot);
            _ev = new ManualResetEvent[max];
            for (int i = 0; i < max; i++) _ev[i] = new ManualResetEvent(false);
        }

        public static SafeFileHandle Open(string longPath)
        {
            // GENERIC_READ, SHARE_ALL, OPEN_EXISTING, OVERLAPPED | NO_BUFFERING
            var h = CreateFileW(longPath, 0x80000000, 7, IntPtr.Zero, 3, 0x40000000 | 0x20000000, IntPtr.Zero);
            if (h.IsInvalid) throw new IOException(new Win32Exception().Message);
            return h;
        }

        /// <summary>Czyta blok z każdego miejsca, potem woła use(i, wskaźnik) w kolejności tablicy.</summary>
        public void Read(SafeFileHandle h, long[] offs, Action<int, IntPtr> use)
        {
            if (offs.Length > _max) throw new ArgumentException();
            int sent = 0, err = 0;
            for (; sent < offs.Length; sent++)
            {
                long a = offs[sent] & ~(long)(Align - 1);
                _ev[sent].Reset();
                _ov[sent] = new NativeOverlapped { OffsetLow = (int)a, OffsetHigh = (int)(a >> 32),
                    EventHandle = _ev[sent].SafeWaitHandle.DangerousGetHandle() };
                int want = (int)((offs[sent] - a + _block + Align - 1) & ~(long)(Align - 1));
                if (!ReadFile(h, _mem + (long)sent * _slot, want, IntPtr.Zero, _ov + sent)
                    && (err = Marshal.GetLastWin32Error()) != 997) break;
                err = 0;
            }
            if (err != 0) CancelIoEx(h, null);
            // Zawsze poczekaj na każdy zlecony odczyt: do tego czasu Windows pisze do _mem
            for (int i = 0; i < sent; i++)
                if (!GetOverlappedResult(h, _ov + i, out int n, true)) { if (err == 0) { err = Marshal.GetLastWin32Error(); CancelIoEx(h, null); } }
                else if (n < (offs[i] & (Align - 1)) + _block && err == 0) err = 38;
            if (err != 0) throw new IOException(new Win32Exception(err).Message);
            for (int i = 0; i < offs.Length; i++)
                use(i, (IntPtr)(_mem + (long)i * _slot + (offs[i] & (Align - 1))));
        }

        public void Dispose()
        {
            foreach (var e in _ev) e.Dispose();
            VirtualFree((IntPtr)_mem, UIntPtr.Zero, 0x8000);
        }
    }
}

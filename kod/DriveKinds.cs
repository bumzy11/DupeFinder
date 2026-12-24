using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;

namespace DupeFinder
{
    enum DriveKind { Internal, External, Card, Network, Unknown }

    /// <summary>Rozpoznaje, czym jest dysk, po sposobie podłączenia (USB, karta), bo Windows zgłasza dyski USB jako zwykłe.</summary>
    static class DriveKinds
    {
        static readonly ConcurrentDictionary<string, DriveKind> Cache = new ConcurrentDictionary<string, DriveKind>();

        /// <summary>Zapomina wyniki, bo pod tą samą literą może być już inny dysk.</summary>
        public static void Reset() => Cache.Clear();

        public static DriveKind Of(string root) => Cache.GetOrAdd(root, Detect);

        static DriveKind Detect(string root)
        {
            if (root.StartsWith(@"\\")) return DriveKind.Network;
            try
            {
                var type = new DriveInfo(root).DriveType;
                if (type == DriveType.Network) return DriveKind.Network;
                int bus = Native.BusType(root);
                if (bus == 12 || bus == 13) return DriveKind.Card;        // SD, MMC
                if (bus == 7 || bus == 4) return DriveKind.External;      // USB, FireWire
                if (type == DriveType.Removable) return DriveKind.External;
                return bus > 0 ? DriveKind.Internal : DriveKind.Unknown;
            }
            catch (ArgumentException) { return DriveKind.Unknown; }
            catch (IOException) { return DriveKind.Unknown; }
        }

        public static string Name(DriveKind k)
        {
            switch (k)
            {
                case DriveKind.Internal: return "dysk wewnętrzny";
                case DriveKind.External: return "dysk zewnętrzny";
                case DriveKind.Card: return "karta pamięci";
                case DriveKind.Network: return "dysk sieciowy";
                default: return "nieznany typ dysku";
            }
        }

        static Color Tint(DriveKind k) =>
            k == DriveKind.External ? Color.FromArgb(240, 165, 70)
            : k == DriveKind.Card ? Color.FromArgb(120, 200, 130)
            : k == DriveKind.Network ? Color.FromArgb(110, 175, 240) : Color.FromArgb(165, 165, 172);

        /// <summary>Rysuje ikonkę w kwadracie: obudowa dysku, wtyczka USB, karta albo sieć.</summary>
        public static void Draw(Graphics g, Rectangle r, DriveKind k)
        {
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float u = r.Width / 16f;
            RectangleF Box(float x, float y, float w, float h) => new RectangleF(r.X + x * u, r.Y + y * u, w * u, h * u);
            PointF At(float x, float y) => new PointF(r.X + x * u, r.Y + y * u);
            void Frame(Pen p, RectangleF b) => g.DrawRectangle(p, b.X, b.Y, b.Width, b.Height);
            using (var pen = new Pen(Tint(k), 1.4f * u))
            using (var fill = new SolidBrush(Tint(k)))
            {
                switch (k)
                {
                    case DriveKind.External:   // wtyczka USB z kablem
                        Frame(pen, Box(5.5f, 1, 5, 4));
                        g.FillRectangle(fill, Box(3.5f, 5, 9, 6.5f));
                        g.DrawLine(pen, At(8, 11.5f), At(8, 15.5f));
                        break;
                    case DriveKind.Card:       // karta ze ściętym rogiem
                        g.DrawPolygon(pen, new[] { At(3, 1), At(10, 1), At(13, 4), At(13, 15), At(3, 15) });
                        for (int i = 0; i < 3; i++) g.FillRectangle(fill, Box(4.8f + i * 2, 3, 1.1f, 3.2f));
                        break;
                    case DriveKind.Network:
                        Frame(pen, Box(5, 1.5f, 6, 4.5f));
                        g.DrawLine(pen, At(8, 6), At(8, 10));
                        g.DrawLine(pen, At(2, 10), At(14, 10));
                        foreach (var x in new[] { 1f, 6.2f, 11.4f }) g.FillRectangle(fill, Box(x, 11, 3.6f, 3.6f));
                        break;
                    default:                   // dysk w obudowie z diodą
                        Frame(pen, Box(1, 4, 14, 8.5f));
                        g.DrawLine(pen, At(3, 9.8f), At(8, 9.8f));
                        g.FillEllipse(fill, Box(11, 8.6f, 2.3f, 2.3f));
                        break;
                }
            }
            g.SmoothingMode = old;
        }
    }
}

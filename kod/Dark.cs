using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DupeFinder
{
    /// <summary>Ciemne kolory dla całego okna.</summary>
    static class Dark
    {
        public static readonly Color Back = Color.FromArgb(30, 30, 32);
        public static readonly Color Panel = Color.FromArgb(40, 40, 43);
        public static readonly Color Band = Color.FromArgb(50, 54, 62);
        public static readonly Color Line = Color.FromArgb(80, 80, 86);
        public static readonly Color Text = Color.FromArgb(222, 222, 225);
        public static readonly Color Muted = Color.FromArgb(125, 125, 132);
        public static readonly Color Accent = Color.FromArgb(62, 114, 184);
        public static readonly Color Safe = Color.FromArgb(130, 205, 140);
        public static readonly Color Warning = Color.FromArgb(240, 180, 80);

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr h, string app, string list);

        public static void Apply(Form form)
        {
            form.BackColor = Back;
            form.ForeColor = Text;
            OnHandle(form, () =>
            {
                int on = 1;
                try { DwmSetWindowAttribute(form.Handle, 20, ref on, 4); }   // ciemny pasek tytułu
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
            });
            Style(form);
        }

        static void OnHandle(Control c, Action a)
        {
            if (c.IsHandleCreated) a();
            c.HandleCreated += (s, e) => a();
        }

        public static void Style(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                c.ForeColor = Text;
                if (c is Button b)
                {
                    b.FlatStyle = FlatStyle.Flat;
                    b.BackColor = Panel;
                    b.FlatAppearance.BorderColor = Line;
                    b.FlatAppearance.MouseOverBackColor = Band;
                    b.Paint += (o, e) =>
                    {
                        if (b.Enabled) return;   // system rysuje nieaktywny tekst prawie czarny
                        var r = b.ClientRectangle;
                        r.Inflate(-2, -2);
                        using (var brush = new SolidBrush(Panel)) e.Graphics.FillRectangle(brush, r);
                        TextRenderer.DrawText(e.Graphics, b.Text, b.Font, b.ClientRectangle, Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                    };
                }
                else if (c is ComboBox combo) { combo.FlatStyle = FlatStyle.Flat; c.BackColor = Panel; }
                else if (c is ListBox list) { list.BorderStyle = BorderStyle.FixedSingle; c.BackColor = Panel; }
                else if (c is NumericUpDown || c is TextBox) c.BackColor = Panel;
                else if (c is CheckBox box) { box.FlatStyle = FlatStyle.Flat; box.FlatAppearance.CheckedBackColor = Panel; }
                else if (c is DataGridView g) Grid(g);
                if (c is ListBox || c is DataGridView || c is ScrollableControl || c is ScrollBar || c is ComboBox)
                    OnHandle(c, () => { try { SetWindowTheme(c.Handle, "DarkMode_Explorer", null); } catch (DllNotFoundException) { } });
                Style(c);
            }
        }

        static void Grid(DataGridView g)
        {
            g.EnableHeadersVisualStyles = false;
            g.BackgroundColor = Panel;
            g.GridColor = Line;
            g.BorderStyle = BorderStyle.FixedSingle;
            g.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
            g.ColumnHeadersDefaultCellStyle.BackColor = g.ColumnHeadersDefaultCellStyle.SelectionBackColor = Back;
            g.ColumnHeadersDefaultCellStyle.ForeColor = g.ColumnHeadersDefaultCellStyle.SelectionForeColor = Text;
            g.DefaultCellStyle.BackColor = Panel;
            g.DefaultCellStyle.ForeColor = Text;
            g.DefaultCellStyle.SelectionBackColor = Accent;
            g.DefaultCellStyle.SelectionForeColor = Color.White;
            g.CellPainting += (o, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex < 0 || !(g.Columns[e.ColumnIndex] is DataGridViewCheckBoxColumn)) return;
                e.PaintBackground(e.CellBounds, true);
                int size = 14 * g.DeviceDpi / 96;
                var box = new Rectangle(e.CellBounds.X + (e.CellBounds.Width - size) / 2, e.CellBounds.Y + (e.CellBounds.Height - size) / 2, size, size);
                bool on = e.FormattedValue is bool v && v;
                using (var fill = new SolidBrush(on ? Accent : Back)) e.Graphics.FillRectangle(fill, box);
                using (var edge = new Pen(on ? Color.White : Muted)) e.Graphics.DrawRectangle(edge, box);
                if (on)
                    using (var tick = new Pen(Color.White, 2f * g.DeviceDpi / 96))
                    {
                        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        e.Graphics.DrawLines(tick, new[] {
                            new PointF(box.X + size * 0.2f, box.Y + size * 0.52f),
                            new PointF(box.X + size * 0.43f, box.Y + size * 0.75f),
                            new PointF(box.X + size * 0.82f, box.Y + size * 0.27f) });
                        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.Default;
                    }
                e.Handled = true;
            };
        }

        /// <summary>Okno z pytaniem w kolorach programu. Przycisk Anuluj ma tekst z ostatniej pozycji.</summary>
        public static DialogResult Ask(IWin32Window owner, string title, string text, params (string Text, DialogResult Result)[] buttons) => Ask(owner, null, title, text, buttons);

        /// <summary>near: kliknięty przycisk. Okno staje tuż nad nim, pierwszym przyciskiem na wprost, żeby nie wozić myszy przez ekran.</summary>
        public static DialogResult Ask(IWin32Window owner, Control near, string title, string text, params (string Text, DialogResult Result)[] buttons)
        {
            using (var f = new Form
            {
                Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
                StartPosition = FormStartPosition.CenterParent, Font = ((Control)owner).Font, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
            })
            {
                int scale = f.DeviceDpi;
                var body = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Padding = new Padding(16 * scale / 96) };
                body.Controls.Add(new Label { Text = text, AutoSize = true, MaximumSize = new Size(560 * scale / 96, 0), UseMnemonic = false });
                var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 14 * scale / 96, 0, 0) };
                foreach (var b in buttons)
                    row.Controls.Add(new Button { Text = b.Text, DialogResult = b.Result, AutoSize = true, Padding = new Padding(10, 4, 10, 4) });
                body.Controls.Add(row);
                f.Controls.Add(body);
                var last = (Button)row.Controls[row.Controls.Count - 1];
                f.CancelButton = f.AcceptButton = last;
                f.ActiveControl = last;   // Enter nie może przypadkiem usunąć plików
                Apply(f);
                if (near != null) f.Load += (s, e) =>
                {
                    var from = near.RectangleToScreen(near.ClientRectangle);
                    var first = row.Controls[0];
                    var to = first.RectangleToScreen(first.ClientRectangle);
                    var screen = Screen.FromRectangle(from).WorkingArea;
                    int x = f.Left + (from.Left + from.Right - to.Left - to.Right) / 2, y = from.Top - 6 * scale / 96 - f.Height;
                    f.Location = new Point(Math.Max(screen.Left, Math.Min(x, screen.Right - f.Width)), Math.Max(screen.Top, Math.Min(y, screen.Bottom - f.Height)));
                    // Przy brzegu ekranu okno nie może stanąć na wprost, więc przesuwają się w nim same przyciski
                    int missing = x - f.Left, free = body.DisplayRectangle.Width - row.Width;
                    if (missing > 0 && free > 0) row.Margin = new Padding(Math.Min(missing, free), row.Margin.Top, 0, 0);
                };
                return f.ShowDialog(owner);
            }
        }

        public static void Tell(IWin32Window owner, string title, string text, Control near = null) => Ask(owner, near, title, text, ("OK", DialogResult.OK));
    }

    /// <summary>Pasek postępu w ciemnych kolorach.</summary>
    sealed class DarkProgress : Control
    {
        double _value;

        public DarkProgress() { SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true); }

        /// <summary>Od 0 do 1.</summary>
        public double Value { get => _value; set { _value = Math.Max(0, Math.Min(1, value)); Invalidate(); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Dark.Panel);
            using (var b = new SolidBrush(Dark.Accent)) e.Graphics.FillRectangle(b, 0, 0, (int)(Width * _value), Height);
            using (var p = new Pen(Dark.Line)) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
        }
    }

    sealed class DarkMenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Dark.Panel;
        public override Color ImageMarginGradientBegin => Dark.Panel;
        public override Color ImageMarginGradientMiddle => Dark.Panel;
        public override Color ImageMarginGradientEnd => Dark.Panel;
        public override Color MenuItemSelected => Dark.Accent;
        public override Color MenuItemBorder => Dark.Accent;
        public override Color MenuBorder => Dark.Line;
        public override Color SeparatorDark => Dark.Line;
        public override Color SeparatorLight => Dark.Panel;
    }
}

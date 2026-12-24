using System;
using System.Drawing;
using System.Windows.Forms;

namespace DupeFinder
{
    /// <summary>
    /// Tabela, w której po kolumnach z kwadracikami można przejechać wciśniętą myszą. Naciśnięcie w takiej
    /// kolumnie nie trafia do DataGridView, bo ten zacząłby zaznaczać wiersze.
    /// </summary>
    sealed class SweepGrid : DataGridView
    {
        /// <summary>Wiersz, kolumna, Shift. Zwraca false, gdy ta kolumna nie ma kwadracików albo nie wolno teraz zmieniać.</summary>
        public Func<int, int, bool, bool> SweepStart;
        public Action<int> SweepTo;
        public Action SweepEnd;

        readonly Timer _scroll = new Timer { Interval = 40 };
        bool _sweeping;
        int _row, _lastY;

        public SweepGrid()
        {
            DoubleBuffered = true;
            _scroll.Tick += (s, e) => ScrollStep();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (_sweeping) return;
            var hit = HitTest(e.X, e.Y);
            if (e.Button == MouseButtons.Left && hit.Type == DataGridViewHitTestType.Cell
                && SweepStart(hit.RowIndex, hit.ColumnIndex, (ModifierKeys & Keys.Shift) != 0))
            {
                Focus();
                _sweeping = true;
                _row = hit.RowIndex;
                _lastY = e.Y;
                Capture = true;
                _scroll.Start();
                return;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!_sweeping) { base.OnMouseMove(e); return; }
            _lastY = e.Y;
            MoveTo(RowAt(e.Y));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!_sweeping) { base.OnMouseUp(e); return; }
            if (e.Button == MouseButtons.Left) Finish();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (_sweeping && !Capture) Finish();   // np. przełączenie okna w trakcie
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (!_sweeping) base.OnMouseLeave(e);   // DataGridView puszcza tu mysz, a przeciąganie za krawędź ma przewijać
        }

        void Finish()
        {
            _sweeping = false;
            _scroll.Stop();
            Capture = false;
            SweepEnd();
        }

        void MoveTo(int row)
        {
            if (row < 0 || row == _row) return;
            _row = row;
            SweepTo(row);
        }

        int RowsBottom => DisplayRectangle.Bottom;

        /// <summary>Wiersz na tej wysokości; powyżej i poniżej tabeli pierwszy i ostatni widoczny. Liczy się tylko wysokość, mysz może zjechać w bok.</summary>
        int RowAt(int y)
        {
            if (RowCount == 0) return -1;
            int first = FirstDisplayedScrollingRowIndex;
            if (first < 0) return -1;
            int last = Math.Min(RowCount, first + Math.Max(1, DisplayedRowCount(false))) - 1;
            int offset = y - ColumnHeadersHeight;
            return offset < 0 ? first : Math.Min(last, first + offset / Math.Max(1, Rows.SharedRow(first).Height));
        }

        /// <summary>Mysz za krawędzią przewija tabelę, tym szybciej, im dalej jest.</summary>
        void ScrollStep()
        {
            int over = _lastY < ColumnHeadersHeight ? _lastY - ColumnHeadersHeight : _lastY > RowsBottom ? _lastY - RowsBottom : 0;
            int first = FirstDisplayedScrollingRowIndex;
            if (over == 0 || first < 0) return;
            int step = Math.Sign(over) * (1 + Math.Abs(over) / 20);
            int max = Math.Max(0, RowCount - DisplayedRowCount(false));
            int target = Math.Max(0, Math.Min(max, first + step));
            if (target != first) FirstDisplayedScrollingRowIndex = target;
            MoveTo(RowAt(_lastY));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _scroll.Dispose();
            base.Dispose(disposing);
        }
    }
}

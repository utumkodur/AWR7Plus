using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using AWR7Plus.Services;

namespace AWR7Plus.Views
{
    /// <summary>
    /// Owner-drawn tray brightness slider. It is hosted directly by ToolStripControlHost instead of
    /// ElementHost: the notification menu renders this WinForms control reliably, and the track uses
    /// the same step table as the LEDS window (hardware master remains at MAX 15).
    /// </summary>
    internal sealed class TrayBrightnessPanel : Control
    {
        private const int MaxIndex = 10;

        private readonly Font _headerFont = new Font("Consolas", 8.25f, FontStyle.Bold);
        private readonly Font _textFont = new Font("Consolas", 8f);
        private readonly SolidBrush _textBrush = new SolidBrush(Color.FromArgb(154, 165, 180));
        private readonly Pen _trackPen = new Pen(Color.FromArgb(52, 59, 70), 4f);
        private readonly Pen _buttonBorderPen = new Pen(Color.FromArgb(52, 59, 70));
        private readonly SolidBrush _buttonBrush = new SolidBrush(Color.FromArgb(37, 43, 52));
        private readonly StringFormat _center = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };

        private int _index;
        private bool _dragging;
        private Color _accent = Color.FromArgb(0, 210, 255);
        private Rectangle _track;
        private Rectangle _minButton;
        private Rectangle _maxButton;

        public event Action<byte> BrightnessChanged;

        public TrayBrightnessPanel(byte step, Color accent)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            Width = 244;
            Height = 70;
            BackColor = Color.FromArgb(13, 16, 21);
            Cursor = Cursors.Hand;
            _accent = accent;
            _index = LedControllerService.StepIndex(step);
            RecalculateLayout();
        }

        /// <summary>Updates the accent without echoing a brightness change.</summary>
        public void SetAccent(Color accent)
        {
            _accent = accent;
            Invalidate();
        }

        /// <summary>Updates the thumb from the main window without echoing a brightness change.</summary>
        public void SetStep(byte step)
        {
            var next = LedControllerService.StepIndex(step);
            if (_index == next) return;
            _index = next;
            Invalidate();
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            RecalculateLayout();
        }

        private void RecalculateLayout()
        {
            // [MIN] ---o--- [MAX] on one row: buttons flank the track, nothing overlaps the footer.
            const int buttonWidth = 40;
            const int buttonHeight = 16;
            const int rowTop = 24;

            _minButton = new Rectangle(8, rowTop, buttonWidth, buttonHeight);
            _maxButton = new Rectangle(Width - 8 - buttonWidth, rowTop, buttonWidth, buttonHeight);
            var trackLeft = _minButton.Right + 10;
            var trackRight = _maxButton.Left - 10;
            _track = new Rectangle(trackLeft, rowTop + 4, Math.Max(32, trackRight - trackLeft), 8);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);

            using (var accentBrush = new SolidBrush(_accent))
            {
                g.DrawString("ALL ZONE BRIGHTNESS", _headerFont, accentBrush, 11f, 6f);

                var lineY = _track.Top + _track.Height / 2f;
                g.DrawLine(_trackPen, _track.Left, lineY, _track.Right, lineY);

                var knobX = TrackX(_index);
                if (knobX > _track.Left)
                {
                    using var fillPen = new Pen(_accent, 4f);
                    g.DrawLine(fillPen, _track.Left, lineY, knobX, lineY);
                }

                using var halo = new SolidBrush(Color.FromArgb(60, _accent.R, _accent.G, _accent.B));
                g.FillEllipse(halo, knobX - 9, lineY - 9, 18, 18);
                g.FillEllipse(accentBrush, knobX - 6, lineY - 6, 12, 12);
                using var knobBorder = new Pen(Color.FromArgb(13, 16, 21), 2f);
                g.DrawEllipse(knobBorder, knobX - 6, lineY - 6, 12, 12);

                DrawButton(g, _minButton, "MIN", _index == 0);
                DrawButton(g, _maxButton, "MAX", _index == MaxIndex);

                var step = LedControllerService.Steps[_index];
                var text = $"all zones: step {step} - {LedControllerService.StepToPercent(step)}%";
                g.DrawString(text, _textFont, _textBrush, 11f, 52f);
            }
        }

        private void DrawButton(Graphics g, Rectangle bounds, string label, bool active)
        {
            g.FillRectangle(_buttonBrush, bounds);
            g.DrawRectangle(_buttonBorderPen, bounds);
            using var brush = new SolidBrush(active ? _accent : Color.FromArgb(154, 165, 180));
            g.DrawString(label, _textFont, brush, bounds, _center);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (_minButton.Contains(e.Location))
            {
                SetIndex(0);
                return;
            }
            if (_maxButton.Contains(e.Location))
            {
                SetIndex(MaxIndex);
                return;
            }
            if (e.Button != MouseButtons.Left) return;

            _dragging = true;
            Capture = true;
            SetIndexFromX(e.X);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging) SetIndexFromX(e.X);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _dragging = false;
            Capture = false;
        }

        private void SetIndexFromX(int x)
        {
            var ratio = (x - _track.Left) / (double)Math.Max(1, _track.Width);
            SetIndex((int)Math.Round(Math.Clamp(ratio, 0, 1) * MaxIndex));
        }

        private float TrackX(int index)
            => _track.Left + (float)(index / (double)MaxIndex * _track.Width);

        private void SetIndex(int index)
        {
            index = Math.Clamp(index, 0, MaxIndex);
            if (_index == index) return;
            _index = index;
            Invalidate();
            BrightnessChanged?.Invoke(LedControllerService.Steps[_index]);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _headerFont.Dispose();
                _textFont.Dispose();
                _textBrush.Dispose();
                _trackPen.Dispose();
                _buttonBorderPen.Dispose();
                _buttonBrush.Dispose();
                _center.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

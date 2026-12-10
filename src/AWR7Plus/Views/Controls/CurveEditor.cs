using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AWR7Plus.Models;
using AWR7Plus.Services;

namespace AWR7Plus.Views.Controls
{
    /// <summary>
    /// Interactive X=TEMP / Y=PWM (percent of full PWM range) graph.
    /// Quick click on an existing point opens the themed edit popup; click-and-hold drags it freely
    /// until release. Click empty space to add a point (max 20); right click removes one.
    /// Hovering highlights the nearest node and shows temperature and PWM percentage only.
    /// </summary>
    public sealed class CurveEditor : FrameworkElement
    {
        public static readonly DependencyProperty PointsProperty =
            DependencyProperty.Register(nameof(Points), typeof(IEnumerable<CurvePoint>), typeof(CurveEditor),
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnPointsChanged));

        private static void OnPointsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            // A curve reset can replace four points with four different points. Rebuild and
            // repaint unconditionally instead of comparing only the point count - except while
            // the user is dragging: the drag's own move handler already rebuilt the snapshot
            // from the same mutated list, so this pass would be a pure duplicate.
            var editor = (CurveEditor)d;
            if (editor._draggingPoint) return;
            editor.RefreshPoints();
            editor.InvalidateVisual();
        }

        public static readonly DependencyProperty AccentProperty =
            DependencyProperty.Register(nameof(Accent), typeof(Brush), typeof(CurveEditor),
                new FrameworkPropertyMetadata(FrozenAccentDefault(),
                    FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>Frozen default accent for the curve; the render thread never clones it.</summary>
        private static Brush FrozenAccentDefault()
        {
            var brush = new SolidColorBrush(Color.FromRgb(0, 210, 255));
            brush.Freeze();
            return brush;
        }

        public static readonly DependencyProperty LiveTemperatureCProperty =
            DependencyProperty.Register(nameof(LiveTemperatureC), typeof(int), typeof(CurveEditor),
                new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty LivePwmProperty =
            DependencyProperty.Register(nameof(LivePwm), typeof(int), typeof(CurveEditor),
                new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty LiveRpmProperty =
            DependencyProperty.Register(nameof(LiveRpm), typeof(int), typeof(CurveEditor),
                new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.AffectsRender));

        public event Action<CurvePoint> PointEditRequested;
        public event Action<int, int> PointAdded;
        public event Action<CurvePoint> PointRemoved;
        public event Action<int, int, bool> HoverChanged;
        public event Action<CurvePoint, int, int> PointDragChanged;
        public event Action<CurvePoint, int, int> PointDragCompleted;
        public event Action<CurvePoint, int> PointWheelChanged;

        private List<CurvePoint> _snapshot = new List<CurvePoint>();
        private int _hoverTemp = -1;
        private int _hoverPwm = -1;
        private Point _cursor;
        private bool _hasHover;
        private CurvePoint _hoveredPoint;
        private CurvePoint _pressedPoint;
        private Point _pressPosition;
        private bool _draggingPoint;
        private double _pulsePhase;
        private readonly DispatcherTimer _pulseTimer;
        private readonly EventHandler _visibilityHandler;
        // Cached mutable gradient: the accent colour is refreshed only when it actually changes.
        private readonly GradientStopCollection _curveFillStops;
        private readonly LinearGradientBrush _curveFillBrush;
        private const double PadLeft = 34.0;
        private const double PadRight = 10.0;
        private const double PadTop = 20.0;
        private const double PadBottom = 26.0;
        private const double PointHitRadius = 13.0;
        private const double DragThreshold = 4.0;

        // ---- Cached render resources -------------------------------------------------------
        // The graph repaints on every telemetry tick, drag and hover pulse; nothing static
        // is allocated per render any more. Brushes, pens and dash styles are frozen once,
        // the Consolas Typeface is shared, the tick/unit labels are formatted once, and the
        // accent-tinted set is rebuilt only when the accent colour actually changes. The
        // hover-pulse halo brush is the single intentional in-place mutation.
        private static readonly Typeface ConsolasTypeface = new Typeface("Consolas");
        private static readonly SolidColorBrush BackgroundBrush = FrozenBrush(Color.FromRgb(11, 14, 19));
        private static readonly Pen GridPen = FrozenPen(Color.FromArgb(50, 120, 140, 160), 1.0);
        private static readonly SolidColorBrush NodeFillBrush = FrozenBrush(Color.FromRgb(241, 245, 249));
        private static readonly SolidColorBrush GuideWhiteBrush = FrozenBrush(Color.FromRgb(255, 255, 255));
        private static readonly SolidColorBrush LiveDarkFillBrush = FrozenBrush(Color.FromArgb(235, 4, 8, 14));
        private static readonly SolidColorBrush LiveLabelBoxBrush = FrozenBrush(Color.FromArgb(215, 8, 12, 18));
        private static readonly SolidColorBrush HoverBadgeBoxBrush = FrozenBrush(Color.FromArgb(225, 10, 14, 19));
        private static readonly SolidColorBrush TickLabelBrush = FrozenBrush(Color.FromRgb(136, 149, 167));
        private static readonly Pen LiveWhitePen = FrozenPen(Color.FromRgb(255, 255, 255), 1.5);
        private static readonly DashStyle GuideDash = FrozenDash(4, 4);
        private static readonly DashStyle CrossDash = FrozenDash(3, 3);

        // Accent-tinted set, rebuilt only when AccentColorValue actually differs.
        private Color _renderedAccent = Color.FromArgb(0, 0, 0, 0);
        private Pen _curveGlowPen;
        private Pen _curveLinePen;
        private Pen _hoverRingPen;
        private Pen _liveGuidePen;
        private Pen _crossPen;
        private Pen _hoverBadgePen;
        private SolidColorBrush _liveAccentFillBrush;
        private readonly SolidColorBrush _pulseBrush = new SolidColorBrush();

        // Static text: the six tick numbers serve both axes, plus the two unit captions.
        // Formatted once and reused by every render pass; a DPI change rebuilds them.
        private FormattedText[] _tickLabels;
        private FormattedText _xUnitLabel;
        private FormattedText _yUnitLabel;
        private double _labelPixelsPerDip = -1.0;

        // Dynamic text: the live operating-point label and the hover badge change with every
        // telemetry tick (the node pulse repaints at 65 ms). Each is formatted once per actual
        // text change and reused while the value is identical, so the pulse never allocates
        // DirectWrite objects per frame.
        private FormattedText _liveLabel;
        private string _liveLabelText;
        private double _liveLabelPixelsPerDip;
        private FormattedText _hoverBadge;
        private string _hoverBadgeText;
        private double _hoverBadgePixelsPerDip;

        // Cached curve fill: rebuilt only when the point snapshot or the control size changes.
        private List<CurvePoint> _fillSnapshot;
        private double _fillWidth = -1.0;
        private double _fillHeight = -1.0;
        private StreamGeometry _fillGeometry;

        public CurveEditor()
        {
            _curveFillStops = new GradientStopCollection
            {
                new GradientStop(Colors.Transparent, 0.0),
                new GradientStop(Colors.Transparent, 1.0)
            };
            _curveFillBrush = new LinearGradientBrush(_curveFillStops,
                new Point(0, 0), new Point(0, 1));

            // Hover-only pulse: a slightly longer interval is visually identical for the
            // soft breathing ring while shaving a third of its timer wakeups.
            _pulseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(65) };
            _pulseTimer.Tick += (_, _) =>
            {
                if (!UiActivity.IsVisible) return;
                _pulsePhase += 0.22;
                InvalidateVisual();
            };
            // Static event: subscribe only while loaded and never twice on a reload.
            _visibilityHandler = (_, _) =>
            {
                if (!Dispatcher.CheckAccess())
                {
                    if (!Dispatcher.HasShutdownStarted)
                        Dispatcher.BeginInvoke(new Action(() => _visibilityHandler(null, EventArgs.Empty)));
                    return;
                }
                if (UiActivity.IsVisible)
                {
                    if (_hoveredPoint != null) _pulseTimer.Start();
                }
                else _pulseTimer.Stop();
            };
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            UiActivity.VisibilityChanged -= _visibilityHandler;
            UiActivity.VisibilityChanged += _visibilityHandler;
            if (UiActivity.IsVisible && _hoveredPoint != null) _pulseTimer.Start();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            UiActivity.VisibilityChanged -= _visibilityHandler;
            _pulseTimer.Stop();
        }

        private void StartPulse()
        {
            if (UiActivity.IsVisible) _pulseTimer.Start();
        }

        // Balanced, symmetric scale: subtle grid lines every 20 units on both axes.
        private static readonly int[] Ticks = { 0, 20, 40, 60, 80, 100 };

        public IEnumerable<CurvePoint> Points
        {
            get => (IEnumerable<CurvePoint>)GetValue(PointsProperty);
            set => SetValue(PointsProperty, value);
        }

        public Brush Accent
        {
            get => (Brush)GetValue(AccentProperty);
            set => SetValue(AccentProperty, value);
        }

        private Color AccentColorValue => (Accent as SolidColorBrush)?.Color ?? Color.FromRgb(0, 210, 255);

        public int LiveTemperatureC
        {
            get => (int)GetValue(LiveTemperatureCProperty);
            set => SetValue(LiveTemperatureCProperty, value);
        }

        public int LivePwm
        {
            get => (int)GetValue(LivePwmProperty);
            set => SetValue(LivePwmProperty, value);
        }

        public int LiveRpm
        {
            get => (int)GetValue(LiveRpmProperty);
            set => SetValue(LiveRpmProperty, value);
        }

        public int MaxPoints { get; set; } = 20;

        /// <summary>
        /// True while the user is actively dragging a node. The drag's own mouse-move handler
        /// performs exactly one snapshot rebuild + repaint per move; the binding-driven
        /// OnPointsChanged pass and the tile's Editor_PropertyChanged pass are suppressed so a
        /// single move never triggers the same rebuild two or three times.
        /// </summary>
        public bool IsDraggingPoint => _draggingPoint;

        public void RefreshPoints()
        {
            var previousHover = _hoveredPoint;
            _snapshot = Points?.OrderBy(p => p.Temperature).ToList() ?? new List<CurvePoint>();
            if (previousHover != null && !_snapshot.Contains(previousHover))
            {
                _hoveredPoint = null;
                _pulseTimer.Stop();
            }
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var w = ActualWidth;
            var h = ActualHeight;
            if (w <= 2 || h <= 2) return;

            var accent = AccentColorValue;
            var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            EnsureAccentResources(accent);
            EnsureTickLabels(pixelsPerDip);

            dc.DrawRectangle(BackgroundBrush, null, new Rect(0, 0, w, h));

            // Refined cyber-HUD fill: ~10% accent at the curve, fading to transparent at the
            // baseline. The geometry is cached and rebuilt only when the snapshot or size changes.
            if (_snapshot.Count > 1)
            {
                var fillTop = Color.FromArgb(26, accent.R, accent.G, accent.B);
                if (_curveFillStops[0].Color != fillTop)
                {
                    _curveFillStops[0].Color = fillTop;
                    _curveFillStops[1].Color = Colors.Transparent;
                }

                if (_fillGeometry == null || !ReferenceEquals(_fillSnapshot, _snapshot) ||
                    _fillWidth != w || _fillHeight != h)
                {
                    var fillGeometry = new StreamGeometry();
                    using (var fillContext = fillGeometry.Open())
                    {
                        var baseline = h - PadBottom;
                        var first = _snapshot[0];
                        fillContext.BeginFigure(new Point(X(first.Temperature, w), baseline), true, true);
                        foreach (var p in _snapshot)
                            fillContext.LineTo(new Point(X(p.Temperature, w), Y(p.Pwm, h)), true, false);
                        var last = _snapshot[_snapshot.Count - 1];
                        fillContext.LineTo(new Point(X(last.Temperature, w), baseline), true, false);
                        fillContext.Close();
                    }
                    fillGeometry.Freeze();
                    _fillGeometry = fillGeometry;
                    _fillSnapshot = _snapshot;
                    _fillWidth = w;
                    _fillHeight = h;
                }
                dc.DrawGeometry(_curveFillBrush, null, _fillGeometry);
            }

            foreach (var t in Ticks)
            {
                var x = X(t, w);
                dc.DrawLine(GridPen, new Point(x, PadTop), new Point(x, h - PadBottom));
            }
            foreach (var p in Ticks)
            {
                var y = Y(p, h);
                dc.DrawLine(GridPen, new Point(PadLeft, y), new Point(w - PadRight, y));
            }

            if (_snapshot.Count > 0)
            {
                for (int i = 0; i < _snapshot.Count - 1; i++)
                {
                    var a = new Point(X(_snapshot[i].Temperature, w), Y(_snapshot[i].Pwm, h));
                    var b = new Point(X(_snapshot[i + 1].Temperature, w), Y(_snapshot[i + 1].Pwm, h));
                    dc.DrawLine(_curveGlowPen, a, b);
                    dc.DrawLine(_curveLinePen, a, b);
                }

                foreach (var p in _snapshot)
                {
                    var center = new Point(X(p.Temperature, w), Y(p.Pwm, h));
                    if (ReferenceEquals(p, _hoveredPoint))
                    {
                        // The pulse is the only per-render mutation: one reusable brush whose
                        // alpha is retargeted instead of a fresh SolidColorBrush every tick.
                        var pulse = 0.5 + 0.5 * Math.Sin(_pulsePhase);
                        _pulseBrush.Color = Color.FromArgb((byte)(55 + 85 * pulse), accent.R, accent.G, accent.B);
                        dc.DrawEllipse(_pulseBrush, null, center, 7 + 4 * pulse, 7 + 4 * pulse);
                        dc.DrawEllipse(null, _hoverRingPen, center, 6 + 2 * pulse, 6 + 2 * pulse);
                    }
                    dc.DrawEllipse(NodeFillBrush, _curveLinePen, center, 4.0, 4.0);
                }
            }

            // Live operating point: dashed guides plus a bright ring show where the fan is
            // actually running on its saved curve. It follows the throttled telemetry snapshot.
            if (UiActivity.IsVisible && LiveTemperatureC >= 0 && LivePwm >= 0)
            {
                var live = new Point(X(LiveTemperatureC, w), Y(LivePwm, h));
                dc.DrawLine(_liveGuidePen, new Point(live.X, PadTop), new Point(live.X, h - PadBottom));
                dc.DrawLine(_liveGuidePen, new Point(PadLeft, live.Y), new Point(w - PadRight, live.Y));
                // A dark outer ring keeps the marker visible when it overlaps the curve or a node.
                dc.DrawEllipse(LiveDarkFillBrush, LiveWhitePen, live, 10.0, 10.0);
                dc.DrawEllipse(_liveAccentFillBrush, LiveWhitePen, live, 7.0, 7.0);
                dc.DrawEllipse(GuideWhiteBrush, null, live, 2.4, 2.4);

                // Rebuilt only when the °C / % pair (or the DPI) actually changes; the pulse
                // timer otherwise reuses the cached DirectWrite layout object.
                var liveLabelText = $"{LiveTemperatureC}°C | {LivePwm}%";
                var livePixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                if (_liveLabel == null || liveLabelText != _liveLabelText ||
                    Math.Abs(livePixelsPerDip - _liveLabelPixelsPerDip) > 0.001)
                {
                    _liveLabel = new FormattedText(liveLabelText, CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight, ConsolasTypeface, 10.5, GuideWhiteBrush,
                        livePixelsPerDip);
                    _liveLabelText = liveLabelText;
                    _liveLabelPixelsPerDip = livePixelsPerDip;
                }
                var label = _liveLabel;
                var labelX = live.X + 12.0;
                if (labelX + label.Width + 6.0 > w - PadRight)
                    labelX = live.X - 12.0 - label.Width - 6.0;
                labelX = Math.Clamp(labelX, PadLeft + 2.0,
                    Math.Max(PadLeft + 2.0, w - PadRight - label.Width - 6.0));
                var labelY = Math.Clamp(live.Y - label.Height - 6.0, PadTop + 1.0,
                    Math.Max(PadTop + 1.0, h - PadBottom - label.Height - 2.0));
                var labelBox = new Rect(labelX - 3.0, labelY - 1.0, label.Width + 6.0, label.Height + 2.0);
                dc.DrawRoundedRectangle(LiveLabelBoxBrush, null, labelBox, 3.0, 3.0);
                dc.DrawText(label, new Point(labelX, labelY));
            }

            // Live tooltip follows the cursor over the XY field. This is the in-graph tooltip;
            // the standard WPF ToolTip with edit/drag hints stays untouched.
            if (_hasHover)
            {
                // A dragged point can leave the control; keep the guides and tooltip inside the axes.
                var plotLeft = PadLeft;
                var plotRight = Math.Max(plotLeft, w - PadRight);
                var plotTop = PadTop;
                var plotBottom = Math.Max(plotTop, h - PadBottom);
                // While a node is highlighted and ready to click, lock the readout to that
                // node's exact values. Raw cursor coordinates are used only with no hover or
                // while actively dragging a point.
                var snapToNode = _hoveredPoint != null && !_draggingPoint;
                var guideX = Math.Clamp(snapToNode ? X(_hoveredPoint.Temperature, w) : _cursor.X,
                    plotLeft, plotRight);
                var guideY = Math.Clamp(snapToNode ? Y(_hoveredPoint.Pwm, h) : _cursor.Y,
                    plotTop, plotBottom);
                var badgeTemp = snapToNode ? _hoveredPoint.Temperature : _hoverTemp;
                var badgePwm = snapToNode ? _hoveredPoint.Pwm : _hoverPwm;
                dc.DrawLine(_crossPen, new Point(guideX, plotTop), new Point(guideX, plotBottom));
                dc.DrawLine(_crossPen, new Point(plotLeft, guideY), new Point(plotRight, guideY));

                // Cached while the hovered °C / % pair (or the DPI) is unchanged: the 65 ms
                // pulse repaints reuse the same DirectWrite object per frame.
                var badgeText = $"{badgeTemp} C  |  {badgePwm}% PWM";
                if (_hoverBadge == null || badgeText != _hoverBadgeText ||
                    Math.Abs(pixelsPerDip - _hoverBadgePixelsPerDip) > 0.001)
                {
                    _hoverBadge = new FormattedText(
                        badgeText,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight, ConsolasTypeface, 11, NodeFillBrush, pixelsPerDip);
                    _hoverBadgeText = badgeText;
                    _hoverBadgePixelsPerDip = pixelsPerDip;
                }
                var text = _hoverBadge;
                var tx = Math.Clamp(guideX + 8, plotLeft + 2,
                    Math.Max(plotLeft + 2, plotRight - text.Width - 4));
                var ty = Math.Clamp(guideY - 18, plotTop + 2,
                    Math.Max(plotTop + 2, plotBottom - text.Height - 2));
                dc.DrawRectangle(HoverBadgeBoxBrush, _hoverBadgePen,
                    new Rect(tx - 3, ty - 2, text.Width + 6, text.Height + 4));
                dc.DrawText(text, new Point(tx, ty));
            }

            // Shared tick labels (identical text on both axes) and the two unit captions are
            // formatted once and reused by every render pass.
            for (var i = 0; i < _tickLabels.Length; i++)
            {
                var label = _tickLabels[i];
                dc.DrawText(label, new Point(X(Ticks[i], w) - label.Width / 2, h - PadBottom + 3));
                dc.DrawText(label, new Point(2, Y(Ticks[i], h) - label.Height / 2));
            }
            dc.DrawText(_yUnitLabel, new Point(2, 2));
            dc.DrawText(_xUnitLabel, new Point(w - PadRight - _xUnitLabel.Width, h - PadBottom - _xUnitLabel.Height - 2));
        }

        /// <summary>
        /// Rebuilds the accent-tinted pen/brush set only when the accent colour actually
        /// changes; every rebuild is frozen so the render thread never clones or marshals it.
        /// </summary>
        private void EnsureAccentResources(Color accent)
        {
            if (accent == _renderedAccent) return;

            _curveGlowPen = new Pen(new SolidColorBrush(Color.FromArgb(55, accent.R, accent.G, accent.B)), 6)
            {
                LineJoin = PenLineJoin.Round
            };
            _curveGlowPen.Freeze();
            _curveLinePen = new Pen(new SolidColorBrush(accent), 1.8) { LineJoin = PenLineJoin.Round };
            _curveLinePen.Freeze();
            _hoverRingPen = FrozenPen(Color.FromArgb(230, accent.R, accent.G, accent.B), 1.5);
            _liveGuidePen = new Pen(new SolidColorBrush(Color.FromArgb(95, accent.R, accent.G, accent.B)), 1)
            {
                DashStyle = GuideDash
            };
            _liveGuidePen.Freeze();
            _crossPen = new Pen(new SolidColorBrush(Color.FromArgb(150, accent.R, accent.G, accent.B)), 1)
            {
                DashStyle = CrossDash
            };
            _crossPen.Freeze();
            _hoverBadgePen = FrozenPen(Color.FromArgb(120, accent.R, accent.G, accent.B), 1.0);
            _liveAccentFillBrush = FrozenBrush(Color.FromArgb(230, accent.R, accent.G, accent.B));
            _renderedAccent = accent;
        }

        /// <summary>
        /// Formats the six shared tick labels and the two unit captions once per DPI: they are
        /// rebuilt only when the monitor's pixels-per-dip actually changes.
        /// </summary>
        private void EnsureTickLabels(double pixelsPerDip)
        {
            if (_tickLabels != null && Math.Abs(_labelPixelsPerDip - pixelsPerDip) < 0.001) return;
            _labelPixelsPerDip = pixelsPerDip;
            _tickLabels = new FormattedText[Ticks.Length];
            for (var i = 0; i < _tickLabels.Length; i++)
                _tickLabels[i] = new FormattedText(Ticks[i].ToString(CultureInfo.InvariantCulture),
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, ConsolasTypeface, 10,
                    TickLabelBrush, pixelsPerDip);
            _yUnitLabel = new FormattedText("PWM %", CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, ConsolasTypeface, 9, TickLabelBrush, pixelsPerDip);
            _xUnitLabel = new FormattedText("°C", CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, ConsolasTypeface, 9, TickLabelBrush, pixelsPerDip);
            // The hover badge shares the same DPI; force its rebuild on the next render pass.
            _hoverBadge = null;
            _hoverBadgeText = null;
        }

        private static SolidColorBrush FrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static Pen FrozenPen(Color color, double thickness)
        {
            var pen = new Pen(new SolidColorBrush(color), thickness);
            pen.Freeze();
            return pen;
        }

        private static DashStyle FrozenDash(double on, double off)
        {
            var style = new DashStyle(new DoubleCollection { on, off }, 0);
            style.Freeze();
            return style;
        }

        private static double X(double temperature, double width)
            => PadLeft + Math.Clamp(temperature, 0, 100) / 100.0 * (width - PadLeft - PadRight);

        private static double Y(double pwm, double height)
            => height - PadBottom - Math.Clamp(pwm, 0, 100) / 100.0 * (height - PadTop - PadBottom);

        private int TempFrom(double x) => (int)Math.Round(Math.Clamp(
            (x - PadLeft) / Math.Max(1, ActualWidth - PadLeft - PadRight), 0, 1) * 100);

        private int PwmFrom(double y) => (int)Math.Round(Math.Clamp(
            (ActualHeight - PadBottom - y) / Math.Max(1, ActualHeight - PadTop - PadBottom), 0, 1) * 100);

        private CurvePoint Nearest(Point position, double radius = 10)
        {
            CurvePoint best = null;
            // Squared-distance comparison: no Math.Sqrt, no Math.Pow per candidate point.
            var bestDistanceSq = radius * radius;
            foreach (var p in _snapshot)
            {
                var dx = X(p.Temperature, ActualWidth) - position.X;
                var dy = Y(p.Pwm, ActualHeight) - position.Y;
                var distanceSq = dx * dx + dy * dy;
                if (distanceSq < bestDistanceSq) { bestDistanceSq = distanceSq; best = p; }
            }
            return best;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (!IsEnabled) return;
            var position = e.GetPosition(this);
            var existing = Nearest(position, PointHitRadius);
            if (existing != null)
            {
                _pressedPoint = existing;
                _pressPosition = position;
                _draggingPoint = false;
                _hoveredPoint = existing;
                _pulsePhase = 0;
                StartPulse();
                CaptureMouse();
                ToolTip = "CLICK: edit point  |  HOLD + DRAG: move point";
                ToolTipService.SetShowDuration(this, 1200);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            if (_snapshot.Count < MaxPoints)
            {
                PointAdded?.Invoke(TempFrom(position.X), PwmFrom(position.Y));
                e.Handled = true;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!IsEnabled) return;
            _cursor = e.GetPosition(this);

            if (_pressedPoint != null)
            {
                var delta = _cursor - _pressPosition;
                if (!_draggingPoint && Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y) >= DragThreshold)
                    _draggingPoint = true;

                if (_draggingPoint)
                {
                    var dragTemperature = TempFrom(_cursor.X);
                    var dragPwm = PwmFrom(_cursor.Y);
                    _hasHover = true;
                    _hoverTemp = dragTemperature;
                    _hoverPwm = dragPwm;
                    _hoveredPoint = _pressedPoint;
                    HoverChanged?.Invoke(dragTemperature, dragPwm, true);
                    PointDragChanged?.Invoke(_pressedPoint, dragTemperature, dragPwm);
                    RefreshPoints();
                    ToolTip = $"{dragTemperature} °C / {dragPwm}% fan speed  |  RELEASE TO APPLY";
                    InvalidateVisual();
                    e.Handled = true;
                    return;
                }
            }

            // Only the actual X/Y plot area produces cursor status; axes and margins do not.
            var insidePlot = _cursor.X >= PadLeft && _cursor.X <= ActualWidth - PadRight &&
                             _cursor.Y >= PadTop && _cursor.Y <= ActualHeight - PadBottom;
            if (!insidePlot)
            {
                ClearHover();
                return;
            }

            _hasHover = true;
            _hoverTemp = TempFrom(_cursor.X);
            _hoverPwm = PwmFrom(_cursor.Y);

            var near = Nearest(_cursor, PointHitRadius);
            if (near != null)
            {
                _hoverTemp = near.Temperature;
                _hoverPwm = near.Pwm;
            }
            HoverChanged?.Invoke(_hoverTemp, _hoverPwm, true);

            if (!ReferenceEquals(_hoveredPoint, near))
            {
                _hoveredPoint = near;
                _pulsePhase = 0;
                if (near == null) _pulseTimer.Stop();
                else StartPulse();
            }
            ToolTip = near == null
                ? "CLICK: add point  |  RIGHT CLICK: remove point"
                : $"{near.Temperature} °C / {near.Pwm}% fan speed  |  CLICK: edit / HOLD + DRAG: move / WHEEL: ±1% (Shift ±5%)";
            ToolTipService.SetShowDuration(this, 1200);

            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (_pressedPoint == null) return;

            var position = e.GetPosition(this);
            var point = _pressedPoint;
            if (_draggingPoint)
            {
                var temperature = TempFrom(position.X);
                var pwm = PwmFrom(position.Y);
                PointDragCompleted?.Invoke(point, temperature, pwm);
                RefreshPoints();
            }
            else
            {
                PointEditRequested?.Invoke(point);
            }

            EndPress();
            e.Handled = true;
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            EndPress();
        }

        protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseRightButtonDown(e);
            if (!IsEnabled || _pressedPoint != null) return;
            var point = Nearest(e.GetPosition(this), PointHitRadius);
            if (point != null && _snapshot.Count > 2) PointRemoved?.Invoke(point);
        }

        /// <summary>Wheel over a hovered node changes only its PWM: ±1%, or ±5% with Shift.</summary>
        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!IsEnabled || _hoveredPoint == null || _draggingPoint || _pressedPoint != null) return;

            var step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 5 : 1;
            var delta = e.Delta > 0 ? step : e.Delta < 0 ? -step : 0;
            if (delta != 0)
            {
                var point = _hoveredPoint;
                var pwm = Math.Clamp(point.Pwm + delta, 0, 100);
                if (pwm != point.Pwm)
                {
                    PointWheelChanged?.Invoke(point, pwm);
                    _hoverTemp = point.Temperature;
                    _hoverPwm = point.Pwm;
                    _hasHover = true;
                    HoverChanged?.Invoke(_hoverTemp, _hoverPwm, true);
                    ToolTip = $"{_hoverTemp} °C / {_hoverPwm}% fan speed  |  " +
                              "CLICK: edit / HOLD + DRAG: move / WHEEL: ±1% (Shift ±5%)";
                    RefreshPoints();
                }
            }
            // A hovered node owns the wheel gesture: never scroll an outer container by accident.
            e.Handled = true;
            InvalidateVisual();
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            if (_pressedPoint != null) return; // captured drag continues outside the graph
            ClearHover();
        }

        private void EndPress()
        {
            var wasDragging = _draggingPoint;
            _pressedPoint = null;
            _draggingPoint = false;
            if (wasDragging && _hasHover && _hoveredPoint != null)
            {
                _hoverTemp = _hoveredPoint.Temperature;
                _hoverPwm = _hoveredPoint.Pwm;
                HoverChanged?.Invoke(_hoverTemp, _hoverPwm, true);
            }
            if (IsMouseCaptured) ReleaseMouseCapture();
            InvalidateVisual();
        }

        private void ClearHover()
        {
            if (!_hasHover && _hoveredPoint == null && ToolTip == null) return;
            _hasHover = false;
            _hoveredPoint = null;
            _pulseTimer.Stop();
            _pulsePhase = 0;
            ToolTip = null;
            HoverChanged?.Invoke(-1, -1, false);
            InvalidateVisual();
        }
    }
}

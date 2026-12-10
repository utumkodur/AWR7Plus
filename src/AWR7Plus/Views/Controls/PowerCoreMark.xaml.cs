using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AWR7Plus.Controls;

namespace AWR7Plus.Views.Controls
{
    /// <summary>
    /// Original hex/shield power-core emblem. The same geometry is used in the header, the
    /// FRONT EMBLEM zone preview and the tray icon so the visual identity stays consistent.
    /// </summary>
    public partial class PowerCoreMark : UserControl
    {
        /// <summary>Frozen default accent; the render thread never clones it.</summary>
        private static readonly Brush DefaultMarkBrush = FrozenBrush(System.Windows.Media.Color.FromRgb(0, 210, 255));

        public static readonly DependencyProperty MarkBrushProperty =
            DependencyProperty.Register(nameof(MarkBrush), typeof(Brush), typeof(PowerCoreMark),
                new PropertyMetadata(DefaultMarkBrush));

        public PowerCoreMark()
        {
            // Every instance renders the same four frozen shared geometries: no Geometry.Parse
            // per construction and no per-instance path data copies.
            ShieldGeometry = AppGeometry.PowerCoreShieldGeometry;
            InnerGeometry = AppGeometry.PowerCoreInnerGeometry;
            CoreGeometry = AppGeometry.PowerCoreCoreGeometry;
            AccentGeometry = AppGeometry.PowerCoreAccentsGeometry;
            InitializeComponent();
        }

        public Brush MarkBrush
        {
            get => (Brush)GetValue(MarkBrushProperty);
            set => SetValue(MarkBrushProperty, value);
        }

        public Geometry ShieldGeometry { get; }

        public Geometry InnerGeometry { get; }

        public Geometry CoreGeometry { get; }

        public Geometry AccentGeometry { get; }

        private static Brush FrozenBrush(System.Windows.Media.Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }
}

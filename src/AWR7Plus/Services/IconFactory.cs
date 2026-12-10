using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using AWR7Plus.Controls;

namespace AWR7Plus.Services
{
    /// <summary>Renders the in-app power-core glyph into a WinForms tray icon, recoloured per FRONT EMBLEM zone.</summary>
    public static class IconFactory
    {
        /// <summary>
        /// Renders the 32x32 power-core glyph into a tray icon. The returned icon OWNS its
        /// native handle: Icon.FromHandle only wraps the raw HICON without owning it, so the
        /// wrapper is cloned (the clone duplicates the handle in GDI) and the raw handle is
        /// destroyed immediately. Recolours no longer leak one HICON per call.
        /// </summary>
        public static System.Drawing.Icon Create(Color color)
        {
            var mark = new SolidColorBrush(color);
            mark.Freeze();

            var root = new Canvas { Width = 32, Height = 32, Background = Brushes.Transparent };

            // Frozen shared geometries: no Geometry.Parse on the recolour path.
            Add(root, AppGeometry.PowerCoreShieldGeometry, mark, null, 0, 0.22);
            Add(root, AppGeometry.PowerCoreShieldGeometry, null, mark, 1.2, 1.0);
            Add(root, AppGeometry.PowerCoreInnerGeometry, null, mark, 1.1, 0.9);
            Add(root, AppGeometry.PowerCoreCoreGeometry, mark, null, 0, 1.0);
            Add(root, AppGeometry.PowerCoreAccentsGeometry, null, mark, 0.9, 1.0);

            root.Measure(new Size(32, 32));
            root.Arrange(new Rect(0, 0, 32, 32));

            var bitmap = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            stream.Position = 0;
            using var drawingBitmap = new System.Drawing.Bitmap(stream);

            var rawHandle = drawingBitmap.GetHicon();
            try
            {
                // Clone duplicates the HICON in GDI (verified: the clone keeps a different,
                // self-owned handle), so destroying the raw handle is safe.
                using var wrapper = System.Drawing.Icon.FromHandle(rawHandle);
                return (System.Drawing.Icon)wrapper.Clone();
            }
            finally
            {
                DestroyIcon(rawHandle);
            }
        }

        /// <summary>Frees a native icon handle created by Bitmap.GetHicon().</summary>
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private static void Add(Canvas canvas, Geometry geometry, Brush fill, Brush stroke,
            double strokeThickness, double opacity)
        {
            var path = new System.Windows.Shapes.Path
            {
                Data = geometry,
                Fill = fill,
                Stroke = stroke,
                StrokeThickness = strokeThickness,
                Opacity = opacity
            };
            canvas.Children.Add(path);
        }
    }
}

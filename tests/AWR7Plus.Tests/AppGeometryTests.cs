using System;
using System.Windows;
using System.Windows.Media;
using AWR7Plus.Controls;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Guards the exact regression that broke THERMALS: Path.Data needs Geometry, and every
    /// hand-authored mini-language string must parse before XAML ever sees it.
    /// </summary>
    public sealed class AppGeometryTests
    {
        [Fact]
        public void CyberGlyphMiniLanguage_AllStringsParse()
        {
            var data = new[]
            {
                AppGeometry.CpuCyberGlyphPackage,
                AppGeometry.CpuCyberGlyphCore,
                AppGeometry.CpuCyberGlyphPins,
                AppGeometry.GpuCyberGlyphShroud,
                AppGeometry.GpuCyberGlyphConnector,
                AppGeometry.GpuCyberGlyphTurbines,
                AppGeometry.GpuCyberGlyphHubs,
                AppGeometry.ChassisPciCyberGlyphFrame,
                AppGeometry.ChassisPciCyberGlyphTraces,
                AppGeometry.ChassisPciCyberGlyphProbe,
                AppGeometry.MbCpuThermistorGlyph,
                AppGeometry.MbCpuThermistorBead,
                AppGeometry.MbCpuThermistorTraces,
                AppGeometry.MbPcieThermistorGlyph,
                AppGeometry.MbPcieThermistorPins,
                AppGeometry.MbPcieThermistorProbe,
                AppGeometry.TuningVoltGlyph,
                AppGeometry.TuningRatioGlyph,
                AppGeometry.TuningPowerGlyph
            };

            for (var i = 0; i < data.Length; i++)
            {
                var geometry = Geometry.Parse(data[i]);
                Assert.False(geometry.Bounds.IsEmpty, $"Glyph path {i} parsed to an empty geometry.");
            }
        }

        [Fact]
        public void TuningPowerGlyph_IsACentredPowerSymbol_WithItsRingGapAtTheTop()
        {
            // Regression: "M 12 2 A 7 7 0 1 1 7 15 ..." started its arc on the top edge and ended it far
            // off the intended circle, which produced an off-centre "C" with the gap at the upper-left.
            var geometry = AppGeometry.TuningPowerGlyphGeometry;
            var bounds = geometry.Bounds;
            const double halfStroke = 1.3 / 2;   // TuningView.xaml strokes the glyph with 1.3

            // Nothing is clipped by the 24 x 24 canvas the glyph is drawn in.
            Assert.True(bounds.Left - halfStroke > 1 && bounds.Right + halfStroke < 23,
                $"x extent {bounds.Left} .. {bounds.Right} leaves no stroke margin.");
            Assert.True(bounds.Top - halfStroke > 1 && bounds.Bottom + halfStroke < 23,
                $"y extent {bounds.Top} .. {bounds.Bottom} leaves no stroke margin.");

            // The ring is centred on the canvas (radius from its width, centre from its lowest point).
            var radius = bounds.Width / 2;
            var ringCentre = new Point((bounds.Left + bounds.Right) / 2, bounds.Bottom - radius);
            Assert.Equal(6.5, radius, 0.05);
            Assert.Equal(12, ringCentre.X, 0.05);
            Assert.Equal(12, ringCentre.Y, 0.05);

            var pen = new Pen(Brushes.Black, 0.5);
            Point OnRing(double degreesFromTop) => new(
                ringCentre.X + radius * Math.Sin(degreesFromTop * Math.PI / 180),
                ringCentre.Y - radius * Math.Cos(degreesFromTop * Math.PI / 180));

            // Open at the top (+-45 degrees), closed everywhere else around the ring.
            Assert.False(geometry.StrokeContains(pen, OnRing(-22.5)), "The ring must be open at the top.");
            Assert.False(geometry.StrokeContains(pen, OnRing(22.5)), "The ring must be open at the top.");
            foreach (var degrees in new[] { -60.0, -90, -135, 180, 135, 90, 60 })
                Assert.True(geometry.StrokeContains(pen, OnRing(degrees)), $"The ring is missing at {degrees} degrees.");

            // The stem runs up the centre line from inside the ring to above it.
            Assert.True(geometry.StrokeContains(pen, new Point(12, ringCentre.Y - 1)), "The stem must reach the ring centre.");
            Assert.True(geometry.StrokeContains(pen, new Point(12, bounds.Top + 0.2)), "The stem must sit on the centre line.");
            Assert.True(bounds.Top < ringCentre.Y - radius, "The stem must rise above the ring.");
        }

        [Fact]
        public void XamlFacingGeometryProperties_AreFrozenAndNonEmpty()
        {
            var geometries = new Geometry[]
            {
                AppGeometry.CpuCyberGlyph,
                AppGeometry.CpuCyberGlyphCoreGeometry,
                AppGeometry.CpuCyberGlyphPinsGeometry,
                AppGeometry.GpuCyberGlyph,
                AppGeometry.GpuCyberGlyphConnectorGeometry,
                AppGeometry.GpuCyberGlyphTurbinesGeometry,
                AppGeometry.GpuCyberGlyphHubsGeometry,
                AppGeometry.ChassisPciCyberGlyph,
                AppGeometry.ChassisPciCyberGlyphTracesGeometry,
                AppGeometry.ChassisPciCyberGlyphProbeGeometry,
                AppGeometry.MbCpuThermistorGlyphGeometry,
                AppGeometry.MbCpuThermistorBeadGeometry,
                AppGeometry.MbCpuThermistorTracesGeometry,
                AppGeometry.MbPcieThermistorGlyphGeometry,
                AppGeometry.MbPcieThermistorPinsGeometry,
                AppGeometry.MbPcieThermistorProbeGeometry,
                AppGeometry.TuningVoltGlyphGeometry,
                AppGeometry.TuningRatioGlyphGeometry,
                AppGeometry.TuningPowerGlyphGeometry
            };

            for (var i = 0; i < geometries.Length; i++)
            {
                Assert.NotNull(geometries[i]);
                Assert.True(geometries[i].IsFrozen, $"Geometry {i} must be frozen for shared XAML use.");
                Assert.False(geometries[i].Bounds.IsEmpty, $"Geometry {i} must have visible bounds.");
            }
        }

        [Fact]
        public void PowerCoreGeometryProperties_AreFrozenAndShared()
        {
            // IconFactory recolours the tray icon through these shared instances: they must be
            // parsed once, frozen and non-empty, so a recolour never re-parses path strings.
            var geometries = new Geometry[]
            {
                AppGeometry.PowerCoreShieldGeometry,
                AppGeometry.PowerCoreInnerGeometry,
                AppGeometry.PowerCoreCoreGeometry,
                AppGeometry.PowerCoreAccentsGeometry,
                AppGeometry.FanGlyphGeometry
            };
            var reRead = new Geometry[]
            {
                AppGeometry.PowerCoreShieldGeometry,
                AppGeometry.PowerCoreInnerGeometry,
                AppGeometry.PowerCoreCoreGeometry,
                AppGeometry.PowerCoreAccentsGeometry,
                AppGeometry.FanGlyphGeometry
            };

            for (var i = 0; i < geometries.Length; i++)
            {
                Assert.NotNull(geometries[i]);
                Assert.True(geometries[i].IsFrozen, $"Power Core geometry {i} must be frozen.");
                Assert.False(geometries[i].Bounds.IsEmpty, $"Power Core geometry {i} must have bounds.");
                // Stable shared instance: the tray icon path reads the same object every time.
                Assert.Same(geometries[i], reRead[i]);
            }
        }
    }
}

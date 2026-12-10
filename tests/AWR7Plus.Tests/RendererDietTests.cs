using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AWR7Plus.Models;
using AWR7Plus.ViewModels;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Source-level guards for the renderer diet and the System.Management removal. These
    /// follow the same idea as the XAML layout guards: a regression should fail at test time,
    /// not on a user's GPU on the LEDS tab.
    /// </summary>
    public sealed class RendererDietTests
    {
        private static string RepositoryRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "AWR7Plus.sln")))
                directory = directory.Parent;
            return directory?.FullName;
        }

        private static string ReadSource(string relativePath)
        {
            var root = RepositoryRoot();
            Assert.False(string.IsNullOrEmpty(root), "Repository root (AWR7Plus.sln) was not found.");
            var path = Path.Combine(root, relativePath);
            Assert.True(File.Exists(path), $"Missing source file: {path}");
            return File.ReadAllText(path);
        }

        [Fact]
        public void LedView_AndAioPumpMark_UseNoBlurEffectShaders()
        {
            // Every former offscreen blur is now a gradient or an opacity layer; a future edit
            // must not quietly reintroduce the shader passes on the LEDS tab. The check targets
            // the element itself so explanatory comments stay allowed.
            foreach (var relativePath in new[]
                     {
                         @"src\AWR7Plus\Views\LedView.xaml",
                         @"src\AWR7Plus\Views\Controls\AioPumpMark.xaml"
                     })
            {
                var xaml = ReadSource(relativePath);
                Assert.DoesNotContain("<BlurEffect", xaml, StringComparison.Ordinal);
            }
        }

        [Fact]
        public void LedView_GlowLayers_CollapseWhileTheZoneIsOff()
        {
            var xaml = ReadSource(@"src\AWR7Plus\Views\LedView.xaml");

            // Four glow layers (side band, ribs, front band, emblem halo) must carry an
            // Enabled=False collapse trigger so an OFF zone renders no bloom pixels at all.
            var zoneTriggers = CountOccurrences(xaml, "<DataTrigger Binding=\"{Binding Enabled}\" Value=\"False\">");
            var headTriggers = CountOccurrences(xaml,
                "<DataTrigger Binding=\"{Binding Zones[0].Enabled}\" Value=\"False\">");
            Assert.True(zoneTriggers >= 2,
                $"Side/rib glow layers need OFF collapse triggers, found {zoneTriggers}.");
            Assert.True(headTriggers >= 2,
                $"Front emblem glow layers need OFF collapse triggers, found {headTriggers}.");
        }

        [Fact]
        public void SensorService_AndWmiHardware_AreFreeOfSystemManagement()
        {
            // Every telemetry read is now either the cached CimSession or a user-mode native
            // API. System.Management must never come back into the hot paths.
            foreach (var relativePath in new[]
                     {
                         @"src\AWR7Plus\Services\SensorService.cs",
                         @"src\AWR7Plus\Services\WmiHardwareService.cs"
                     })
            {
                var source = ReadSource(relativePath);
                Assert.DoesNotContain("System.Management", source, StringComparison.Ordinal);
                Assert.DoesNotContain("ManagementObjectSearcher", source, StringComparison.Ordinal);
            }

            // And the package reference is gone from the project as well.
            var project = ReadSource(@"src\AWR7Plus\AWR7Plus.csproj");
            Assert.DoesNotContain("Include=\"System.Management\"", project, StringComparison.Ordinal);
        }

        [Fact]
        public void MiscInfoRow_UpdatesInPlace_AndSkipsIdenticalValues()
        {
            var row = new MiscInfoRow("Key:", "value-a");
            Assert.Equal("Key:", row.Key);
            Assert.Equal("value-a", row.Value);

            // Identical value: no notification, no change reported.
            Assert.False(row.SetValue("value-a"));

            // Changed value: in-place update reported to the bound read-only field.
            Assert.True(row.SetValue("value-b"));
            Assert.Equal("value-b", row.Value);

            // The one availability-dependent MISC row can also switch its key in place.
            Assert.True(row.SetKey("Error:"));
            Assert.Equal("Error:", row.Key);
            Assert.False(row.SetKey("Error:"));
        }

        [Fact]
        public void ZoneViewModel_ZoneBrush_IsFrozenCachedAndFollowsTheZoneColor()
        {
            var zone = new ZoneViewModel(LedZone.Left, _ => { }, _ => { });
            zone.Refresh(10, 200, 30, 5, true);

            var brush = zone.ZoneBrush;
            Assert.True(brush.IsFrozen, "The zone brush must be frozen for cross-thread reuse.");
            Assert.Equal(System.Windows.Media.Color.FromRgb(10, 200, 30), brush.Color);

            // Same instance until the colour actually changes: no per-binding brush churn.
            Assert.Same(brush, zone.ZoneBrush);

            // ZoneColor feeds the glow gradients and matches the brush exactly.
            Assert.Equal(brush.Color, zone.ZoneColor);

            // TransparentZoneColor: the zone hue with zero alpha, for clean gradient ends.
            Assert.Equal(System.Windows.Media.Color.FromArgb(0, 10, 200, 30), zone.TransparentZoneColor);

            // A recolour invalidates the cache; the next read serves a fresh frozen brush.
            // The recolour must also raise TransparentZoneColor: the gradient glow ends fade
            // in the zone hue and would otherwise keep the old colour until the next read.
            var raised = new List<string>();
            zone.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
            zone.Refresh(255, 0, 0, 5, true);
            Assert.Contains(nameof(ZoneViewModel.TransparentZoneColor), raised);
            Assert.Contains(nameof(ZoneViewModel.ZoneColor), raised);
            Assert.Contains(nameof(ZoneViewModel.ZoneBrush), raised);

            var recoloured = zone.ZoneBrush;
            Assert.NotSame(brush, recoloured);
            Assert.Equal(System.Windows.Media.Color.FromRgb(255, 0, 0), recoloured.Color);
            Assert.True(recoloured.IsFrozen);
            Assert.Equal(System.Windows.Media.Color.FromArgb(0, 255, 0, 0), zone.TransparentZoneColor);
        }

        [Fact]
        public void LedView_GradientEnds_FadeInTheZoneHue_AndTheEmblemHaloFollowsTheShield()
        {
            var xaml = ReadSource(@"src\AWR7Plus\Views\LedView.xaml");

            // Transparent-black gradient ends are gone: every fade-out uses the zone's own hue.
            Assert.DoesNotContain("\"#00000000\"", xaml, StringComparison.Ordinal);
            // Two ends per band (side + front), two per rib blade and the halo's outer stop.
            var transparentEnds = CountOccurrences(xaml, "{Binding Zones[0].TransparentZoneColor}") +
                                   CountOccurrences(xaml, "{Binding TransparentZoneColor}");
            Assert.True(transparentEnds >= 7,
                $"Expected the band, rib and halo gradient ends to use TransparentZoneColor, found {transparentEnds}.");

            // The emblem halo is shield-shaped (the same PowerCore silhouette, enlarged), not
            // a circular ellipse that drew a round shadow under the hexagon.
            Assert.Contains("AppGeometry.PowerCoreShieldGeometry", xaml, StringComparison.Ordinal);
            Assert.DoesNotContain("Width=\"236\"", xaml, StringComparison.Ordinal);
        }

        [Fact]
        public void PaletteColor_BrushIsFrozenAndCachedPerEntry()
        {
            foreach (var color in ColorPalette.Colors)
            {
                var brush = color.Brush;
                Assert.True(brush.IsFrozen, $"Palette brush for {color.Name} must be frozen.");
                Assert.Equal(System.Windows.Media.Color.FromRgb(color.R, color.G, color.B),
                    ((System.Windows.Media.SolidColorBrush)brush).Color);
                Assert.Same(brush, color.Brush);
            }
        }

        [Fact]
        public void FanTileTimingLabels_HavePlainLanguageToolTipsBoundFromViewModel()
        {
            var toolTips = new[]
            {
                FanEditorViewModel.HysteresisToolTip,
                FanEditorViewModel.SmoothingToolTip,
                FanEditorViewModel.FallRateToolTip
            };

            foreach (var toolTip in toolTips)
            {
                Assert.False(string.IsNullOrWhiteSpace(toolTip));
                foreach (var jargon in new[] { "slew", "PWM", "register", "WMI", "0x" })
                    Assert.DoesNotContain(jargon, toolTip, StringComparison.OrdinalIgnoreCase);
            }

            var xaml = ReadSource(@"src\AWR7Plus\Views\FanTileControl.xaml");
            foreach (var name in new[] { "HysteresisToolTip", "SmoothingToolTip", "FallRateToolTip" })
            {
                var binding = "{x:Static vm:FanEditorViewModel." + name + "}";
                Assert.True(CountOccurrences(xaml, binding) >= 2,
                    $"FanTileControl.xaml must bind both ToolTip and HelpText to {name}.");
            }
        }

        private static int CountOccurrences(string text, string token)
            => text.Split(new[] { token }, StringSplitOptions.None).Length - 1;
    }
}

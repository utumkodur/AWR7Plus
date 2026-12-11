using System;
using System.IO;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Source-level guards for the CPU TEST window shell. The dialog must keep its zoom-to-fit
    /// LayoutTransform, a real resize border, readable metric tiles and every UIAutomation name.
    /// The two row checks lock the original defects: an errors strip that covered the status text
    /// and a CLOSE button that landed in the middle of the RESULTS card.
    /// </summary>
    public sealed class CpuTestWindowXamlTests
    {
        private static string ReadWindowXaml()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "AWR7Plus.sln")))
                directory = directory.Parent;

            Assert.NotNull(directory);
            var path = Path.Combine(directory.FullName, @"src\AWR7Plus\Views\CpuTestWindow.xaml");
            Assert.True(File.Exists(path), $"Missing XAML: {path}");
            return File.ReadAllText(path);
        }

        /// <summary>Returns the start tag of the last <paramref name="elementStart"/> before a marker.</summary>
        private static string StartTagBefore(string xaml, string marker, string elementStart)
        {
            var markerIndex = xaml.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(markerIndex > 0, $"Marker not found: {marker}");
            var startIndex = xaml.LastIndexOf(elementStart, markerIndex, StringComparison.Ordinal);
            Assert.True(startIndex >= 0, $"No {elementStart} start tag before: {marker}");
            return xaml.Substring(startIndex, markerIndex - startIndex);
        }

        [Fact]
        public void Window_UsesZoomToFitScalingAndARealResizeBorder()
        {
            var xaml = ReadWindowXaml();

            Assert.Contains("<ScaleTransform x:Name=\"RootScale\"", xaml, StringComparison.Ordinal);
            Assert.Contains("<shell:WindowChrome", xaml, StringComparison.Ordinal);
            Assert.Contains("ResizeBorderThickness=\"6\"", xaml, StringComparison.Ordinal);
            Assert.Contains("Width=\"1220\"", xaml, StringComparison.Ordinal);
            Assert.Contains("Height=\"860\"", xaml, StringComparison.Ordinal);
            Assert.Contains("MinWidth=\"1050\"", xaml, StringComparison.Ordinal);
            Assert.Contains("MinHeight=\"710\"", xaml, StringComparison.Ordinal);

            // The old fixed 980x720 frame must not come back.
            Assert.DoesNotContain("Width=\"980\"", xaml, StringComparison.Ordinal);
            Assert.DoesNotContain("Height=\"720\"", xaml, StringComparison.Ordinal);
        }

        [Fact]
        public void Window_KeepsEveryAutomationName()
        {
            var xaml = ReadWindowXaml();

            foreach (var name in new[]
                     {
                         "CPU test mode",
                         "CPU test instruction set",
                         "CPU test threads",
                         "CPU test duration",
                         "CPU test priority",
                         "CPU test status",
                         "CPU test errors",
                         "Start CPU test",
                         "Stop CPU test",
                         "Close CPU test"
                     })
            {
                Assert.Contains($"automation:AutomationProperties.Name=\"{name}\"", xaml, StringComparison.Ordinal);
            }
        }

        [Fact]
        public void Window_ShowsAllSixMetricTiles()
        {
            var xaml = ReadWindowXaml();

            foreach (var label in new[]
                     {
                         "CPU LOAD",
                         "EFFECTIVE CLOCK",
                         "PACKAGE TEMP",
                         "SCORE",
                         "ITERATIONS",
                         "AVG CLOCK"
                     })
            {
                Assert.Contains(label, xaml, StringComparison.Ordinal);
            }

            // The score used to be dead view-model data that no element bound.
            Assert.Contains("Text=\"{Binding ScoreText}\"", xaml, StringComparison.Ordinal);
            Assert.Contains("Text=\"{Binding IterationsText}\"", xaml, StringComparison.Ordinal);
            Assert.Contains("Text=\"{Binding AvgClockText}\"", xaml, StringComparison.Ordinal);
        }

        [Fact]
        public void ErrorsStrip_HasItsOwnGridRow_AndNoLongerCoversTheStatus()
        {
            var xaml = ReadWindowXaml();
            var errorsBorder = StartTagBefore(xaml, "Text=\"{Binding ErrorText}\"", "<Border");
            Assert.Contains("Grid.Row=\"4\"", errorsBorder, StringComparison.Ordinal);
        }

        [Fact]
        public void CloseButton_IsAnchoredInTheFooterRowAndRightAligned()
        {
            var xaml = ReadWindowXaml();
            var closeButton = StartTagBefore(xaml, "automation:AutomationProperties.Name=\"Close CPU test\"", "<Button");
            Assert.Contains("Grid.Row=\"2\"", closeButton, StringComparison.Ordinal);
            Assert.Contains("HorizontalAlignment=\"Right\"", closeButton, StringComparison.Ordinal);
        }

        [Fact]
        public void ConfigurationControls_UseTheFriendlyLabelConverter()
        {
            var xaml = ReadWindowXaml();

            Assert.Contains("CpuTestOptionConverter x:Key=\"CpuTestOption\"", xaml, StringComparison.Ordinal);
            Assert.Contains("ItemsSource=\"{Binding ThreadOptions}\"", xaml, StringComparison.Ordinal);
            Assert.Contains("ItemsSource=\"{Binding DurationPresets}\"", xaml, StringComparison.Ordinal);

            var occurrences = CountOccurrences(xaml, "Converter={StaticResource CpuTestOption}");
            // MODE, INSTR SET, DURATION and PRIORITY each carry an ItemTemplate.
            Assert.True(occurrences >= 4, $"Expected at least 4 friendly-label templates, found {occurrences}.");
        }

        private static int CountOccurrences(string text, string needle)
        {
            var count = 0;
            var index = 0;
            while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += needle.Length;
            }

            return count;
        }

        [Fact]
        public void ProgressBar_UsesTheAccentTechStyle()
        {
            var xaml = ReadWindowXaml();

            Assert.Contains("<Style x:Key=\"TechProgress\" TargetType=\"ProgressBar\">", xaml, StringComparison.Ordinal);
            Assert.Contains("Style=\"{StaticResource TechProgress}\"", xaml, StringComparison.Ordinal);
            Assert.Contains("x:Name=\"PART_Indicator\"", xaml, StringComparison.Ordinal);
        }
    }
}
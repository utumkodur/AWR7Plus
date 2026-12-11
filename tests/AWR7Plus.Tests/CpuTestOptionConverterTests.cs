using System;
using System.Globalization;
using System.Windows.Data;
using AWR7Plus.Models;
using AWR7Plus.Views;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Guards the CPU TEST combo-box labels: the UI shows plain English while the bound values
    /// stay typed enums/ints, so the stress engine never receives a display string.
    /// </summary>
    public sealed class CpuTestOptionConverterTests
    {
        private static string ConvertLabel(object value)
        {
            var converter = new CpuTestOptionConverter();
            return (string)converter.Convert(value, typeof(string), null, CultureInfo.InvariantCulture);
        }

        [Fact]
        public void Modes_AreHumanReadable()
        {
            Assert.Equal("Benchmark - single core", ConvertLabel(CpuTestMode.BenchmarkSingleCore));
            Assert.Equal("Benchmark - multi-core", ConvertLabel(CpuTestMode.BenchmarkMultiCore));
            Assert.Equal("Stress - CPU only", ConvertLabel(CpuTestMode.StressCpu));
            Assert.Equal("Stress - CPU + memory", ConvertLabel(CpuTestMode.StressCpuMemory));
        }

        [Fact]
        public void InstructionSets_AreHumanReadable()
        {
            Assert.Equal("Scalar (x86)", ConvertLabel(CpuTestInstructionSet.Scalar));
            Assert.Equal("SSE4.2", ConvertLabel(CpuTestInstructionSet.Sse42));
            Assert.Equal("AVX2 + FMA3", ConvertLabel(CpuTestInstructionSet.Avx2Fma3));
            Assert.Equal("AVX2 + FMA3 (heavy)", ConvertLabel(CpuTestInstructionSet.HeavyAvx2Fma3));
        }

        [Fact]
        public void Priorities_AreHumanReadable()
        {
            Assert.Equal("Below normal", ConvertLabel(CpuTestPriority.BelowNormal));
            Assert.Equal("Normal", ConvertLabel(CpuTestPriority.Normal));
            Assert.Equal("Above normal", ConvertLabel(CpuTestPriority.AboveNormal));
            Assert.Equal("High", ConvertLabel(CpuTestPriority.High));
        }

        [Fact]
        public void DurationPresets_ShowUnitsAndInfinite()
        {
            Assert.Equal("Infinite (until stopped)", ConvertLabel(0));
            Assert.Equal("1 minute", ConvertLabel(1));
            Assert.Equal("5 minutes", ConvertLabel(5));
            Assert.Equal("60 minutes", ConvertLabel(60));
        }

        [Fact]
        public void UnknownValues_FallBackToToString()
        {
            Assert.Equal("42", ConvertLabel((long)42));
            Assert.Equal(string.Empty, ConvertLabel(null));
        }

        [Fact]
        public void ConvertBack_IsANoOp()
        {
            var converter = new CpuTestOptionConverter();
            Assert.Same(Binding.DoNothing, converter.ConvertBack("Normal", typeof(CpuTestPriority), null, CultureInfo.InvariantCulture));
        }
    }
}

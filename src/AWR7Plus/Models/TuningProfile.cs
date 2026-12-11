using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AWR7Plus.Models
{
    /// <summary>
    /// FIVR voltage mode: Adaptive applies a signed offset to the processor's own SVID curve;
    /// StaticOverride drives a fixed voltage target instead.
    /// </summary>
    public enum FivrMode
    {
        Adaptive,
        StaticOverride
    }

    /// <summary>
    /// Persisted TUNING (PawnIO overclocking) profile: FIVR voltage offsets, turbo/ring ratios,
    /// package power limits, TCC Activation Offset, Speed Shift EPP and BD PROCHOT. Stored under
    /// profiles\tuning\*.json through the shared ProfileStore. Every value is clamped on load and
    /// on apply so a hand-edited JSON file can never write an out-of-range MSR value.
    /// </summary>
    public sealed class TuningProfile
    {
        // Clamp ranges (mV / A / W / ratio / °C). Matches PawnIoOcService and the TUNING card ranges.
        public const double MinIaOffsetMv = -250.0;
        public const double MaxIaOffsetMv = 100.0;
        public const double MinRingOffsetMv = -250.0;
        public const double MaxRingOffsetMv = 100.0;
        public const double MinGtOffsetMv = -150.0;
        public const double MaxGtOffsetMv = 50.0;
        public const double MinTargetMv = 0.0;
        public const double MaxTargetMv = 2000.0;
        public const double MinIccMaxA = 50.0;
        public const double MaxIccMaxA = 255.75;
        /// <summary>
        /// Profile default for IccMax: the largest value the OC Mailbox field can encode. The
        /// former 100 A default sat far below the stock limit of 6-core parts such as the
        /// i7-8700K and caused premature EDP / current-limit throttling after RESET DEFAULTS.
        /// </summary>
        public const double DefaultIccMaxA = 255.75;
        public const int MinRatio = 8;
        public const int MaxRatio = 53;
        /// <summary>
        /// AVX2 negative ratio offset: a 5-bit OC Mailbox field (data bits [9:5]), hence 0..31.
        /// Desktop Coffee Lake (i7-8700K) has no AVX-512, so the neighbouring AVX-512 field
        /// (bits [4:0]) is never written non-zero; see <see cref="PawnIoOcService"/>.
        /// </summary>
        public const int MinAvx2Offset = 0;
        public const int MaxAvx2Offset = 31;
        /// <summary>
        /// TCC Activation Offset in °C: a 4-bit field (MSR 0x1A2 bits [27:24]) on Coffee Lake,
        /// hence 0..15. The CPU throttles at TjMax minus this offset; 0 (the default, also used by
        /// RESET DEFAULTS) keeps the factory throttle point.
        /// </summary>
        public const int MinTccActivationOffset = 0;
        public const int MaxTccActivationOffset = 15;
        public const double MinPl1W = 25.0;
        public const double MaxPl1W = 250.0;
        public const double MinPl2W = 25.0;
        public const double MaxPl2W = 300.0;
        public const int MinTauSec = 1;
        public const int MaxTauSec = 128;
        public const int MinEpp = 0;
        public const int MaxEpp = 255;
        public const int CoreCount = 6;

        public string Name { get; set; } = "New tuning profile";
        public DateTime SavedAt { get; set; } = DateTime.Now;

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public FivrMode FivrMode { get; set; } = FivrMode.Adaptive;

        public double IaCoreOffsetMv { get; set; }
        public double IaCoreTargetMv { get; set; }
        public double RingOffsetMv { get; set; }
        public double GtOffsetMv { get; set; }
        public double IccMaxA { get; set; } = DefaultIccMaxA;

        /// <summary>Per-active-core turbo multipliers, index 0 = 1-core .. index 5 = 6-core.</summary>
        public int[] TurboRatios { get; set; } = DefaultTurboRatios();

        public int RingMaxRatio { get; set; } = 42;
        public int RingMinRatio { get; set; } = 8;
        public int Avx2NegativeOffset { get; set; }

        public double Pl1W { get; set; } = 95.0;
        public double Pl2W { get; set; } = 130.0;
        public bool Pl1Enabled { get; set; } = true;
        public bool Pl2Enabled { get; set; } = true;
        public int TauSec { get; set; } = 28;
        public int TccActivationOffset { get; set; }

        public int Epp { get; set; } = 128;
        public bool BdProchot { get; set; } = true;
        public bool ReapplyOnResume { get; set; }

        /// <summary>
        /// True (the default, also for older profile files without the field) lets AWR7+ switch the
        /// optional PawnIO backend ON for this profile: a TUNING profile can only be written through
        /// PawnIO, so it is unusable while the driver is off. Set false in the JSON to keep the
        /// driver closed for this profile; the startup apply is then skipped instead of opening it.
        /// </summary>
        public bool AutoEnablePawnIo { get; set; } = true;

        /// <summary>Conservative stock-like i7-8700K ratios used by RESET DEFAULTS and a fresh profile.</summary>
        public static int[] DefaultTurboRatios() => new[] { 47, 47, 46, 46, 45, 45 };

        public static TuningProfile CreateDefaults(string name = null)
        {
            var profile = new TuningProfile { Name = string.IsNullOrWhiteSpace(name) ? "TUNING DEFAULTS" : name.Trim() };
            Normalize(profile);
            return profile;
        }

        /// <summary>Clamps every field into its documented range, in place.</summary>
        public static void Normalize(TuningProfile profile)
        {
            if (profile == null) return;
            profile.IaCoreOffsetMv = Clamp(profile.IaCoreOffsetMv, MinIaOffsetMv, MaxIaOffsetMv);
            profile.IaCoreTargetMv = Clamp(profile.IaCoreTargetMv, MinTargetMv, MaxTargetMv);
            profile.RingOffsetMv = Clamp(profile.RingOffsetMv, MinRingOffsetMv, MaxRingOffsetMv);
            profile.GtOffsetMv = Clamp(profile.GtOffsetMv, MinGtOffsetMv, MaxGtOffsetMv);
            profile.IccMaxA = Clamp(profile.IccMaxA, MinIccMaxA, MaxIccMaxA);
            profile.TurboRatios = NormalizeRatios(profile.TurboRatios);
            profile.RingMaxRatio = ClampInt(profile.RingMaxRatio, MinRatio, MaxRatio);
            profile.RingMinRatio = ClampInt(profile.RingMinRatio, MinRatio, MaxRatio);
            profile.Avx2NegativeOffset = ClampInt(profile.Avx2NegativeOffset, MinAvx2Offset, MaxAvx2Offset);
            profile.TccActivationOffset = ClampInt(profile.TccActivationOffset, MinTccActivationOffset, MaxTccActivationOffset);
            profile.Pl1W = Clamp(profile.Pl1W, MinPl1W, MaxPl1W);
            profile.Pl2W = Clamp(profile.Pl2W, MinPl2W, MaxPl2W);
            profile.TauSec = ClampInt(profile.TauSec, MinTauSec, MaxTauSec);
            profile.Epp = ClampInt(profile.Epp, MinEpp, MaxEpp);
        }

        private static int[] NormalizeRatios(int[] ratios)
        {
            var result = new int[CoreCount];
            if (ratios == null) return DefaultTurboRatios();
            for (var i = 0; i < CoreCount; i++)
                result[i] = ClampInt(i < ratios.Length ? ratios[i] : DefaultTurboRatios()[i], MinRatio, MaxRatio);
            return result;
        }

        public TuningProfile Clone()
        {
            var clone = (TuningProfile)MemberwiseClone();
            clone.TurboRatios = (int[])TurboRatios.Clone();
            return clone;
        }

        private static double Clamp(double value, double min, double max)
            => double.IsFinite(value) ? Math.Clamp(value, min, max) : min;

        private static int ClampInt(int value, int min, int max) => Math.Clamp(value, min, max);
    }
}

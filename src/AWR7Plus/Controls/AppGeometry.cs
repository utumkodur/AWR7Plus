using System.Windows.Media;

namespace AWR7Plus.Controls
{
    /// <summary>
    /// Original, hand-authored vector glyph used by the in-app header, the FRONT EMBLEM zone and
    /// the tray icon. It is a generic geometric power-core shield; no vendor artwork is copied.
    /// Coordinate space: 32 x 32.
    /// </summary>
    public static class AppGeometry
    {
        public const string PowerCoreShield =
            "M 16 2 L 28 9 L 28 22 L 16 30 L 4 22 L 4 9 Z";

        public const string PowerCoreInner =
            "M 16 7 L 23.5 11.75 L 23.5 19.25 L 16 25 L 8.5 19.25 L 8.5 11.75 Z";

        public const string PowerCoreCore =
            "M 16 11 L 20.5 16 L 16 21 L 11.5 16 Z";

        public const string PowerCoreAccents =
            "M 16 7 L 16 11 M 8.5 16 L 11.5 16 M 20.5 16 L 23.5 16 M 16 21 L 16 25";

        public const string FanGlyph =
            "M 16 2 C 24 2 30 8 30 16 C 30 24 24 30 16 30 C 8 30 2 24 2 16 C 2 8 8 2 16 2 Z " +
            "M 16 12 C 18 12 20 14 20 16 C 20 18 18 20 16 20 C 14 20 12 18 12 16 C 12 14 14 12 16 12 Z";

        // ------------------------------------------------------------------------------------
        // Original 24x24 cyber-HUD glyphs for the THERMALS sensor strip. Same chamfered shield
        // language as PowerCoreMark/AioPumpMark; no vendor artwork is reproduced.
        // ------------------------------------------------------------------------------------

        /// <summary>CPU: chamfered IC package with substrate pins.</summary>
        public const string CpuCyberGlyphPackage =
            "M 7 5 L 17 5 L 19 7 L 19 17 L 17 19 L 7 19 L 5 17 L 5 7 Z";

        /// <summary>CPU: alien-diamond silicon core, filled with the live accent.</summary>
        public const string CpuCyberGlyphCore =
            "M 12 8 L 16 12 L 12 16 L 8 12 Z";

        /// <summary>CPU: precision pin leads on all four sides.</summary>
        public const string CpuCyberGlyphPins =
            "M 9 2 V 5 M 12 2 V 5 M 15 2 V 5 M 9 19 V 22 M 12 19 V 22 M 15 19 V 22 " +
            "M 2 9 H 5 M 2 12 H 5 M 2 15 H 5 M 19 9 H 22 M 19 12 H 22 M 19 15 H 22";

        /// <summary>GPU: chamfered dual-slot shroud with rear I/O bracket lip.</summary>
        public const string GpuCyberGlyphShroud =
            "M 2 5 H 4 V 18 M 4 7 H 20 L 22 9 V 15 L 20 17 H 4 Z";

        /// <summary>GPU: PCIe x16 gold-finger edge connector notch.</summary>
        public const string GpuCyberGlyphConnector =
            "M 7 17 V 19.5 H 15 V 17 M 17 17 V 19.5 H 19 V 17";

        /// <summary>GPU: dual turbine shroud rings.</summary>
        public const string GpuCyberGlyphTurbines =
            "M 6.4 12 A 3.1 3.1 0 1 1 12.6 12 A 3.1 3.1 0 1 1 6.4 12 Z " +
            "M 13.4 12 A 3.1 3.1 0 1 1 19.6 12 A 3.1 3.1 0 1 1 13.4 12 Z";

        /// <summary>GPU: accent rotor hubs at the turbine centres.</summary>
        public const string GpuCyberGlyphHubs =
            "M 8.6 12 A 0.9 0.9 0 1 1 10.4 12 A 0.9 0.9 0 1 1 8.6 12 Z " +
            "M 15.6 12 A 0.9 0.9 0 1 1 17.4 12 A 0.9 0.9 0 1 1 15.6 12 Z";

        /// <summary>Chassis/PCIe: angled expansion slot and chassis rib frame.</summary>
        public const string ChassisPciCyberGlyphFrame =
            "M 3 4 H 6 V 20 H 3 M 6 7 H 19 L 21 9 V 15 L 19 17 H 6";

        /// <summary>Chassis/PCIe: slot trace lines.</summary>
        public const string ChassisPciCyberGlyphTraces =
            "M 9 10 H 13 M 9 14 H 13";

        /// <summary>Chassis/PCIe: internal thermal probe diamond node.</summary>
        public const string ChassisPciCyberGlyphProbe =
            "M 16.5 9.5 L 19 12 L 16.5 14.5 L 14 12 Z";

        // ------------------------------------------------------------------------------------
        // Honest motherboard-thermistor glyphs. These are deliberately PCB sensor nodes and
        // slot probes - NOT a CPU chip and NOT a dual-fan graphics card - so nobody mistakes a
        // motherboard thermistor for a CPU/GPU die reading.
        // ------------------------------------------------------------------------------------

        /// <summary>MB CPU zone: small PCB sensor land (chamfered pad, no CPU pins/die).</summary>
        public const string MbCpuThermistorGlyph =
            "M 6 6 L 16 6 L 18 8 L 18 16 L 16 18 L 8 18 L 6 16 Z";

        /// <summary>MB CPU zone: round thermistor bead at the centre of the pad.</summary>
        public const string MbCpuThermistorBead =
            "M 12 8.5 A 3.5 3.5 0 1 0 12 15.5 A 3.5 3.5 0 1 0 12 8.5 Z";

        /// <summary>MB CPU zone: short PCB traces leaving the pad on both sides.</summary>
        public const string MbCpuThermistorTraces =
            "M 2 8 H 6 M 2 12 H 6 M 2 16 H 6 M 18 8 H 22 M 18 12 H 22 M 18 16 H 22";

        /// <summary>MB GPU zone: long PCIe slot rail outline.</summary>
        public const string MbPcieThermistorGlyph =
            "M 3 7 H 21 V 16 H 3 Z";

        /// <summary>MB GPU zone: vertical PCIe contact fingers inside the slot.</summary>
        public const string MbPcieThermistorPins =
            "M 5 9 V 14 M 7.5 9 V 14 M 10 9 V 14 M 12.5 9 V 14 M 15 9 V 14 M 17.5 9 V 14";

        /// <summary>MB GPU zone: probe diamond seated above the slot (a sensor, not a GPU card).</summary>
        public const string MbPcieThermistorProbe =
            "M 18.5 2 L 21 4.5 L 18.5 7 L 16 4.5 Z";

        // ------------------------------------------------------------------------------------
        // Original 24x24 cyber-HUD glyphs for the TUNING tab (optional PawnIO overclocking).
        // Same chamfered language as the THERMALS strip; no vendor artwork is reproduced.
        // ------------------------------------------------------------------------------------

        /// <summary>FIVR voltage: lightning bolt.</summary>
        public const string TuningVoltGlyph =
            "M 13 2 L 7 13 L 11 13 L 9 22 L 19 9 L 14 9 L 17 2 Z";

        /// <summary>Clock ratios: gauge ring with a single needle.</summary>
        public const string TuningRatioGlyph =
            "M 12 4 A 8 8 0 1 0 12 20 A 8 8 0 1 0 12 4 Z M 12 7 L 12 12 L 16 14";

        /// <summary>
        /// Power limits: IEC power symbol. The r = 6.5 ring is centred on the 24 x 24 canvas and open at
        /// the top; both arc endpoints lie on the ring, symmetrically 4.6 units either side of the centre
        /// line, and the stem rises 2 units above the ring. The whole glyph keeps a 2.8-unit margin for
        /// the 1.3 stroke, so nothing is clipped by the Viewbox.
        /// </summary>
        public const string TuningPowerGlyph =
            "M 12 3.5 L 12 11 M 7.4 7.4 A 6.5 6.5 0 1 0 16.6 7.4";

        // Path.Data is Geometry-typed: {x:Static} must return Geometry, never a raw string.
        // Geometry.Parse is applied once here, then frozen so the shared instances are safe to
        // reuse across all THERMALS views and theme reloads.
        private static Geometry CreateGeometry(string pathData)
        {
            var geometry = Geometry.Parse(pathData);
            geometry.Freeze();
            return geometry;
        }

        /// <summary>CPU glyph outline (frozen Geometry for XAML Path.Data).</summary>
        public static Geometry CpuCyberGlyph { get; } = CreateGeometry(CpuCyberGlyphPackage);

        /// <summary>CPU glyph filled silicon core.</summary>
        public static Geometry CpuCyberGlyphCoreGeometry { get; } = CreateGeometry(CpuCyberGlyphCore);

        /// <summary>CPU glyph substrate pins.</summary>
        public static Geometry CpuCyberGlyphPinsGeometry { get; } = CreateGeometry(CpuCyberGlyphPins);

        /// <summary>GPU glyph shroud outline.</summary>
        public static Geometry GpuCyberGlyph { get; } = CreateGeometry(GpuCyberGlyphShroud);

        /// <summary>GPU glyph PCIe connector notch.</summary>
        public static Geometry GpuCyberGlyphConnectorGeometry { get; } = CreateGeometry(GpuCyberGlyphConnector);

        /// <summary>GPU glyph dual turbine rings.</summary>
        public static Geometry GpuCyberGlyphTurbinesGeometry { get; } = CreateGeometry(GpuCyberGlyphTurbines);

        /// <summary>GPU glyph rotor hubs.</summary>
        public static Geometry GpuCyberGlyphHubsGeometry { get; } = CreateGeometry(GpuCyberGlyphHubs);

        /// <summary>Chassis/PCIe glyph frame outline.</summary>
        public static Geometry ChassisPciCyberGlyph { get; } = CreateGeometry(ChassisPciCyberGlyphFrame);

        /// <summary>Chassis/PCIe glyph slot traces.</summary>
        public static Geometry ChassisPciCyberGlyphTracesGeometry { get; } = CreateGeometry(ChassisPciCyberGlyphTraces);

        /// <summary>Chassis/PCIe glyph thermal probe node.</summary>
        public static Geometry ChassisPciCyberGlyphProbeGeometry { get; } = CreateGeometry(ChassisPciCyberGlyphProbe);

        /// <summary>MB CPU zone thermistor PCB land.</summary>
        public static Geometry MbCpuThermistorGlyphGeometry { get; } = CreateGeometry(MbCpuThermistorGlyph);

        /// <summary>MB CPU zone thermistor bead.</summary>
        public static Geometry MbCpuThermistorBeadGeometry { get; } = CreateGeometry(MbCpuThermistorBead);

        /// <summary>MB CPU zone PCB traces.</summary>
        public static Geometry MbCpuThermistorTracesGeometry { get; } = CreateGeometry(MbCpuThermistorTraces);

        /// <summary>MB GPU zone PCIe slot rail.</summary>
        public static Geometry MbPcieThermistorGlyphGeometry { get; } = CreateGeometry(MbPcieThermistorGlyph);

        /// <summary>MB GPU zone PCIe contact fingers.</summary>
        public static Geometry MbPcieThermistorPinsGeometry { get; } = CreateGeometry(MbPcieThermistorPins);

        /// <summary>MB GPU zone slot probe diamond.</summary>
        public static Geometry MbPcieThermistorProbeGeometry { get; } = CreateGeometry(MbPcieThermistorProbe);

        /// <summary>TUNING FIVR voltage bolt.</summary>
        public static Geometry TuningVoltGlyphGeometry { get; } = CreateGeometry(TuningVoltGlyph);

        /// <summary>TUNING clock-ratio gauge.</summary>
        public static Geometry TuningRatioGlyphGeometry { get; } = CreateGeometry(TuningRatioGlyph);

        /// <summary>TUNING power-limit symbol.</summary>
        public static Geometry TuningPowerGlyphGeometry { get; } = CreateGeometry(TuningPowerGlyph);

        // Power Core glyphs (tray icon + header mark), parsed and frozen once. IconFactory used
        // to Geometry.Parse these five strings on every tray icon recolour; the frozen shared
        // instances make the regeneration a pure colour swap.
        /// <summary>Power Core shield outline.</summary>
        public static Geometry PowerCoreShieldGeometry { get; } = CreateGeometry(PowerCoreShield);

        /// <summary>Power Core inner frame.</summary>
        public static Geometry PowerCoreInnerGeometry { get; } = CreateGeometry(PowerCoreInner);

        /// <summary>Power Core centre diamond.</summary>
        public static Geometry PowerCoreCoreGeometry { get; } = CreateGeometry(PowerCoreCore);

        /// <summary>Power Core accent notches.</summary>
        public static Geometry PowerCoreAccentsGeometry { get; } = CreateGeometry(PowerCoreAccents);

        /// <summary>Generic fan glyph used by fan-related artwork.</summary>
        public static Geometry FanGlyphGeometry { get; } = CreateGeometry(FanGlyph);
    }
}

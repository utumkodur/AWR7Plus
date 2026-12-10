using System.Collections.Generic;
using System.Windows.Media;

namespace AWR7Plus.Models
{
    public sealed class PaletteColor
    {
        public string Name { get; set; }
        public byte R { get; set; }
        public byte G { get; set; }
        public byte B { get; set; }
        public string Hex => $"#{R:X2}{G:X2}{B:X2}";
        public string Rgb => $"R={R}  G={G}  B={B}";
        public string ToolTip => IsCustom
            ? "Open the themed AWR7+ color picker for a custom color"
            : $"{Name}\nHEX: {Hex}\n{Rgb}";
        public bool DarkText => (0.299 * R + 0.587 * G + 0.114 * B) > 150;
        public bool IsCustom { get; set; }

        // Palette entries are populated once at startup and never recoloured in place, so
        // the swatch brush is created (and frozen) on first read and reused by every render.
        private Brush _brush;

        /// <summary>Frozen shared swatch brush; freezable across threads and render passes.</summary>
        public Brush Brush
        {
            get
            {
                if (_brush != null) return _brush;
                var brush = new SolidColorBrush(Color.FromRgb(R, G, B));
                brush.Freeze();
                return _brush = brush;
            }
        }
    }

    /// <summary>Shared palette for the LED grid and the tray menu. No black / OFF entry.</summary>
    public static class ColorPalette
    {
        public static readonly IReadOnlyList<PaletteColor> Colors = new List<PaletteColor>
        {
            new PaletteColor { Name = "Alien Green", R = 166, G = 255, B = 0 },
            new PaletteColor { Name = "Snow White",  R = 255, G = 255, B = 255 },
            new PaletteColor { Name = "Silver",      R = 192, G = 192, B = 192 },
            new PaletteColor { Name = "Slate Gray",  R = 112, G = 118, B = 128 },
            new PaletteColor { Name = "Warm Orange", R = 255, G = 90,  B = 0 },
            new PaletteColor { Name = "Amber",       R = 255, G = 165, B = 0 },
            new PaletteColor { Name = "Gold",        R = 255, G = 215, B = 0 },
            new PaletteColor { Name = "Yellow",      R = 255, G = 255, B = 0 },
            new PaletteColor { Name = "Lime",        R = 127, G = 255, B = 0 },
            new PaletteColor { Name = "Green",       R = 0,   G = 255, B = 0 },
            new PaletteColor { Name = "Emerald",     R = 0,   G = 201, B = 87 },
            new PaletteColor { Name = "Mint",        R = 0,   G = 255, B = 179 },
            new PaletteColor { Name = "Teal",        R = 0,   G = 128, B = 128 },
            new PaletteColor { Name = "Cyan",        R = 0,   G = 255, B = 255 },
            new PaletteColor { Name = "Sky Blue",    R = 86,  G = 196, B = 255 },
            new PaletteColor { Name = "Azure",       R = 0,   G = 128, B = 255 },
            new PaletteColor { Name = "Blue",        R = 0,   G = 0,   B = 255 },
            new PaletteColor { Name = "Navy",        R = 0,   G = 20,  B = 165 },
            new PaletteColor { Name = "Indigo",      R = 105, G = 0,   B = 180 },
            new PaletteColor { Name = "Violet",      R = 138, G = 43,  B = 226 },
            new PaletteColor { Name = "Purple",      R = 128, G = 0,   B = 128 },
            new PaletteColor { Name = "Magenta",     R = 255, G = 0,   B = 255 },
            new PaletteColor { Name = "Pink",        R = 255, G = 105, B = 180 },
            new PaletteColor { Name = "Crimson",     R = 220, G = 20,  B = 60 },
            new PaletteColor { Name = "Red",         R = 255, G = 0,   B = 0 },
            new PaletteColor { Name = "Coral",       R = 255, G = 127, B = 80 },
            new PaletteColor { Name = "CUSTOM COLOR...", R = 128, G = 128, B = 128, IsCustom = true }
        };
    }
}

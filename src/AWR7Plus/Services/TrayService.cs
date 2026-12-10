using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AWR7Plus.Models;
using AWR7Plus.Views;
using WpfColor = System.Windows.Media.Color;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Custom notification icon: open, close, compact global colour and brightness menus,
    /// plus one-click saved thermal profiles and the global manual/BIOS AUTO switch.
    /// </summary>
    public sealed class TrayService : IDisposable
    {
        // Eight representative colours keep the submenu short; the full grid remains on LEDS.
        private static readonly string[] CoreColorNames =
        {
            "Snow White", "Warm Orange", "Amber", "Green",
            "Cyan", "Blue", "Violet", "Red"
        };

        private readonly NotifyIcon _notify;
        private readonly TrayBrightnessPanel _brightness;
        private readonly ToolStripControlHost _brightnessHost;
        private readonly DarkMenuRenderer _renderer;
        private readonly ToolStripMenuItem _colorMenu;
        private readonly ToolStripMenuItem _savedLedMenu;
        private readonly ToolStripMenuItem _thermalMenu;
        private readonly List<Image> _ownedImages = new List<Image>();
        private WpfColor _currentColor;
        private string _ledProfile = "none";
        private string _thermalProfile = "none";
        private string _lastTooltip = string.Empty;
        /// <summary>True only while the native 127-char push is the shell's live tooltip.</summary>
        private bool _nativeTipActive;

        public event EventHandler OpenRequested;
        public event EventHandler ExitRequested;
        public Action<byte, byte, byte> GlobalColorChanged { get; set; }
        public Action<byte> GlobalBrightnessChanged { get; set; }
        public Action<string> LedProfileSelected { get; set; }
        public Action<string> ThermalProfileSelected { get; set; }
        public Action<bool> BiosAutoSelected { get; set; }

        /// <summary>Overridable by App so the menu always reflects the live view-model collections.</summary>
        public Func<IReadOnlyList<string>> LedProfileNames { get; set; }
        public Func<IReadOnlyList<string>> ThermalProfileNames { get; set; }
        public Func<bool> IsBiosAutoActive { get; set; }

        /// <summary>
        /// Live values already cached by FanCurveEngine: the CPU-zone sensor and the fan channel
        /// currently assigned to it, plus the real GPU core temperature and its cooling channel.
        /// No provider means placeholders stay visible.
        /// </summary>
        public Func<(int MbCpuC, int CpuDutyPercent, int GpuCoreC, int GpuDutyPercent)>
            TelemetryProvider { get; set; }

        public TrayService(WpfColor initialColor, byte brightnessStep, string ledProfile, string thermalProfile,
            IEnumerable<string> ledProfiles = null, IEnumerable<string> thermalProfiles = null,
            Func<bool> biosAutoActive = null,
            Func<(int MbCpuC, int CpuDutyPercent, int GpuCoreC, int GpuDutyPercent)> telemetryProvider = null,
            bool writeLocked = false)
        {
            _currentColor = initialColor;
            _ledProfile = string.IsNullOrWhiteSpace(ledProfile) ? "none" : ledProfile;
            _thermalProfile = string.IsNullOrWhiteSpace(thermalProfile) ? "none" : thermalProfile;
            LedProfileNames = () => (ledProfiles ?? Array.Empty<string>()).ToList();
            ThermalProfileNames = () => (thermalProfiles ?? Array.Empty<string>()).ToList();
            IsBiosAutoActive = biosAutoActive ?? (() => false);
            TelemetryProvider = telemetryProvider;

            var menu = new ContextMenuStrip();
            _renderer = new DarkMenuRenderer(ToDrawing(ThemeService.DimColor(initialColor)));
            menu.Renderer = _renderer;
            menu.BackColor = Color.FromArgb(24, 26, 31);
            menu.ForeColor = Color.White;

            // Disabled header: the tray menu shows the exact generated version, not a short label.
            menu.Items.Add(new ToolStripMenuItem(
                $"{AppInfo.Name} v{AppInfo.FullVersion} ({AppInfo.VersionLevel})")
            {
                Enabled = false
            });
            menu.Items.Add(new ToolStripSeparator());

            var open = new ToolStripMenuItem("Open AWR7+");
            open.Click += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
            menu.Items.Add(open);
            menu.Items.Add(new ToolStripSeparator());

            _colorMenu = new ToolStripMenuItem("Global color (all zones)");
            _savedLedMenu = new ToolStripMenuItem("Saved LED profiles");
            _savedLedMenu.DropDownOpening += (_, _) => RefreshSavedLedProfiles();
            _colorMenu.DropDownItems.Add(_savedLedMenu);
            _colorMenu.DropDownItems.Add(new ToolStripSeparator());

            foreach (var name in CoreColorNames)
            {
                var color = ColorPalette.Colors.FirstOrDefault(c =>
                    string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
                if (color == null) continue;

                var item = new ToolStripMenuItem(color.Name, CacheSwatch(color.R, color.G, color.B))
                {
                    ToolTipText = color.ToolTip
                };
                byte r = color.R, g = color.G, b = color.B;
                item.Click += (_, _) => GlobalColorChanged?.Invoke(r, g, b);
                _colorMenu.DropDownItems.Add(item);
            }

            _colorMenu.DropDownItems.Add(new ToolStripSeparator());
            var off = new ToolStripMenuItem("OFF (All Zones)", CacheOffSwatch())
            {
                ToolTipText = "Turn off all LED lighting zones."
            };
            off.Click += (_, _) => GlobalColorChanged?.Invoke(0, 0, 0);
            _colorMenu.DropDownItems.Add(off);

            var custom = new ToolStripMenuItem("Custom color...", null,
                (_, _) =>
                {
                    menu.Close();

                    void OpenPicker()
                    {
                        if (ColorDialogs.Pick(_currentColor.R, _currentColor.G, _currentColor.B,
                                out var r, out var g, out var b))
                            GlobalColorChanged?.Invoke(r, g, b);
                    }

                    var dispatcher = System.Windows.Application.Current?.Dispatcher;
                    if (dispatcher != null) dispatcher.BeginInvoke(new Action(OpenPicker));
                    else OpenPicker();
                });
            _colorMenu.DropDownItems.Add(custom);
            menu.Items.Add(_colorMenu);

            _brightness = new TrayBrightnessPanel(brightnessStep, ToDrawing(ThemeService.DimColor(initialColor)));
            _brightness.BrightnessChanged += step => GlobalBrightnessChanged?.Invoke(step);
            _brightnessHost = new ToolStripControlHost(_brightness)
            {
                AutoSize = false,
                Size = _brightness.Size,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            menu.Items.Add(_brightnessHost);

            menu.Items.Add(new ToolStripSeparator());
            _thermalMenu = new ToolStripMenuItem("Thermal profile");
            _thermalMenu.DropDownOpening += (_, _) => RefreshThermalMenu();
            menu.Items.Add(_thermalMenu);
            menu.Items.Add(new ToolStripSeparator());

            var exit = new ToolStripMenuItem("Exit AWR7+ (restore BIOS Auto)");
            exit.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);
            menu.Items.Add(exit);

            // On unsupported hardware the tray keeps status/open/exit but locks every write
            // action: global colour, saved LED profiles, the brightness slider and the thermal
            // (Manual PWM / BIOS Auto / profile) menu.
            if (writeLocked)
            {
                _colorMenu.Enabled = false;
                _thermalMenu.Enabled = false;
                _brightnessHost.Enabled = false;
            }

            _notify = new NotifyIcon
            {
                // Same geometric Power Core artwork as the app header; no Alienhead trademark glyph.
                Icon = IconFactory.Create(initialColor),
                ContextMenuStrip = menu,
                Visible = true
            };
            RefreshToolTip();
            RefreshSavedLedProfiles();
            RefreshThermalMenu();
            _notify.DoubleClick += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// ToolStripItem is IDisposable and DropDownItems.Clear() alone never releases the old
        /// items. The menus rebuild on every open, so remove-and-dispose keeps the native
        /// resource churn bounded.
        /// </summary>
        private static void ClearDropDownItems(ToolStripMenuItem menu)
        {
            var items = menu.DropDownItems;
            for (var i = items.Count - 1; i >= 0; i--)
            {
                var item = items[i];
                items.RemoveAt(i);
                item.Dispose();
            }
        }

        private void RefreshSavedLedProfiles()
        {
            ClearDropDownItems(_savedLedMenu);
            var names = SafeNames(LedProfileNames);
            if (names.Count == 0)
            {
                _savedLedMenu.DropDownItems.Add(new ToolStripMenuItem("(none saved)") { Enabled = false });
                return;
            }

            foreach (var name in names.Take(8))
            {
                var selected = name;
                var item = new ToolStripMenuItem(selected)
                {
                    Checked = string.Equals(selected, _ledProfile, StringComparison.OrdinalIgnoreCase)
                };
                item.Click += (_, _) => LedProfileSelected?.Invoke(selected);
                _savedLedMenu.DropDownItems.Add(item);
            }
        }

        private void RefreshThermalMenu()
        {
            ClearDropDownItems(_thermalMenu);
            var biosAuto = IsBiosAutoActive?.Invoke() ?? false;

            var manual = new ToolStripMenuItem("Manual PWM") { Checked = !biosAuto };
            manual.Click += (_, _) => BiosAutoSelected?.Invoke(false);
            _thermalMenu.DropDownItems.Add(manual);

            var bios = new ToolStripMenuItem("BIOS Auto") { Checked = biosAuto };
            bios.Click += (_, _) => BiosAutoSelected?.Invoke(true);
            _thermalMenu.DropDownItems.Add(bios);

            _thermalMenu.DropDownItems.Add(new ToolStripSeparator());
            var names = SafeNames(ThermalProfileNames);
            if (names.Count == 0)
            {
                _thermalMenu.DropDownItems.Add(new ToolStripMenuItem("(none saved)") { Enabled = false });
                return;
            }

            foreach (var name in names.Take(8))
            {
                var selected = name;
                var item = new ToolStripMenuItem(selected)
                {
                    Checked = string.Equals(selected, _thermalProfile, StringComparison.OrdinalIgnoreCase),
                    Enabled = !biosAuto,
                    ToolTipText = biosAuto
                        ? "Profiles are locked while BIOS AUTO is on. Switch to Manual PWM first."
                        : string.Empty
                };
                item.Click += (_, _) => ThermalProfileSelected?.Invoke(selected);
                _thermalMenu.DropDownItems.Add(item);
            }
        }

        private static IReadOnlyList<string> SafeNames(Func<IReadOnlyList<string>> source)
        {
            try
            {
                return (source?.Invoke() ?? Array.Empty<string>())
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch { return Array.Empty<string>(); }
        }

        public void UpdateColor(WpfColor color)
        {
            // Brightness-only or Left/Right zone changes deliver the same head colour: the
            // icon, the Win32 tooltip state and the accent are all pure functions of that
            // colour, so the RenderTargetBitmap + PNG + Bitmap regeneration and the
            // ReapplyWin32ToolTip round-trip are skipped entirely.
            if (color == _currentColor) return;
            _currentColor = color;
            var old = _notify.Icon;
            _notify.Icon = IconFactory.Create(color);
            old?.Dispose();

            // WinForms re-sends NIM_MODIFY with its own internal text on every icon change,
            // wiping the 127-char Win32 tooltip: put it straight back.
            ReapplyWin32ToolTip();

            // The owner-drawn slider and the native menu renderer both follow the LED accent.
            var accent = ToDrawing(ThemeService.DimColor(color));
            _renderer.AccentColor = accent;
            _brightness.SetAccent(accent);
            _notify.ContextMenuStrip?.Invalidate();
        }

        public void UpdateBrightness(byte step) => _brightness.SetStep(step);

        public void UpdateProfiles(string ledProfile, string thermalProfile)
        {
            _ledProfile = string.IsNullOrWhiteSpace(ledProfile) ? "none" : ledProfile;
            _thermalProfile = string.IsNullOrWhiteSpace(thermalProfile) ? "none" : thermalProfile;
            RefreshToolTip();
            RefreshSavedLedProfiles();
            RefreshThermalMenu();
        }

        /// <summary>Called from the existing fan poll and from profile/mode changes.</summary>
        public void UpdateTelemetry() => RefreshToolTip();

        private void RefreshToolTip()
        {
            var telemetry = TelemetryProvider?.Invoke() ?? NoTelemetry;

            // Identical inputs and a live native tip: nothing to format and nothing to push.
            // This is the steady state for every fan poll while temperatures and duties hold.
            if (telemetry.MbCpuC == _lastTipMbCpu && telemetry.CpuDutyPercent == _lastTipCpuDuty &&
                telemetry.GpuCoreC == _lastTipGpuCore && telemetry.GpuDutyPercent == _lastTipGpuDuty &&
                string.Equals(_ledProfile, _lastTipLedProfile, StringComparison.Ordinal) &&
                string.Equals(_thermalProfile, _lastTipThermalProfile, StringComparison.Ordinal) &&
                _nativeTipActive)
                return;

            _lastTipMbCpu = telemetry.MbCpuC;
            _lastTipCpuDuty = telemetry.CpuDutyPercent;
            _lastTipGpuCore = telemetry.GpuCoreC;
            _lastTipGpuDuty = telemetry.GpuDutyPercent;
            _lastTipLedProfile = _ledProfile;
            _lastTipThermalProfile = _thermalProfile;

            var text = BuildToolTip(_ledProfile, _thermalProfile,
                telemetry.MbCpuC, telemetry.CpuDutyPercent,
                telemetry.GpuCoreC, telemetry.GpuDutyPercent);

            if (string.Equals(text, _lastTooltip, StringComparison.Ordinal))
            {
                // The hidden NotifyIcon window may not exist yet during construction; keep
                // retrying the native 127-char push instead of accepting the 63-char fallback.
                if (!_nativeTipActive) TryPushExtendedToolTip(text);
                return;
            }
            _lastTooltip = text;
            TryPushExtendedToolTip(text);
        }

        // Last tooltip inputs: same values plus a live native tip means no rebuild at all.
        private int _lastTipMbCpu = int.MinValue;
        private int _lastTipCpuDuty = int.MinValue;
        private int _lastTipGpuCore = int.MinValue;
        private int _lastTipGpuDuty = int.MinValue;
        private string _lastTipLedProfile = "\u0000";
        private string _lastTipThermalProfile = "\u0000";

        /// <summary>All-dashes snapshot used when no telemetry provider is wired up.</summary>
        private static readonly (int MbCpuC, int CpuDutyPercent, int GpuCoreC, int GpuDutyPercent) NoTelemetry =
            (-1, -1, -1, -1);

        /// <summary>
        /// Pushes the up-to-127-character tooltip past the old WinForms cap. Two delivery paths:
        /// - .NET 8 WinForms NotifyIcon.Text natively supports the full 127 characters (the old
        ///   63-char cap was .NET Framework 4.x only). Setting it directly makes WinForms itself
        ///   carry the long tip - including its own NIM_MODIFY after every icon change, so an
        ///   icon swap can never wipe the extended tooltip again.
        /// - Belt and braces: the same text is also pushed straight to the shell through pure
        ///   Win32 Shell_NotifyIconW using the NotifyIcon's hidden window handle and id.
        /// Every step is defensive; only a genuine exception falls back to the 63-char text.
        /// </summary>
        private void TryPushExtendedToolTip(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (text.Length > MaxToolTipChars) text = text.Substring(0, MaxToolTipChars);

            try
            {
                // Valid <=127 strings are stored whole on .NET 8; no truncation on this path.
                _notify.Text = text;
                _nativeTipActive = true;
            }
            catch
            {
                // Only an exception (never a valid <=127 string) falls back to the legacy cap.
                _nativeTipActive = false;
                try { _notify.Text = Truncate(text, LegacyToolTipChars); }
                catch { /* the tray is already gone during shutdown */ }
                return;
            }

            try
            {
                var window = NotifyIconWindowField?.GetValue(_notify);
                var id = NotifyIconIdField?.GetValue(_notify) as int? ?? -1;
                var added = NotifyIconAddedField?.GetValue(_notify) as bool? ?? false;
                if (added && window is NativeWindow nativeWindow &&
                    nativeWindow.Handle != IntPtr.Zero && id >= 0)
                {
                    var data = new NotifyIconDataW
                    {
                        cbSize = (uint)Marshal.SizeOf<NotifyIconDataW>(),
                        hWnd = nativeWindow.Handle,
                        uID = (uint)id,
                        uFlags = NIF_TIP,
                        szTip = text
                    };
                    Shell_NotifyIconW(NimModify, ref data);
                }
            }
            catch
            {
                // Reflection layout or the native call failed; .Text above already carries the tip.
            }
        }

        /// <summary>
        /// WinForms re-sends NIM_MODIFY with its own internal (63-char-capped) text whenever the
        /// icon bitmap changes, silently wiping the Win32 tooltip. Called right after every
        /// icon update so the 127-char tooltip survives.
        /// </summary>
        private void ReapplyWin32ToolTip()
        {
            if (string.IsNullOrEmpty(_lastTooltip)) return;
            TryPushExtendedToolTip(_lastTooltip);
        }

        // ---- Cached NotifyIcon layout (reflection resolved once, not per tooltip push) -------
        // The private WinForms field names are stable per .NET release; each candidate pair is
        // resolved once into a static field so a telemetry tick never pays for GetField.
        private static readonly FieldInfo NotifyIconWindowField =
            ResolveNotifyIconField("_window", "window");
        private static readonly FieldInfo NotifyIconIdField =
            ResolveNotifyIconField("_id", "id");
        private static readonly FieldInfo NotifyIconAddedField =
            ResolveNotifyIconField("_added", "added");

        private static FieldInfo ResolveNotifyIconField(params string[] names)
        {
            for (var i = 0; i < names.Length; i++)
            {
                try
                {
                    var field = typeof(NotifyIcon).GetField(names[i],
                        BindingFlags.NonPublic | BindingFlags.Instance);
                    if (field != null) return field;
                }
                catch
                {
                    // Try the next candidate name.
                }
            }
            return null;
        }

        /// <summary>
        /// Builds the clean four-line tooltip inside the strict 127-character NOTIFYICONDATAW
        /// szTip limit - no app name, no version, no RPM numbers:
        ///   LED: test_test_test_test
        ///   Thermal: test_test_test_test
        ///   CPU: 40°C (31%)
        ///   GPU: 34°C (29%)
        /// The two telemetry lines are only ~15 characters each, leaving ~80 characters for the
        /// profile names; names are truncated with an ellipsis only when the combined build
        /// really exceeds 127 characters, and the budget is shared fairly so a short name never
        /// wastes its unused half while the longer one is still being cut.
        /// Pure helper: no NotifyIcon is needed to test it.
        /// </summary>
        public static string BuildToolTip(string ledProfile, string thermalProfile,
            int mbCpuC, int cpuDutyPercent, int gpuCoreC, int gpuDutyPercent)
        {
            var telemetry = $"CPU: {FormatTemperature(mbCpuC)} ({FormatDuty(cpuDutyPercent)}%)\n" +
                            $"GPU: {FormatTemperature(gpuCoreC)} ({FormatDuty(gpuDutyPercent)}%)";

            const string ledPrefix = "LED: ";
            const string thermalPrefix = "Thermal: ";
            var fixedLength = ledPrefix.Length + thermalPrefix.Length + telemetry.Length + 3;
            var budget = Math.Max(0, MaxToolTipChars - fixedLength);
            var led = string.IsNullOrWhiteSpace(ledProfile) ? "none" : ledProfile.Trim();
            var thermal = string.IsNullOrWhiteSpace(thermalProfile) ? "none" : thermalProfile.Trim();
            if (led.Length + thermal.Length > budget)
            {
                // Fair split: each name gets at least half the budget, and whichever name is
                // shorter releases its unused remainder to the longer one before truncating.
                var ledBudget = Math.Min(led.Length, budget / 2);
                var thermalBudget = Math.Min(thermal.Length, budget - ledBudget);
                if (ledBudget + thermalBudget < budget)
                    ledBudget = Math.Min(led.Length, budget - thermalBudget);
                led = Truncate(led, ledBudget);
                thermal = Truncate(thermal, thermalBudget);
            }

            var tooltip = $"{ledPrefix}{led}\n{thermalPrefix}{thermal}\n{telemetry}";
            return tooltip.Length <= MaxToolTipChars ? tooltip : tooltip.Substring(0, MaxToolTipChars);
        }

        private static string FormatTemperature(int temperatureC)
            => temperatureC < 0 ? "--" : $"{temperatureC}°C";

        private static string FormatDuty(int dutyPercent)
            => dutyPercent < 0 ? "--" : dutyPercent.ToString();

        private static string Truncate(string text, int maxChars)
        {
            if (maxChars <= 0) return string.Empty;
            if (string.IsNullOrEmpty(text)) return "none";
            if (text.Length <= maxChars) return text;
            if (maxChars == 1) return "…";
            return text.Substring(0, maxChars - 1) + "…";
        }

        // ---------------------------------------------------------------------------------
        // Pure Win32 tray tooltip (NOTIFYICONDATAW, szTip = 128 wchar, 127 usable characters).
        // ---------------------------------------------------------------------------------

        private const uint NimModify = 0x1;
        /// <summary>
        /// NIF_TIP from winuser.h. The exact constant is 0x00000004: 0x2 is NIF_ICON, so using
        /// 0x2 would silently leave the old tooltip in place.
        /// </summary>
        private const uint NIF_TIP = 0x00000004;
        private const int MaxToolTipChars = 127;
        private const int LegacyToolTipChars = 63;

        /// <summary>
        /// Layout guard for tests: the full NOTIFYICONDATAW (szTip 128 + szInfo 256 +
        /// szInfoTitle 64, guidItem and hBalloonIcon) must marshal to exactly 976 bytes on x64.
        /// </summary>
        internal static int NotifyIconDataWSize => Marshal.SizeOf<NotifyIconDataW>();

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NotifyIconDataW
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [DllImport("shell32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconDataW data);

        private Image CacheSwatch(byte r, byte g, byte b)
        {
            var bitmap = Swatch(r, g, b);
            _ownedImages.Add(bitmap);
            return bitmap;
        }

        private static Image Swatch(byte r, byte g, byte b)
        {
            var bitmap = new Bitmap(12, 12);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.FromArgb(r, g, b));
                using var pen = new Pen(Color.FromArgb(90, 90, 90));
                graphics.DrawRectangle(pen, 0, 0, 11, 11);
            }
            return bitmap;
        }

        /// <summary>Dark slate swatch keeps the OFF label aligned with the colour items above it.</summary>
        private Image CacheOffSwatch()
        {
            var bitmap = new Bitmap(12, 12);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.FromArgb(37, 40, 56));   // #252838
                using var pen = new Pen(Color.FromArgb(74, 80, 104)); // #4A5068
                graphics.DrawRectangle(pen, 0, 0, 11, 11);
            }
            _ownedImages.Add(bitmap);
            return bitmap;
        }

        private static Color ToDrawing(WpfColor color) => Color.FromArgb(color.R, color.G, color.B);

        public void Dispose()
        {
            _notify.Visible = false;
            _notify.Dispose();
            _brightness?.Dispose();
            for (var i = 0; i < _ownedImages.Count; i++) _ownedImages[i].Dispose();
            _ownedImages.Clear();
        }

        private sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
        {
            public DarkMenuRenderer(Color accentColor) => AccentColor = accentColor;

            public Color AccentColor { get; set; }

            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            {
                using var brush = new SolidBrush(Color.FromArgb(24, 26, 31));
                e.Graphics.FillRectangle(brush, e.AffectedBounds);
            }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                var color = e.Item.Selected ? AccentColor : Color.FromArgb(24, 26, 31);
                using var brush = new SolidBrush(color);
                e.Graphics.FillRectangle(brush, new Rectangle(Point.Empty, e.Item.Size));
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = Color.White;
                base.OnRenderItemText(e);
            }

            // The native renderer paints the menu's left gutter white unless this is overridden.
            protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
            {
                using var brush = new SolidBrush(Color.FromArgb(24, 26, 31));
                e.Graphics.FillRectangle(brush, e.AffectedBounds);
                using var accentBrush = new SolidBrush(AccentColor);
                e.Graphics.FillRectangle(accentBrush,
                    new Rectangle(e.AffectedBounds.Left, e.AffectedBounds.Top, 2, e.AffectedBounds.Height));
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
            {
                using var pen = new Pen(AccentColor);
                var y = e.Item.Size.Height / 2;
                e.Graphics.DrawLine(pen, new Point(0, y), new Point(e.Item.Size.Width, y));
            }
        }
    }
}

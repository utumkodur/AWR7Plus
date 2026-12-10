using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AWR7Plus.Views
{
    /// <summary>
    /// The only themed colour picker used by the LEDS tab and the tray menu: a colour-only
    /// preview cell, editable RGB channels and an editable HEX value.
    /// </summary>
    public sealed partial class CustomColorDialogWindow : Window
    {
        private bool _updating;

        public CustomColorDialogWindow(byte r, byte g, byte b)
        {
            InitializeComponent();

            _updating = true;
            RedSlider.Value = r;
            GreenSlider.Value = g;
            BlueSlider.Value = b;
            _updating = false;
            UpdateUi();

            KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) { DialogResult = false; Close(); }
                else if (e.Key == Key.Enter && !IsTextBox(e.OriginalSource)) { DialogResult = true; Close(); }
            };
        }

        public byte R { get; private set; }
        public byte G { get; private set; }
        public byte B { get; private set; }

        private static bool IsTextBox(object source) => source is TextBox;

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // WindowStyle=None has no system title bar; drag from any non-interactive surface.
            if (e.ButtonState != MouseButtonState.Pressed || e.OriginalSource is Control) return;
            DragMove();
        }

        private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updating) return;
            UpdateUi();
        }

        private void NumberBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_updating) return;
            var box = (TextBox)sender;
            if (!byte.TryParse((box.Text ?? string.Empty).Trim(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var value)) return;

            _updating = true;
            if (ReferenceEquals(box, RedBox)) RedSlider.Value = value;
            else if (ReferenceEquals(box, GreenBox)) GreenSlider.Value = value;
            else if (ReferenceEquals(box, BlueBox)) BlueSlider.Value = value;
            _updating = false;
            UpdateUi();
        }

        private void HexBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_updating) return;
            var text = (HexBox.Text ?? string.Empty).Trim().TrimStart('#');
            if (text.Length != 6) return;
            if (!byte.TryParse(text.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)) return;
            if (!byte.TryParse(text.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)) return;
            if (!byte.TryParse(text.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b)) return;

            _updating = true;
            RedSlider.Value = r;
            GreenSlider.Value = g;
            BlueSlider.Value = b;
            _updating = false;
            UpdateUi();
        }

        private void UpdateUi()
        {
            R = (byte)Math.Round(RedSlider.Value);
            G = (byte)Math.Round(GreenSlider.Value);
            B = (byte)Math.Round(BlueSlider.Value);

            SetText(RedBox, R.ToString(CultureInfo.InvariantCulture));
            SetText(GreenBox, G.ToString(CultureInfo.InvariantCulture));
            SetText(BlueBox, B.ToString(CultureInfo.InvariantCulture));

            var hex = $"#{R:X2}{G:X2}{B:X2}";
            SetText(HexBox, hex);
            var color = Color.FromRgb(R, G, B);
            Preview.Background = new SolidColorBrush(color);
            PreviewShadow.Color = color;
        }

        private void SetText(TextBox box, string text)
        {
            if (box.Text == text) return;
            _updating = true;
            box.Text = text;
            _updating = false;
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}

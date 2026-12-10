using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace AWR7Plus.Views
{
    /// <summary>
    /// Themed editor for one existing fan-curve point. The user enters the temperature and the
    /// PWM percentage stored on the curve directly; no RPM conversion is performed.
    /// </summary>
    public sealed partial class CurvePointDialogWindow : Window
    {
        public CurvePointDialogWindow(int temperature, int pwm)
        {
            InitializeComponent();

            TempBox.Text = temperature.ToString(CultureInfo.InvariantCulture);
            PwmBox.Text = pwm.ToString(CultureInfo.InvariantCulture);
            UpdatePreview();

            TempBox.TextChanged += (_, _) => UpdatePreview();
            PwmBox.TextChanged += (_, _) => UpdatePreview();

            KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) { DialogResult = false; Close(); }
                else if (e.Key == Key.Enter) { Apply(); }
            };
        }

        public int Temperature { get; private set; }
        public int Pwm { get; private set; }

        private bool TryParse(out int temperature, out int pwm)
        {
            temperature = 0;
            pwm = 0;
            if (!int.TryParse(TempBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out temperature)) return false;
            if (!int.TryParse(PwmBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out pwm)) return false;
            temperature = Math.Clamp(temperature, 0, 100);
            pwm = Math.Clamp(pwm, 0, 100);
            return true;
        }

        private void UpdatePreview()
        {
            var readoutBrush = TryFindResource("TextValue") as Brush
                               ?? new SolidColorBrush(Color.FromRgb(241, 245, 249));
            if (!TryParse(out var temperature, out var pwm))
            {
                ResultText.Foreground = new SolidColorBrush(Color.FromRgb(255, 94, 94));
                ResultText.Text = "-- °C  |  -- % PWM";
                HintText.Text = "Enter numeric values: temperature 0-100, PWM 0-100.";
                return;
            }
            ResultText.Foreground = readoutBrush;
            ResultText.Text = $"{temperature} °C  |  {pwm} % PWM";
            HintText.Text = "This point will use the entered temperature and PWM duty on the curve.";
        }

        private void Apply()
        {
            if (!TryParse(out var temperature, out var pwm))
            {
                ResultText.Foreground = new SolidColorBrush(Color.FromRgb(255, 94, 94));
                ResultText.Text = "-- °C  |  -- % PWM";
                HintText.Text = "Enter a numeric temperature from 0-100 and PWM from 0-100.";
                return;
            }
            Temperature = temperature;
            Pwm = pwm;
            DialogResult = true;
            Close();
        }

        private void Ok_Click(object sender, RoutedEventArgs e) => Apply();

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}

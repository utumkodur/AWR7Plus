using System;
using System.Windows;
using AWR7Plus.Views;

namespace AWR7Plus.Services
{
    public sealed class ColorAcceptedEventArgs : EventArgs
    {
        public ColorAcceptedEventArgs(byte r, byte g, byte b)
        {
            R = r; G = g; B = b;
        }

        public byte R { get; }
        public byte G { get; }
        public byte B { get; }
    }

    /// <summary>Themed custom colour picker shared by the LEDS tab and the tray menu.</summary>
    public static class ColorDialogs
    {
        /// <summary>Raised only after OK, so recent-colour history covers tab and tray pickers.</summary>
        public static event EventHandler<ColorAcceptedEventArgs> ColorAccepted;

        public static bool Pick(byte r, byte g, byte b, out byte pickedR, out byte pickedG, out byte pickedB)
        {
            byte resultR = r, resultG = g, resultB = b;
            bool accepted;

            var app = Application.Current;
            if (app != null && !app.Dispatcher.CheckAccess())
                accepted = app.Dispatcher.Invoke(() => PickOnUiThread(r, g, b, out resultR, out resultG, out resultB));
            else
                accepted = PickOnUiThread(r, g, b, out resultR, out resultG, out resultB);

            pickedR = resultR;
            pickedG = resultG;
            pickedB = resultB;
            return accepted;
        }

        private static bool PickOnUiThread(byte r, byte g, byte b, out byte pickedR, out byte pickedG, out byte pickedB)
        {
            var dialog = new CustomColorDialogWindow(r, g, b);

            var owner = Application.Current?.MainWindow;
            if (owner != null && owner.IsVisible)
            {
                dialog.Owner = owner;
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                // Tray calls often happen while the main window is hidden. Without an owner the
                // dialog must be manually placed and topmost, otherwise it can open behind other windows.
                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Topmost = true;
                var area = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
                // SizeToContent leaves Height as NaN until layout; centre with the designed size.
                var width = double.IsNaN(dialog.Width) ? 440 : dialog.Width;
                dialog.UpdateLayout();
                var height = dialog.ActualHeight > 0 ? dialog.ActualHeight : 258;
                dialog.Left = area.Left + (area.Width - width) / 2.0;
                dialog.Top = area.Top + (area.Height - height) / 2.0;
            }

            try
            {
                if (dialog.ShowDialog() == true)
                {
                    pickedR = dialog.R;
                    pickedG = dialog.G;
                    pickedB = dialog.B;
                    ColorAccepted?.Invoke(null, new ColorAcceptedEventArgs(pickedR, pickedG, pickedB));
                    return true;
                }
            }
            finally
            {
                dialog.Owner = null;
            }

            pickedR = r;
            pickedG = g;
            pickedB = b;
            return false;
        }
    }
}

using System.Windows;
using System.Windows.Input;
using AWR7Plus.Models;

namespace AWR7Plus.Views
{
    /// <summary>Read-only information dialog opened from the status bar INFO button.</summary>
    public sealed partial class InfoDialogWindow : Window
    {
        public InfoDialogWindow(string title)
        {
            InitializeComponent();
            Title = title;
            TitleText.Text = $"{AppInfo.Name} v{AppInfo.FullVersion} ({AppInfo.VersionLevel})";
            AuthorText.Text = AppInfo.Author;
            HardwareText.Text = AppInfo.HardwareId;
            InterfaceText.Text = $@"{AppInfo.WmiNamespace}\{AppInfo.WmiClass}";
            LicenseText.Text = "MIT License";
            DisclaimerText.Text = AppInfo.Disclaimer;
            KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) Close();
            };
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}

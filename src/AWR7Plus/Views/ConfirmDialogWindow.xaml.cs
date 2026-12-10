using System.Windows;
using System.Windows.Input;

namespace AWR7Plus.Views
{
    /// <summary>Small English YES/NO dialog used for destructive profile operations.</summary>
    public sealed partial class ConfirmDialogWindow : Window
    {
        public ConfirmDialogWindow(string title, string message)
        {
            InitializeComponent();
            Title = title;
            TitleText.Text = title;
            MessageText.Text = message;
            KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) { DialogResult = false; Close(); }
            };
        }

        private void Yes_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
            Close();
        }

        private void No_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}

using System.Windows;
using System.Windows.Input;

namespace AWR7Plus.Views
{
    public enum PendingChoice { Save, Discard, Cancel }

    /// <summary>Themed SAVE / DISCARD / CANCEL prompt for live-but-unaccepted module edits.</summary>
    public sealed partial class PendingChangesDialogWindow : Window
    {
        public PendingChangesDialogWindow(string moduleTitle)
        {
            InitializeComponent();
            Title = $"AWR7+ - {moduleTitle} changes";
            MessageText.Text =
                $"{moduleTitle} changes are visible now but were not accepted.\n" +
                "ACCEPT keeps them, DISCARD restores the last accepted state, CANCEL stays here.";
            KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) { Choice = PendingChoice.Cancel; Close(); }
            };
        }

        public PendingChoice Choice { get; private set; } = PendingChoice.Cancel;

        private void Title_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            Choice = PendingChoice.Save;
            Close();
        }

        private void Discard_Click(object sender, RoutedEventArgs e)
        {
            Choice = PendingChoice.Discard;
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            Choice = PendingChoice.Cancel;
            Close();
        }
    }
}

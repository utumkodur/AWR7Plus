using System.Windows;
using AWR7Plus.Views;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Shared confirmation used by every module that manages JSON profiles.
    /// A custom WPF dialog keeps the UI English instead of using OS-localized MessageBox buttons.
    /// </summary>
    public static class ProfileDialogs
    {
        public static bool ConfirmDelete(string kind, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;

            var dialog = new ConfirmDialogWindow(
                "AWR7+ - delete profile",
                $"Delete {kind} \"{name}\"?\n\nThis cannot be undone.");

            var owner = Application.Current?.MainWindow;
            if (owner != null && owner.IsLoaded && owner != dialog) dialog.Owner = owner;

            return dialog.ShowDialog() == true;
        }
    }
}

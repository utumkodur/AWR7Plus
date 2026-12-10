using System.Windows;
using AWR7Plus.Views;

namespace AWR7Plus.Services
{
    /// <summary>Shared entry point for the themed unsaved-changes prompt.</summary>
    public static class PendingDialogs
    {
        public static PendingChoice Ask(string moduleTitle)
        {
            var dialog = new PendingChangesDialogWindow(moduleTitle);
            var owner = Application.Current?.MainWindow;
            if (owner != null && owner.IsVisible)
            {
                dialog.Owner = owner;
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                dialog.Topmost = true;
            }

            dialog.ShowDialog();
            return dialog.Choice;
        }
    }
}

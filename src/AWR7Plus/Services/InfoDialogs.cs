using System.Windows;
using AWR7Plus.Views;

namespace AWR7Plus.Services
{
    /// <summary>Shared status-bar information dialog.</summary>
    public static class InfoDialogs
    {
        public static void ShowAppInfo()
        {
            var dialog = new InfoDialogWindow("AWR7+ - info");
            var owner = Application.Current?.MainWindow;
            if (owner != null && owner.IsLoaded && owner != dialog) dialog.Owner = owner;
            dialog.ShowDialog();
        }
    }
}

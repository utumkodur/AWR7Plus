using System.Windows.Controls;
using System.Windows.Input;
using AWR7Plus.ViewModels;

namespace AWR7Plus.Views
{
    public partial class ThermalsView : UserControl
    {
        public ThermalsView()
        {
            InitializeComponent();
        }

        private void ProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DataContext is not ThermalsViewModel vm || vm.IsSettingProfileProgrammatically) return;
            if (e.AddedItems.Count == 0 || e.AddedItems[0] is not string)
                return;
            // Do not let Selector.SelectionChanged bubble into the main TabControl handler.
            e.Handled = true;
            // Selecting a profile activates it immediately - no LOAD button anywhere in the tool.
            vm.LoadProfileCommand.Execute(null);
        }

        private void AlertThresholdBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || DataContext is not ThermalsViewModel vm) return;
            vm.CommitAlertThresholdCommand.Execute(null);
            e.Handled = true;
        }

        private void SmartEditBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || DataContext is not ThermalsViewModel vm) return;
            vm.CommitCpuSmartCustomCommand.Execute(null);
            e.Handled = true;
        }

        /// <summary>
        /// Leaving any CPU SMART field (clicking another field, a preset toggle, OK or anywhere
        /// outside the card) commits the typed values, exactly like the FIXED duty box.
        /// </summary>
        private void SmartEditBox_LostFocus(object sender, System.Windows.RoutedEventArgs e)
        {
            if (DataContext is not ThermalsViewModel vm) return;
            vm.CommitCpuSmartCustomCommand.Execute(null);
        }

        /// <summary>
        /// Hovering the CPU SMART card (or its value) forces a fresh tooltip, so the exact
        /// effective clock and load are shown even when the per-tick refresh skipped a small
        /// below-threshold drift.
        /// </summary>
        private void CpuSmartCard_ToolTipOpening(object sender, ToolTipEventArgs e)
        {
            if (DataContext is ThermalsViewModel vm) vm.RefreshSmartToolTip();
        }
    }
}

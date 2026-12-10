using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AWR7Plus.Models;
using AWR7Plus.Services;
using AWR7Plus.ViewModels;

namespace AWR7Plus.Views
{
    public partial class LedView : UserControl
    {
        private bool _syncing;
        private bool _profileSelectionChanged;

        private LedViewModel VM => DataContext as LedViewModel;

        public LedView()
        {
            InitializeComponent();
            Loaded += (_, _) =>
            {
                if (VM == null) return;
                VM.PropertyChanged += VmPropertyChanged;
                SyncSliders();
            };
            Unloaded += (_, _) =>
            {
                if (VM != null) VM.PropertyChanged -= VmPropertyChanged;
            };
        }

        private void VmPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(LedViewModel.GlobalBrightnessStep) ||
                e.PropertyName == nameof(LedViewModel.Zones))
                SyncSliders();
        }

        private void SyncSliders()
        {
            if (VM == null) return;
            _syncing = true;
            try
            {
                GlobalBrightness.Value = LedControllerService.StepIndex(VM.GlobalBrightnessStep);
                SyncOne(HeadBrightness, LedZone.AlienHead);
                SyncOne(LeftBrightness, LedZone.Left);
                SyncOne(RightBrightness, LedZone.Right);
            }
            finally { _syncing = false; }
        }

        private void SyncOne(Slider slider, LedZone zone)
        {
            foreach (var z in VM.Zones)
                if (z.Zone == zone)
                {
                    slider.Value = LedControllerService.StepIndex(z.BrightnessStep);
                    break;
                }
        }

        private void Zone_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (VM == null || !(sender is FrameworkElement element) || element.Tag == null) return;
            if (!Enum.TryParse<LedZone>(element.Tag.ToString(), out var zone)) return;
            var additive = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            VM.SelectZone(zone, additive);
        }

        private void ZonePower_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // The parent card selects zones on MouseLeftButtonDown. Power changes must stay a
            // hardware-only action, so stop the routed event before it reaches the card.
            e.Handled = true;
        }

        private void ZoneBrightness_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_syncing || VM == null || !(sender is Slider slider) || slider.Tag == null) return;
            if (!Enum.TryParse<LedZone>(slider.Tag.ToString(), out var zone)) return;
            var step = LedControllerService.Steps[(int)Math.Round(e.NewValue)];
            VM.SetZoneBrightness(zone, step);
        }

        private void GlobalBrightness_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_syncing || VM == null) return;
            var step = LedControllerService.Steps[(int)Math.Round(e.NewValue)];
            VM.SetGlobalBrightness(step);
        }

        private void ProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (VM == null || VM.IsSettingProfileProgrammatically) return;
            if (e.AddedItems.Count == 0 || e.AddedItems[0] is not string) return;
            // Do not let Selector.SelectionChanged bubble into the main TabControl handler.
            e.Handled = true;
            // Selecting a profile activates it immediately - no LOAD button anywhere in the tool.
            _profileSelectionChanged = true;
            VM.LoadProfileCommand.Execute(null);
        }

        private void ProfileCombo_DropDownOpened(object sender, EventArgs e)
        {
            _profileSelectionChanged = false;
        }

        private void ProfileCombo_DropDownClosed(object sender, EventArgs e)
        {
            if (VM == null || VM.IsSettingProfileProgrammatically) return;
            if (_profileSelectionChanged)
            {
                _profileSelectionChanged = false;
                return;
            }
            // Re-picking the already selected item raises no SelectionChanged. Reload it here when a
            // live colour edit is pending, so the saved profile wins without a B -> A round trip.
            if (!VM.HasPendingChanges) return;
            VM.LoadProfileCommand.Execute(null);
        }
    }
}

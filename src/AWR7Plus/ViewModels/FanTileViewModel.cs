using System.Collections.Generic;
using AWR7Plus.Models;

namespace AWR7Plus.ViewModels
{
    /// <summary>
    /// One THERMALS tile: config-driven labels plus the live temperature/RPM/PWM mirror.
    /// Extracted from ThermalsViewModel.cs without any logic change.
    /// </summary>
    public sealed class FanTileViewModel : ObservableObject
    {
        private const string CpuFanHubRpmNote =
            "On some fan hubs with mixed fans, the speed readout can jump around. Fan power control is unaffected; using the hub's main fan speed signal gives the steadiest reading.";

        private int _temperature = -1, _rpm = -1, _pwm = -1;
        private bool _hasPendingChanges;

        public FanTileViewModel(FanConfig config, FanEditorViewModel editor)
        {
            Config = config;
            Editor = editor;
            _hasPendingChanges = editor.HasPendingChanges;
            Editor.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(FanEditorViewModel.HasPendingChanges))
                {
                    HasPendingChanges = Editor.HasPendingChanges;
                    return;
                }
                if (e.PropertyName == nameof(FanEditorViewModel.FixedMode) ||
                    e.PropertyName == nameof(FanEditorViewModel.CustomMode) ||
                    e.PropertyName == nameof(FanEditorViewModel.Sensor) ||
                    e.PropertyName == nameof(FanEditorViewModel.Points))
                {
                    OnPropertyChanged(nameof(ModeText));
                    OnPropertyChanged(nameof(SensorLabel));
                    OnPropertyChanged(nameof(Points));
                }
            };
        }

        public FanConfig Config { get; }
        public FanEditorViewModel Editor { get; }

        /// <summary>Per-tile dirty state drives the MODIFIED badge and global ACCEPT/DISCARD bar.</summary>
        public bool HasPendingChanges
        {
            get => _hasPendingChanges;
            private set => SetProperty(ref _hasPendingChanges, value);
        }

        public string Name => Config.Name;
        public string FanHeaderText => $"FAN HEADER: {Config.Name}";
        public string FanHeaderToolTip => Config.Id == FanId.Cpu
            ? CpuFanHubRpmNote
            : $"Fan header for {Config.Name}. Controls this channel's speed.";
        public string FanIdText => Config.Name;
        public string SensorLabel => ThermalsViewModel.SensorName(Config.Sensor);
        public IReadOnlyList<CurvePoint> Points => Config.Points;

        public int TemperatureC
        {
            get => _temperature;
            private set { if (SetProperty(ref _temperature, value)) OnPropertyChanged(nameof(TemperatureText)); }
        }

        public int Rpm
        {
            get => _rpm;
            private set { if (SetProperty(ref _rpm, value)) OnPropertyChanged(nameof(RpmText)); }
        }

        public int Pwm
        {
            get => _pwm;
            private set { if (SetProperty(ref _pwm, value)) OnPropertyChanged(nameof(PwmText)); }
        }

        public string TemperatureText => TemperatureC < 0 ? "-- °C" : $"{TemperatureC} °C";
        public string RpmText => Rpm < 0 ? "---- RPM" : $"{Rpm} RPM";
        public string RpmToolTip => Config.Id == FanId.Cpu
            ? CpuFanHubRpmNote
            : $"Live speed readout for {Config.Name}.";
        public string PwmText => Pwm < 0 ? "-- %" : $"{Pwm} %";
        public string ModeText => Config.Mode == FanControlMode.Fixed
            ? $"FIXED {Config.FixedPwm}%"
            : $"CURVE / {Config.Points.Count} pts";

        public void Apply(FanTelemetry telemetry)
        {
            // SetProperty suppresses unchanged values; mode and sensor text are config-driven
            // and are raised only by RefreshConfig, not on every telemetry tick.
            TemperatureC = telemetry.TemperatureC;
            Rpm = telemetry.Rpm;
            Pwm = telemetry.PwmPercent;
            Editor.LiveTemperatureC = telemetry.TemperatureC;
        }

        public void RefreshConfig()
        {
            // A profile load or global DISCARD changes the config behind the editor's back;
            // re-compare it with the accepted baseline before repainting the tile.
            Editor.UpdatePendingChanges();
            Editor.Refresh();
            HasPendingChanges = Editor.HasPendingChanges;
            OnPropertyChanged(nameof(ModeText));
            OnPropertyChanged(nameof(SensorLabel));
            OnPropertyChanged(nameof(Points));
        }
    }
}

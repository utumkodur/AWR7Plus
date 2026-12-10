using System;
using System.Globalization;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using AWR7Plus.Models;
using AWR7Plus.Services;

namespace AWR7Plus.ViewModels
{
    /// <summary>Backing view model for each inline thermal tile editor. Every edit is instant.</summary>
    public sealed class FanEditorViewModel : ObservableObject
    {
        private readonly FanCurveEngine _engine;
        private readonly ILogService _log;
        private bool _refreshing;

        /// <summary>Raised once per user edit so the module can flag unaccepted changes.</summary>
        public event Action UserEdited;
        private void NotifyEdited()
        {
            UpdatePendingChanges();
            UserEdited?.Invoke();
        }

        /// <summary>Raised after global ACCEPT/DISCARD so the module baseline stays in sync.</summary>
        public event Action<FanId> TileAccepted;
        public event Action<FanId> TileRejected;
        /// <summary>Raised when the graph must redraw even if the point count did not change.</summary>
        public event Action CurveRefreshRequested;

        private FanConfig _baseline;
        private bool _hasPendingChanges;
        public bool HasPendingChanges => _hasPendingChanges;

        public FanEditorViewModel(FanId id, FanCurveEngine engine, ILogService log,
            IStorageTemperatureService storage = null)
        {
            Id = id;
            _engine = engine;
            _log = log;
            var options = new List<ThermalSensorOption>(ThermalsViewModel.BuildSensorOptionsForEditor(storage));
            // Keep a saved source visible even if its drive is no longer present; otherwise the
            // ComboBox would silently reset a non-nullable Sensor binding to its default value.
            var currentSensor = _engine.Get(id)?.Sensor ?? SensorId.CpuAmbient1;
            var hasCurrent = false;
            for (var i = 0; i < options.Count; i++)
                if (options[i].Id == currentSensor) { hasCurrent = true; break; }
            if (!hasCurrent)
                options.Add(new ThermalSensorOption
                {
                    Id = currentSensor,
                    Label = ThermalsViewModel.SensorName(currentSensor),
                    ToolTip = "Saved sensor source; this device is not currently available."
                });
            SensorOptions = options;

            var targets = new List<CopyTargetViewModel>();
            foreach (var fan in engine.Fans)
            {
                if (fan.Id == id) continue;
                var target = fan.Id;
                targets.Add(new CopyTargetViewModel(target, engine,
                    new RelayCommand(() => CopyTo(target))));
            }
            CopyTargets = targets;

            SetFixedCommand = new RelayCommand(param => SetFixed(Convert.ToBoolean(param)));
            SetPwmCommand = new RelayCommand(param => { if (!_refreshing) { FixedPwm = Convert.ToInt32(param); NotifyEdited(); } });
            CommitFixedPwmCommand = new RelayCommand(CommitFixedPwm);
            ResetCommand = new RelayCommand(() =>
            {
                _engine.ResetCurve(Id);
                Refresh();
                CurveRefreshRequested?.Invoke();
                NotifyEdited();
                _log.User($"{Id}: curve reset to defaults.");
            });
            ApplyCurvePresetCommand = new RelayCommand(param =>
            {
                var preset = (CurvePreset)Enum.Parse(typeof(CurvePreset), Convert.ToString(param), true);
                _engine.ApplyPreset(Id, preset);
                Refresh();
                CurveRefreshRequested?.Invoke();
                NotifyEdited();
                _log.User($"{Id}: {preset.ToString().ToLowerInvariant()} curve preset applied (3 points).");
            });
            SetSensorCommand = new RelayCommand(param => { _engine.SetSensor(Id, (SensorId)param); Refresh(); NotifyEdited(); });
            AddPointCommand = new RelayCommand(param =>
            {
                var pair = (Tuple<int, int>)param;
                _engine.AddPoint(Id, pair.Item1, pair.Item2);
                Refresh();
                NotifyEdited();
            });
            RemovePointCommand = new RelayCommand(param =>
            {
                _engine.RemovePoint(Id, Convert.ToInt32(param));
                Refresh();
                NotifyEdited();
            });
            Refresh();
            CaptureBaseline();
        }

        public FanId Id { get; }
        public string Title => _engine.Get(Id)?.Name ?? Id.ToString();
        public IReadOnlyList<CurvePoint> Points
            => _engine.Get(Id)?.Points ?? (IReadOnlyList<CurvePoint>)Array.Empty<CurvePoint>();
        public IReadOnlyList<ThermalSensorOption> SensorOptions { get; }
        public IReadOnlyList<CopyTargetViewModel> CopyTargets { get; }

        public string SelectedSensorToolTip
        {
            get
            {
                for (var i = 0; i < SensorOptions.Count; i++)
                    if (SensorOptions[i].Id == Sensor) return SensorOptions[i].ToolTip;
                return ThermalsViewModel.SensorName(Sensor);
            }
        }

        public ICommand SetFixedCommand { get; }
        public ICommand SetPwmCommand { get; }
        public ICommand CommitFixedPwmCommand { get; }
        public ICommand ResetCommand { get; }
        public ICommand ApplyCurvePresetCommand { get; }
        public ICommand SetSensorCommand { get; }
        public ICommand AddPointCommand { get; }
        public ICommand RemovePointCommand { get; }

        /// <summary>Effective group label. Empty custom name means the hardware name is displayed.</summary>
        public string CustomName
        {
            get
            {
                var fan = _engine.Get(Id);
                return string.IsNullOrWhiteSpace(fan?.CustomName) ? fan?.Name ?? Id.ToString() : fan.CustomName.Trim();
            }
            set => CommitName(value);
        }

        /// <summary>Label shown until clicked; falls back to CHANGE NAME when no custom name exists.</summary>
        public string CustomNameDisplay
        {
            get
            {
                var custom = _engine.Get(Id)?.CustomName;
                return string.IsNullOrWhiteSpace(custom) ? "CHANGE NAME" : custom.Trim();
            }
        }

        private string _customNameEdit = string.Empty;

        /// <summary>
        /// Text-box mirror. It changes only the editor buffer; OK/Enter calls CommitName, which
        /// marks the tile dirty so the new name can be accepted, discarded or saved with a profile.
        /// </summary>
        public string CustomNameEdit
        {
            get => _customNameEdit;
            set => SetProperty(ref _customNameEdit, value ?? string.Empty);
        }

        public string CustomNameToolTip
        {
            get
            {
                var fan = _engine.Get(Id);
                return string.IsNullOrWhiteSpace(fan?.CustomName)
                    ? $"Hardware group: {fan?.Name ?? Id.ToString()}. Type a name and press OK to save it."
                    : $"Custom group name. Hardware group: {fan?.Name ?? Id.ToString()}. Press OK to rename.";
            }
        }

        /// <summary>Loads the accepted label into the inline editor before it becomes visible.</summary>
        public void SyncNameEdit()
        {
            _customNameEdit = _engine.Get(Id)?.CustomName ?? string.Empty;
            OnPropertyChanged(nameof(CustomNameEdit));
        }

        /// <summary>
        /// Applies the new label to the live engine and marks the tile dirty. The engine raises
        /// FanNameChanged for SENSORS; ACCEPT persists the name, DISCARD restores the old one.
        /// </summary>
        public void CommitName(string text)
        {
            var trimmed = (text ?? string.Empty).Trim();
            var fan = _engine.Get(Id);
            var current = fan?.CustomName ?? string.Empty;
            if (string.Equals(trimmed, current, StringComparison.Ordinal))
            {
                SyncNameEdit();
                return;
            }

            _engine.SetCustomName(Id, trimmed);
            SyncNameEdit();
            OnPropertyChanged(nameof(CustomName));
            OnPropertyChanged(nameof(CustomNameDisplay));
            OnPropertyChanged(nameof(CustomNameToolTip));
            NotifyEdited();
            _log.User($"{Id}: group label changed to {(string.IsNullOrWhiteSpace(trimmed) ? fan?.Name ?? Id.ToString() : trimmed)}.");
        }

        private bool _fixedMode;
        public bool FixedMode
        {
            get => _fixedMode;
            set => SetProperty(ref _fixedMode, value);
        }

        public bool CustomMode => !FixedMode;

        private int _fixedPwm;
        public int FixedPwm
        {
            get => _fixedPwm;
            set
            {
                if (!SetProperty(ref _fixedPwm, value) || _refreshing) return;
                FixedPwmEdit = value.ToString(CultureInfo.InvariantCulture);
                _engine.SetFixedPwm(Id, value);
                OnPropertyChanged(nameof(FixedPwmText));
                NotifyEdited();
            }
        }

        public string FixedPwmText => $"{FixedPwm} %";

        private string _fixedPwmEdit = "30";
        /// <summary>Text-box mirror of the slider value; it is applied only when OK is pressed.</summary>
        public string FixedPwmEdit
        {
            get => _fixedPwmEdit;
            set => SetProperty(ref _fixedPwmEdit, value);
        }

        private void CommitFixedPwm()
        {
            // Accept plain digits, surrounding whitespace and an optional trailing '%' sign
            // (typing "65%" or " 65 " commits exactly like "65").
            var raw = (FixedPwmEdit ?? string.Empty).Trim().TrimEnd('%').Trim();
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                FixedPwmEdit = FixedPwm.ToString(CultureInfo.InvariantCulture);
                return;
            }

            var clamped = Math.Clamp(value, 0, 100);
            FixedPwmEdit = clamped.ToString(CultureInfo.InvariantCulture);
            if (clamped == FixedPwm) return;
            FixedPwm = clamped;
            _log.User($"{Id}: constant PWM set to {clamped}%.");
        }

        private SensorId _sensor;
        public SensorId Sensor
        {
            get => _sensor;
            set
            {
                if (!SetProperty(ref _sensor, value) || _refreshing) return;
                _engine.SetSensor(Id, value);
                NotifyEdited();
                _log.User($"{Id}: sensor changed to 0x{(byte)value:X2}.");
            }
        }

        private int _hysteresis;
        public int Hysteresis
        {
            get => _hysteresis;
            set
            {
                if (!SetProperty(ref _hysteresis, value) || _refreshing) return;
                HysteresisEdit = value.ToString(CultureInfo.InvariantCulture);
                _engine.SetHysteresis(Id, value);
                OnPropertyChanged(nameof(HysteresisText));
                NotifyEdited();
            }
        }

        public string HysteresisText => $"{Hysteresis} °C";

        private string _hysteresisEdit = "0";
        /// <summary>Text-box mirror of <see cref="Hysteresis"/>; applied by Enter, wheel or LostFocus.</summary>
        public string HysteresisEdit
        {
            get => _hysteresisEdit;
            set => SetProperty(ref _hysteresisEdit, value);
        }

        /// <summary>Parses the typed hysteresis, clamps to 0-15 °C and refreshes the box text.</summary>
        public void CommitHysteresis()
        {
            var raw = (HysteresisEdit ?? string.Empty).Trim().TrimEnd('C', 'c', '°').Trim();
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) &&
                !int.TryParse(raw, NumberStyles.Integer, CultureInfo.CurrentCulture, out value))
            {
                HysteresisEdit = _hysteresis.ToString(CultureInfo.InvariantCulture);
                return;
            }

            var clamped = Math.Clamp(value, 0, 15);
            HysteresisEdit = clamped.ToString(CultureInfo.InvariantCulture);
            if (clamped == Hysteresis) return;
            Hysteresis = clamped;
            _log.User($"{Id}: hysteresis set to {HysteresisText}.");
        }

        private int _smoothing;
        public int Smoothing
        {
            get => _smoothing;
            set
            {
                if (!SetProperty(ref _smoothing, value) || _refreshing) return;
                SmoothingEdit = value.ToString(CultureInfo.InvariantCulture);
                _engine.SetSmoothing(Id, value);
                OnPropertyChanged(nameof(SmoothingText));
                NotifyEdited();
            }
        }

        public string SmoothingText => $"{Smoothing} %/s";

        private string _smoothingEdit = "0";
        /// <summary>Text-box mirror of <see cref="Smoothing"/>; applied by Enter, wheel or LostFocus.</summary>
        public string SmoothingEdit
        {
            get => _smoothingEdit;
            set => SetProperty(ref _smoothingEdit, value);
        }

        /// <summary>Parses the typed smoothing rate, clamps to 0-100 %/s and refreshes the box text.</summary>
        public void CommitSmoothing()
        {
            var raw = (SmoothingEdit ?? string.Empty).Trim().Replace("%/s", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) &&
                !int.TryParse(raw, NumberStyles.Integer, CultureInfo.CurrentCulture, out value))
            {
                SmoothingEdit = _smoothing.ToString(CultureInfo.InvariantCulture);
                return;
            }

            var clamped = Math.Clamp(value, 0, 100);
            SmoothingEdit = clamped.ToString(CultureInfo.InvariantCulture);
            if (clamped == Smoothing) return;
            Smoothing = clamped;
            _log.User($"{Id}: smoothing set to {SmoothingText}.");
        }

        private double _stepDown;
        public double StepDown
        {
            get => _stepDown;
            set
            {
                if (!SetProperty(ref _stepDown, value) || _refreshing) return;
                StepDownEdit = value.ToString("0.0", CultureInfo.InvariantCulture);
                _engine.SetStepDown(Id, value);
                OnPropertyChanged(nameof(StepDownText));
                NotifyEdited();
            }
        }

        public string StepDownText => $"{_stepDown.ToString("0.0", CultureInfo.InvariantCulture)} %/s";

        private string _stepDownEdit = "0.0";
        /// <summary>Text-box mirror of <see cref="StepDown"/>; applied by Enter, wheel or LostFocus.</summary>
        public string StepDownEdit
        {
            get => _stepDownEdit;
            set => SetProperty(ref _stepDownEdit, value);
        }

        /// <summary>Parses the typed fall rate, clamps to 0.0-20.0 %/s and refreshes the box text.</summary>
        public void CommitStepDown()
        {
            var raw = (StepDownEdit ?? string.Empty).Trim()
                .Replace("%/s", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
                !double.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture, out value))
            {
                StepDownEdit = _stepDown.ToString("0.0", CultureInfo.InvariantCulture);
                return;
            }

            var clamped = Math.Round(Math.Clamp(value, 0.0, 20.0), 1);
            StepDownEdit = clamped.ToString("0.0", CultureInfo.InvariantCulture);
            if (Math.Abs(clamped - StepDown) < 0.0001) return;
            StepDown = clamped;
            _log.User($"{Id}: fall rate set to {StepDownText}.");
        }

        private bool _zeroRpmEnabled;
        public bool ZeroRpmEnabled
        {
            get => _zeroRpmEnabled;
            set
            {
                if (!SetProperty(ref _zeroRpmEnabled, value) || _refreshing) return;
                _engine.SetZeroRpm(Id, value);
                NotifyEdited();
                _log.User($"{Id}: zero RPM {(value ? "enabled" : "disabled")}.");
            }
        }

        public const string ZeroRpmToolTip =
            "Stop this fan completely below the first curve point. A brief spin-up pulse prevents a stalled restart. " +
            "For fans that do not stop at 0%, set the first curve point to their minimum speed instead.";

        private bool _rpmFilterEnabled;
        public bool RpmFilterEnabled
        {
            get => _rpmFilterEnabled;
            set
            {
                if (!SetProperty(ref _rpmFilterEnabled, value) || _refreshing) return;
                _engine.SetRpmFilter(Id, value);
                NotifyEdited();
                _log.User($"{Id}: RPM spike filter {(value ? "enabled" : "disabled")}.");
            }
        }

        public const string RpmFilterToolTip =
            "Smooths fan speed readings and corrects doubled or tripled speed counts reported by some fan hubs.";

        public const string HysteresisToolTip =
            "Keeps fan speed steady when temperature hovers near one point.\nFans speed up right away when temperature rises, and wait until it drops by this many °C before slowing down.";

        public const string SmoothingToolTip =
            "Controls how quickly fans speed up when temperature rises (%/s).\nLower values make acceleration smoother and quieter; higher values react faster.";

        public const string FallRateToolTip =
            "Controls how quickly fans slow down after temperature drops (%/s).\nLower values wind fans down gradually to keep cooling after load ends; higher values quiet down faster.";

        private int _liveTemperatureC = -1;
        public int LiveTemperatureC
        {
            get => _liveTemperatureC;
            set
            {
                if (SetProperty(ref _liveTemperatureC, value))
                    OnPropertyChanged(nameof(LiveTemperatureText));
            }
        }

        public string LiveTemperatureText => LiveTemperatureC < 0
            ? "LIVE SENSOR: -- °C"
            : $"LIVE SENSOR: {LiveTemperatureC} °C";

        public const int MaxCurvePoints = 20;
        public string CurveInfo => $"NODES: {Points.Count} / {MaxCurvePoints}";
        public string CurveInfoToolTip => $"{Points.Count} curve points used out of {MaxCurvePoints} maximum";

        public void SetFixed(bool fixedMode)
        {
            _engine.SetMode(Id, fixedMode ? FanControlMode.Fixed : FanControlMode.Curve);
            FixedMode = fixedMode;
            OnPropertyChanged(nameof(CustomMode));
            Refresh();
            NotifyEdited();
            _log.User($"{Id}: mode -> {(fixedMode ? "CONSTANT RPM" : "CUSTOM CURVE")}.");
        }

        public void SetSensor(SensorId id)
        {
            _engine.SetSensor(Id, id);
            Refresh();
        }

        private void CopyTo(FanId target)
        {
            // The engine raises FanConfigChanged for the TARGET only. ThermalsViewModel refreshes
            // that tile and raises the global ACCEPT/DISCARD state from there. Refreshing/notifying
            // here would wrongly mark the unchanged SOURCE as MODIFIED.
            _engine.CopyConfigTo(Id, target);
        }

        public void UpdatePoint(int index, int temperature, int pwm)
        {
            _engine.MovePoint(Id, index, temperature, pwm);
            Refresh();
            NotifyEdited();
            _log.User($"{Id}: curve point {index} moved to {temperature}°C / {pwm}%.");
        }

        /// <summary>Wheel edits are instant and marked MODIFIED without flooding the console.</summary>
        public void AdjustPointPwm(CurvePoint point, int pwm)
        {
            var config = _engine.Get(Id);
            var index = config?.Points.ToList().IndexOf(point) ?? -1;
            if (index < 0 || config.Points[index].Pwm == pwm) return;
            _engine.MovePoint(Id, index, config.Points[index].Temperature, pwm);
            Refresh();
            CurveRefreshRequested?.Invoke();
            NotifyEdited();
        }

        /// <summary>Live drag update: applies instantly but does not spam the user console.</summary>
        public void DragPoint(CurvePoint point, int temperature, int pwm)
        {
            var index = _engine.Get(Id)?.Points.ToList().IndexOf(point) ?? -1;
            if (index < 0) return;
            _engine.MovePoint(Id, index, temperature, pwm);
            Refresh();
            NotifyEdited();
        }

        /// <summary>Final drag position is the single user-visible change for the whole gesture.</summary>
        public void FinishPointDrag(CurvePoint point, int temperature, int pwm)
        {
            var index = _engine.Get(Id)?.Points.ToList().IndexOf(point) ?? -1;
            if (index < 0) return;
            _engine.MovePoint(Id, index, temperature, pwm);
            Refresh();
            NotifyEdited();
            _log.User($"{Id}: curve point dragged to {temperature}°C / {pwm}%.");
        }

        public void AddPointAt(int temperature, int pwm)
        {
            _engine.AddPoint(Id, temperature, pwm);
            Refresh();
            NotifyEdited();
            _log.User($"{Id}: curve point added at {temperature}°C / {pwm}%.");
        }

        public void RemoveAt(int index)
        {
            _engine.RemovePoint(Id, index);
            Refresh();
            NotifyEdited();
            _log.User($"{Id}: curve point {index} removed.");
        }

        /// <summary>Stores the current engine state as this tile's accepted baseline.</summary>
        public void CaptureBaseline()
        {
            _baseline = _engine.Get(Id)?.Clone();
            UpdatePendingChanges();
        }

        /// <summary>Silent baseline reset used by global profile accept/discard operations.</summary>
        public void ResetBaseline() => CaptureBaseline();

        public void UpdatePendingChanges()
        {
            var dirty = !ConfigMatchesBaseline(_engine.Get(Id));
            if (_hasPendingChanges == dirty) return;
            _hasPendingChanges = dirty;
            OnPropertyChanged(nameof(HasPendingChanges));
        }

        private bool ConfigMatchesBaseline(FanConfig current)
        {
            if (_baseline == null || current == null) return false;
            if (!string.Equals(_baseline.CustomName ?? string.Empty,
                               current.CustomName ?? string.Empty, StringComparison.Ordinal))
                return false;
            if (_baseline.Sensor != current.Sensor ||
                _baseline.Mode != current.Mode ||
                _baseline.FixedPwm != current.FixedPwm ||
                _baseline.HysteresisC != current.HysteresisC ||
                _baseline.SmoothingStepPercent != current.SmoothingStepPercent ||
                _baseline.StepUpPercentPerSec != current.StepUpPercentPerSec ||
                _baseline.StepDownPercentPerSec != current.StepDownPercentPerSec ||
                _baseline.ZeroRpmEnabled != current.ZeroRpmEnabled ||
                _baseline.RpmFilterEnabled != current.RpmFilterEnabled)
                return false;

            var expected = _baseline.Points;
            var actual = current.Points;
            var expectedCount = expected?.Count ?? 0;
            var actualCount = actual?.Count ?? 0;
            if (expectedCount != actualCount) return false;
            for (var i = 0; i < expectedCount; i++)
                if (expected[i].Temperature != actual[i].Temperature || expected[i].Pwm != actual[i].Pwm)
                    return false;
            return true;
        }

        /// <summary>Captures this tile's live settings into its accepted baseline; called by global ACCEPT.</summary>
        public void AcceptChanges()
        {
            if (_baseline == null) return;
            // A typed FIXED value that never got its own Enter/LostFocus commit must not be
            // lost when the user clicks ACCEPT straight from the input box.
            CommitFixedPwm();
            // Same rule for the three timing boxes: a half-typed value is committed here.
            CommitHysteresis();
            CommitSmoothing();
            CommitStepDown();
            CaptureBaseline();
            CurveRefreshRequested?.Invoke();
            TileAccepted?.Invoke(Id);
            _log.User($"{Id}: channel changes accepted.");
        }

        /// <summary>Restores only this channel from its accepted baseline (global rollback path).</summary>
        public void RejectChanges()
        {
            if (_baseline == null || !_hasPendingChanges) return;
            _engine.ApplyFanConfig(_baseline);
            Refresh();
            UpdatePendingChanges();
            CurveRefreshRequested?.Invoke();
            TileRejected?.Invoke(Id);
            _log.User($"{Id}: channel changes discarded.");
        }

        public void Refresh()
        {
            var config = _engine.Get(Id);
            if (config == null) return;
            _refreshing = true;
            _customNameEdit = config.CustomName ?? string.Empty;
            FixedMode = config.Mode == FanControlMode.Fixed;
            FixedPwm = config.FixedPwm;
            FixedPwmEdit = config.FixedPwm.ToString(CultureInfo.InvariantCulture);
            Sensor = config.Sensor;
            Hysteresis = config.HysteresisC;
            Smoothing = config.SmoothingStepPercent;
            StepDown = config.StepDownPercentPerSec;
            HysteresisEdit = config.HysteresisC.ToString(CultureInfo.InvariantCulture);
            SmoothingEdit = config.SmoothingStepPercent.ToString(CultureInfo.InvariantCulture);
            StepDownEdit = config.StepDownPercentPerSec.ToString("0.0", CultureInfo.InvariantCulture);
            ZeroRpmEnabled = config.ZeroRpmEnabled;
            RpmFilterEnabled = config.RpmFilterEnabled;
            _refreshing = false;
            for (var i = 0; i < CopyTargets.Count; i++) CopyTargets[i].RefreshLabel();
            OnPropertyChanged(nameof(CustomMode));
            OnPropertyChanged(nameof(CustomName));
            OnPropertyChanged(nameof(CustomNameDisplay));
            OnPropertyChanged(nameof(CustomNameEdit));
            OnPropertyChanged(nameof(CustomNameToolTip));
            OnPropertyChanged(nameof(FixedPwmText));
            OnPropertyChanged(nameof(HysteresisText));
            OnPropertyChanged(nameof(SmoothingText));
            OnPropertyChanged(nameof(StepDownText));
            OnPropertyChanged(nameof(SelectedSensorToolTip));
            OnPropertyChanged(nameof(CurveInfo));
            OnPropertyChanged(nameof(CurveInfoToolTip));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Points));
        }
    }

    /// <summary>One destination in a fan tile's COPY TO context menu.</summary>
    public sealed class CopyTargetViewModel : ObservableObject
    {
        private readonly FanCurveEngine _engine;
        private string _label = string.Empty;

        public CopyTargetViewModel(FanId id, FanCurveEngine engine, ICommand command)
        {
            Id = id;
            _engine = engine;
            Command = command;
            RefreshLabel();
        }

        public FanId Id { get; }
        public string Label => _label;
        public ICommand Command { get; }

        public void RefreshLabel()
            => SetProperty(ref _label, $"COPY TO {_engine.Get(Id)?.Name ?? Id.ToString()}",
                nameof(Label));
    }
}

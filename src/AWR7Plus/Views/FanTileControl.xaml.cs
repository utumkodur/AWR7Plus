using System;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AWR7Plus.Models;
using AWR7Plus.ViewModels;
using AWR7Plus.Views.Controls;

namespace AWR7Plus.Views
{
    /// <summary>
    /// One self-contained thermal tile. The full curve editor lives here, inside the main
    /// window - there is no separate editor window and no click needed to expose controls.
    /// </summary>
    public sealed partial class FanTileControl : UserControl
    {
        private FanTileViewModel _tile;
        private FanEditorViewModel _editor;

        public FanTileControl()
        {
            InitializeComponent();
            DataContextChanged += (_, e) => Attach(e.NewValue as FanTileViewModel);
        }

        private void Attach(FanTileViewModel tile)
        {
            if (ReferenceEquals(_tile, tile)) return;
            Detach();

            _tile = tile;
            _editor = tile?.Editor;
            if (_editor == null) return;

            Graph.PointEditRequested += Graph_PointEditRequested;
            Graph.PointAdded += Graph_PointAdded;
            Graph.PointRemoved += Graph_PointRemoved;
            Graph.PointDragChanged += Graph_PointDragChanged;
            Graph.PointDragCompleted += Graph_PointDragCompleted;
            Graph.PointWheelChanged += Graph_PointWheelChanged;
            _editor.PropertyChanged += Editor_PropertyChanged;
            _editor.CurveRefreshRequested += RefreshGraph;
            _editor.TileAccepted += OnTileAccepted;
            _editor.TileRejected += OnTileRejected;
            RefreshGraph();
            ShowNameLabel();
        }

        private void Detach()
        {
            if (_editor != null)
            {
                Graph.PointEditRequested -= Graph_PointEditRequested;
                Graph.PointAdded -= Graph_PointAdded;
                Graph.PointRemoved -= Graph_PointRemoved;
                Graph.PointDragChanged -= Graph_PointDragChanged;
                Graph.PointDragCompleted -= Graph_PointDragCompleted;
                Graph.PointWheelChanged -= Graph_PointWheelChanged;
                _editor.PropertyChanged -= Editor_PropertyChanged;
                _editor.CurveRefreshRequested -= RefreshGraph;
                _editor.TileAccepted -= OnTileAccepted;
                _editor.TileRejected -= OnTileRejected;
            }
            _editor = null;
            _tile = null;
            ShowNameLabel();
        }

        private void Graph_PointEditRequested(CurvePoint point)
        {
            if (_editor == null || _tile == null) return;
            var index = _editor.Points.ToList().IndexOf(point);
            if (index < 0) return;

            var dialog = new CurvePointDialogWindow(point.Temperature, point.Pwm);
            var owner = Window.GetWindow(this);
            if (owner != null && owner.IsVisible) dialog.Owner = owner;

            if (dialog.ShowDialog() == true)
                _editor.UpdatePoint(index, dialog.Temperature, dialog.Pwm);
        }

        private void Graph_PointAdded(int temperature, int pwm) => _editor?.AddPointAt(temperature, pwm);

        private void Graph_PointDragChanged(CurvePoint point, int temperature, int pwm)
            => _editor?.DragPoint(point, temperature, pwm);

        private void Graph_PointDragCompleted(CurvePoint point, int temperature, int pwm)
            => _editor?.FinishPointDrag(point, temperature, pwm);

        private void Graph_PointWheelChanged(CurvePoint point, int pwm)
            => _editor?.AdjustPointPwm(point, pwm);

        private void Graph_PointRemoved(AWR7Plus.Models.CurvePoint point)
        {
            var index = _editor?.Points.ToList().IndexOf(point) ?? -1;
            if (index >= 0) _editor.RemoveAt(index);
        }

        private void FanNameLabel_Click(object sender, MouseButtonEventArgs e)
        {
            if (_editor == null) return;
            _editor.SyncNameEdit();
            FanNameBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
            FanNameLabel.Visibility = Visibility.Collapsed;
            FanNameBox.Visibility = Visibility.Visible;
            FanNameOk.Visibility = Visibility.Visible;
            FanNameBox.Focus();
            FanNameBox.SelectAll();
            e.Handled = true;
        }

        private void FanNameOk_Click(object sender, RoutedEventArgs e) => CommitFanName();

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.ContextMenu != null)
            {
                // ContextMenu is outside the tile's visual tree; pass the DataContext explicitly
                // so COPY TO items bind to this fan's editor commands.
                button.ContextMenu.DataContext = DataContext;
                button.ContextMenu.PlacementTarget = button;
                button.ContextMenu.IsOpen = true;
            }
            e.Handled = true;
        }

        private void CommitFanName()
        {
            // OK is the whole workflow: save immediately, with no ACCEPT CHANGES step.
            _editor?.CommitName(FanNameBox.Text);
            ShowNameLabel();
        }

        private void ShowNameLabel()
        {
            FanNameLabel.Visibility = Visibility.Visible;
            FanNameBox.Visibility = Visibility.Collapsed;
            FanNameOk.Visibility = Visibility.Collapsed;
        }

        private void FanName_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                CommitFanName();
                Keyboard.ClearFocus();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                _editor?.SyncNameEdit();
                FanNameBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
                ShowNameLabel();
                Keyboard.ClearFocus();
                e.Handled = true;
            }
        }

        /// <summary>Enter commits the typed percentage; Escape restores the slider value.</summary>
        private void FixedPwmBox_KeyDown(object sender, KeyEventArgs e)
        {
            var box = sender as TextBox;
            if (box == null) return;

            if (e.Key == Key.Enter)
            {
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                _editor?.CommitFixedPwmCommand.Execute(null);
                Keyboard.ClearFocus();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
                Keyboard.ClearFocus();
                e.Handled = true;
            }
        }

        /// <summary>
        /// Clicking anywhere else commits the typed percentage too. CommitFixedPwm is idempotent
        /// (it returns early when the clamped value equals the current one), so an unchanged or
        /// Escape-reverted buffer never flags the tile as modified.
        /// </summary>
        private void FixedPwmBox_LostFocus(object sender, RoutedEventArgs e)
        {
            var box = sender as TextBox;
            if (box == null || _editor == null) return;

            box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            _editor.CommitFixedPwmCommand.Execute(null);
        }

        /// <summary>One wheel notch is one percent, clamped by the editor to 0-100.</summary>
        private void FixedPwmBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            var box = sender as TextBox;
            if (box == null || _editor == null || !box.IsEnabled) return;

            e.Handled = true;
            box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            var step = e.Delta > 0 ? 1 : -1;
            var value = Math.Clamp(_editor.FixedPwm + step, 0, 100);
            if (value == _editor.FixedPwm) return;

            _editor.FixedPwm = value;
            box.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        }

        /// <summary>Shared Enter/Escape behaviour for the three manual timing inputs.</summary>
        private void TimingBox_KeyDown(TextBox box, KeyEventArgs e, Action commit)
        {
            if (box == null) return;

            if (e.Key == Key.Enter)
            {
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                commit?.Invoke();
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
                Keyboard.ClearFocus();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
                Keyboard.ClearFocus();
                e.Handled = true;
            }
        }

        private void HysteresisBox_KeyDown(object sender, KeyEventArgs e)
        {
            var editor = _editor;
            if (editor == null) return;
            TimingBox_KeyDown(sender as TextBox, e, editor.CommitHysteresis);
        }

        private void SmoothingBox_KeyDown(object sender, KeyEventArgs e)
        {
            var editor = _editor;
            if (editor == null) return;
            TimingBox_KeyDown(sender as TextBox, e, editor.CommitSmoothing);
        }

        private void FallRateBox_KeyDown(object sender, KeyEventArgs e)
        {
            var editor = _editor;
            if (editor == null) return;
            TimingBox_KeyDown(sender as TextBox, e, editor.CommitStepDown);
        }

        private void HysteresisBox_LostFocus(object sender, RoutedEventArgs e)
        {
            (sender as TextBox)?.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            _editor?.CommitHysteresis();
        }

        private void SmoothingBox_LostFocus(object sender, RoutedEventArgs e)
        {
            (sender as TextBox)?.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            _editor?.CommitSmoothing();
        }

        private void FallRateBox_LostFocus(object sender, RoutedEventArgs e)
        {
            (sender as TextBox)?.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            _editor?.CommitStepDown();
        }

        /// <summary>Wheel steps hysteresis by 1 °C and smoothing by 1 %/s, clamped to their ranges.</summary>
        private void HysteresisBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_editor == null) return;
            e.Handled = true;
            var step = e.Delta > 0 ? 1 : -1;
            _editor.Hysteresis = Math.Clamp(_editor.Hysteresis + step, 0, 15);
            (sender as TextBox)?.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        }

        private void SmoothingBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_editor == null) return;
            e.Handled = true;
            var step = e.Delta > 0 ? 1 : -1;
            _editor.Smoothing = Math.Clamp(_editor.Smoothing + step, 0, 100);
            (sender as TextBox)?.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        }

        /// <summary>Fall rate steps by 0.5 %/s, or 0.1 %/s while Shift is held.</summary>
        private void FallRateBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_editor == null) return;
            e.Handled = true;
            var fine = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            var step = (e.Delta > 0 ? 1 : -1) * (fine ? 0.1 : 0.5);
            _editor.StepDown = Math.Round(Math.Clamp(_editor.StepDown + step, 0.0, 20.0), 1);
            (sender as TextBox)?.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        }

        private void Editor_PropertyChanged(object sender, PropertyChangedEventArgs e)        {
            if (e.PropertyName == nameof(FanEditorViewModel.Points) ||
                e.PropertyName == nameof(FanEditorViewModel.CustomMode))
                RefreshGraph();
        }

        private void OnTileAccepted(FanId _) => RefreshGraph();
        private void OnTileRejected(FanId _) => RefreshGraph();

        /// <summary>
        /// Curve edits always rebuild and repaint: a four-point reset can replace all four
        /// coordinates without changing the count, so a count-only check would skip the redraw.
        /// A live drag is the one exception - the editor repaints itself on every move.
        /// </summary>
        private void RefreshGraph()
        {
            if (Graph.IsDraggingPoint) return;
            Graph.RefreshPoints();
            Graph.InvalidateVisual();
        }
    }
}

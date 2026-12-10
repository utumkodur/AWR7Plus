using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using AWR7Plus.Models;
using AWR7Plus.Services;
using AWR7Plus.ViewModels;
using AWR7Plus.Views;
using Xunit;
using Xunit.Sdk;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Catches XAML load failures at test time instead of letting App.DispatcherUnhandledException
    /// swallow them when the user clicks the THERMALS tab. Everything runs on a dedicated STA
    /// thread with the real App resource dictionary but fake, headless hardware.
    /// </summary>
    [Collection("FanEngineUi")]
    public sealed class ThermalsViewXamlTests
    {
        [Fact]
        public void ThermalsView_LoadsThroughAppTemplate_OnStaThread()
        {
            Exception failure = null;

            var thread = new Thread(() =>
            {
                App app = null;
                FanCurveEngine engine = null;
                try
                {
                    app = new App();
                    app.InitializeComponent(); // loads Theme.xaml + converters exactly like startup
                    Assert.NotNull(app.TryFindResource("CardSurface"));

                    var hardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
                    engine = TestFakes.CreateFanEngine(hardware);
                    var vm = new ThermalsViewModel(engine, new FakeProfileStore(), new FakeLog());

                    // Constructor/RefreshTelemetry must produce safe defaults without hardware reads.
                    Assert.NotNull(vm.PumpStatus);
                    Assert.Equal("-- °C", vm.GpuCoreTemperatureText);
                    Assert.Equal("-- °C", vm.CpuCoreDieTemperatureText);
                    Assert.Equal("-- °C", vm.CpuTemperatureText);
                    Assert.Equal("-- °C", vm.GpuTemperatureText);
                    Assert.Equal("-- °C", vm.ChassisTemperatureText);
                    Assert.Equal("-- °C", vm.SmartCpuTemperatureText);

                    // Honest sensor naming: the dropdown lists the real GPU core first and keeps
                    // every legacy SensorId value stable so saved thermal profiles still load.
                    // The virtual CPU: Smart Zone observer is appended after MAX / All so all
                    // pre-existing option indices stay valid.
                    var options = ThermalsViewModel.BuildSensorOptionsForEditor(null);
                    Assert.Equal(SensorId.CpuCore, options[0].Id);
                    Assert.Equal("CPU Core", options[0].Label);
                    Assert.Equal(SensorId.GpuCore, options[1].Id);
                    Assert.Equal("GPU Core", options[1].Label);
                    Assert.Equal(SensorId.CpuAmbient1, options[2].Id);
                    Assert.Equal(SensorId.Ambient2, options[3].Id);
                    Assert.Equal(SensorId.GpuSystem, options[4].Id);
                    Assert.Equal(SensorId.MaxAll, options[5].Id);
                    Assert.Equal(SensorId.CpuSmart, options[6].Id);
                    Assert.Equal("CPU: Smart Zone", options[6].Label);
                    // The hottest-core source is appended, so indices 0..6 above stay unchanged.
                    Assert.Equal(SensorId.CpuCoreMax, options[7].Id);
                    Assert.Equal("CPU Core Max", options[7].Label);
                    Assert.Equal(8, options.Count);
                    Assert.Equal("CPU Core Max", ThermalsViewModel.SensorName(SensorId.CpuCoreMax));
                    Assert.Equal(CpuSmartProfile.Balanced, vm.CpuSmartProfile);

                    // Load through the same implicit DataTemplate used by the THERMALS tab.
                    var template = Assert.IsType<DataTemplate>(
                        app.TryFindResource(new DataTemplateKey(typeof(ThermalsViewModel))));
                    var view = Assert.IsType<ThermalsView>(template.LoadContent());
                    view.DataContext = vm;
                    view.Measure(new Size(900, 700));
                    view.Arrange(new Rect(0, 0, 900, 700));
                    view.UpdateLayout();

                    // Every cyber glyph must have a real Geometry assigned, not a string. The
                    // strip now shows five indicators (CPU core + GPU core + three MB
                    // thermistors), so the count is 16 glyph Paths plus whatever the marks
                    // contribute.
                    var paths = new List<Path>();
                    CollectVisualChildren(view, paths);
                    Assert.True(paths.Count >= 16, $"Expected 16 glyph Paths, found {paths.Count}.");
                    Assert.All(paths, path => Assert.NotNull(path.Data));

                    // CPU SMART with the CUSTOM profile open: the second row (four numeric
                    // fields + OK) must render without the header demanding more than the
                    // 1200x760 minimum baseline, so nothing can overlap MODE: MANUAL PWM.
                    // A real Window plus one dispatcher frame lets every binding activate
                    // exactly like at startup, so the measured demand includes real text.
                    var smartSettings = new AppSettings { CpuSmartProfile = CpuSmartProfile.Custom };
                    var smartEngine = TestFakes.CreateFanEngine(hardware);
                    var smartVm = new ThermalsViewModel(smartEngine, new FakeProfileStore(),
                        new FakeLog(), null, null, smartSettings);
                    var smartContent = Assert.IsType<ThermalsView>(template.LoadContent());
                    smartContent.DataContext = smartVm;
                    var smartWindow = new Window
                    {
                        Content = smartContent,
                        WindowStyle = WindowStyle.None,
                        ResizeMode = ResizeMode.NoResize,
                        ShowInTaskbar = false,
                        ShowActivated = false,
                        Width = 1200,
                        Height = 760
                    };
                    smartWindow.Show();
                    PumpDispatcher(smartWindow);
                    smartWindow.UpdateLayout();

                    Assert.True(smartContent.DesiredSize.Width <= 1200,
                        $"THERMALS header demands {smartContent.DesiredSize.Width:0} DIPs at the " +
                        "1200 px baseline; the CPU SMART card must never push into MODE: MANUAL PWM.");
                    Assert.True(smartContent.ActualWidth > 0);
                    Assert.True(smartVm.IsCpuSmartCustom);
                    var riseBox = Assert.IsType<TextBox>(smartContent.FindName("SmartRiseBox"));
                    Assert.True(riseBox.IsVisible,
                        "The CUSTOM tuning fields must render while the Custom profile is active.");
                    Assert.Equal("8", riseBox.Text);

                    // The CUSTOM fields render inline on the preset row, immediately right of
                    // the CUSTOM toggle, not on a second line below it.
                    var customFields = Assert.IsType<StackPanel>(smartContent.FindName("SmartCustomFields"));
                    Assert.Equal(Orientation.Horizontal, customFields.Orientation);
                    Assert.Equal(24, customFields.Height);
                    Assert.True(customFields.IsVisible);
                    var headerRow = Assert.IsType<StackPanel>(customFields.Parent);
                    Assert.Equal(Orientation.Horizontal, headerRow.Orientation);
                    var headerButtons = new List<ToggleButton>();
                    CollectVisualChildren(headerRow, headerButtons);
                    Assert.Contains(headerButtons, b => string.Equals(
                        AutomationProperties.GetName(b), "CPU SMART CUSTOM", StringComparison.Ordinal));

                    // Zero layout shift: leaving CUSTOM for a preset must not move or resize the
                    // fixed header strip (the custom fields simply collapse inside it).
                    var headerBorders = new List<Border>();
                    CollectVisualChildren(smartContent, headerBorders);
                    var smartCard = Assert.Single(headerBorders, b => string.Equals(
                        AutomationProperties.GetName(b), "CPU SMART card", StringComparison.Ordinal));
                    var customHeight = smartCard.ActualHeight;
                    var customTop = smartCard.TranslatePoint(new Point(0, 0), smartContent).Y;
                    var smartTexts = new List<TextBlock>();
                    CollectVisualChildren(smartContent, smartTexts);
                    var smartTemp = Assert.Single(smartTexts, t => string.Equals(
                        AutomationProperties.GetName(t), "CPU Smart Zone temperature", StringComparison.Ordinal));
                    var customTempPoint = smartTemp.TranslatePoint(new Point(0, 0), smartContent);
                    var customCardX = smartCard.TranslatePoint(new Point(0, 0), smartContent).X;
                    smartVm.SelectCpuSmartProfileCommand.Execute("Balanced");
                    // No dispatcher pump here: the visibility change is synchronous, and pumping
                    // background work could refresh unrelated telemetry text (and shift the card
                    // horizontally for reasons unrelated to the CUSTOM toggle).
                    smartWindow.UpdateLayout();
                    Assert.Equal(customHeight, smartCard.ActualHeight, 3);
                    Assert.Equal(customTop, smartCard.TranslatePoint(new Point(0, 0), smartContent).Y, 3);
                    // The temperature readout itself must not move a single pixel in either axis.
                    var presetTempPoint = smartTemp.TranslatePoint(new Point(0, 0), smartContent);
                    var presetCardX = smartCard.TranslatePoint(new Point(0, 0), smartContent).X;
                    Assert.True(Math.Abs(customTempPoint.X - presetTempPoint.X) < 0.1,
                        $"temp dx={presetTempPoint.X - customTempPoint.X}; card dx={presetCardX - customCardX}; " +
                        $"widths custom/preset={customCardX:0.###}/{presetCardX:0.###}; cardW={smartCard.ActualWidth:0.###}");
                    Assert.Equal(customTempPoint.Y, presetTempPoint.Y, 3);

                    // The same card must also lay out at the full HD baseline.
                    smartWindow.Width = 1920;
                    smartWindow.Height = 1080;
                    PumpDispatcher(smartWindow);
                    smartWindow.UpdateLayout();
                    Assert.True(smartContent.ActualWidth > 0);
                    smartWindow.Close();
                    smartEngine.Dispose();

                    // The responsive shell is measured at the minimum supported window size and at
                    // full HD. All four tabs must load through their App.xaml DataTemplate and
                    // arrange without a XAML/layout failure.
                    var sizes = new[]
                    {
                        new Size(1200, 760),
                        new Size(1920, 1080)
                    };
                    var moduleTemplates = new[]
                    {
                        (Vm: typeof(LedViewModel), View: typeof(LedView)),
                        (Vm: typeof(ThermalsViewModel), View: typeof(ThermalsView)),
                        (Vm: typeof(TuningViewModel), View: typeof(TuningView)),
                        (Vm: typeof(SensorsViewModel), View: typeof(SensorsView)),
                        (Vm: typeof(MiscViewModel), View: typeof(MiscView))
                    };
                    foreach (var module in moduleTemplates)
                    {
                        var moduleTemplate = Assert.IsType<DataTemplate>(
                            app.TryFindResource(new DataTemplateKey(module.Vm)));
                        var content = moduleTemplate.LoadContent();
                        Assert.IsType(module.View, content);
                        var moduleView = Assert.IsAssignableFrom<FrameworkElement>(content);

                        foreach (var size in sizes)
                        {
                            moduleView.Measure(size);
                            moduleView.Arrange(new Rect(size));
                            moduleView.UpdateLayout();
                            Assert.True(moduleView.ActualWidth > 0,
                                $"{moduleView.GetType().Name} failed to arrange at {size}.");
                        }

                        // LEDS: the fixed 1280x820 Viewbox shell is gone; the root is a fluid Grid.
                        if (moduleView is LedView led) Assert.IsType<System.Windows.Controls.Grid>(led.Content);
                    }

                    // TUNING: the optional PawnIO tab must load through its App.xaml DataTemplate
                    // and arrange at both baselines in BOTH backend states - the not-ready state
                    // shows the status overlay, the ready state lays out the full three-card grid.
                    foreach (var ready in new[] { false, true })
                    {
                        var tuningTemplate = Assert.IsType<DataTemplate>(
                            app.TryFindResource(new DataTemplateKey(typeof(TuningViewModel))));
                        
                        // CRITICAL: WPF DataTrigger bindings in Style.Triggers are initialized once during
                        // the first layout pass and do NOT automatically re-evaluate when DataContext changes.
                        // To force proper binding evaluation, we create a completely new control instance per iteration.
                        var tuningPawn = new FakePawnIoOcService { IsReady = ready, IsEnabled = true, TryReadMsrResult = true };
                        using var tuningVm = new TuningViewModel(tuningPawn, new FakeProfileStore(), new FakeLog());
                        var tuningView = Assert.IsType<TuningView>(tuningTemplate.LoadContent());

                        // Set DataContext immediately after creating the control to ensure bindings initialize properly.
                        tuningView.DataContext = tuningVm;
                        
                        // Force the ViewModel to re-read PawnIO state from the new service instance
                        if (tuningVm.PawnIoService != null)
                        {
                            tuningVm.UpdatePawnIoUiState();
                        }
                        
                        foreach (var size in sizes)
                        {
                            tuningView.Measure(size);
                            tuningView.Arrange(new Rect(size));
                            Assert.True(tuningView.ActualWidth > 0,
                                $"TuningView failed to arrange at {size} (ready={ready}).");
                        }

                        // Force binding refresh BEFORE Measure/Arrange to ensure DataTriggers are evaluated
                        app.Dispatcher.Invoke(() =>
                        {
                            var overlays = new List<Border>();
                            CollectVisualChildren(tuningView, overlays);
                            foreach (var overlay in overlays)
                            {
                                if (string.Equals(AutomationProperties.GetName(overlay), "PawnIO not ready overlay", StringComparison.Ordinal))
                                    overlay.IsEnabled = true; // Force WPF to re-evaluate bindings
                            }
                        });
                        
                        // Drain every queued binding so the visibility/enabled assertions below
                        // read the real converted values instead of the XAML defaults.
                        app.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);

                        var tuningBorders = new List<Border>();
                        CollectVisualChildren(tuningView, tuningBorders);
                        var notReadyOverlay = Assert.Single(tuningBorders, b => string.Equals(
                            AutomationProperties.GetName(b), "PawnIO not ready overlay",
                            StringComparison.Ordinal));
                        var cardGrid = Assert.IsType<UniformGrid>(tuningView.FindName("TuningCardGrid"));

                        // The three limit badges are always present, and the CLEAR button for their
                        // latched logs exists only with a ready backend.
                        foreach (var badgeName in new[] { "THERMAL limit", "PL limit", "EDP limit" })
                            Assert.Single(tuningBorders, b => string.Equals(
                                AutomationProperties.GetName(b), badgeName, StringComparison.Ordinal));
                        var tuningButtons = new List<Button>();
                        CollectVisualChildren(tuningView, tuningButtons);
                        var clearLogsButton = Assert.Single(tuningButtons, b => string.Equals(
                            AutomationProperties.GetName(b), "CLEAR throttle logs", StringComparison.Ordinal));
                        Assert.Equal(ready ? Visibility.Visible : Visibility.Collapsed, clearLogsButton.Visibility);
                        Assert.Equal(ready, tuningVm.CanClearThrottleLogs);

                        if (ready)
                        {
                            // READY: overlay hidden, full card grid enabled and fully opaque.
                            Assert.NotEqual(Visibility.Visible, notReadyOverlay.Visibility);
                            Assert.True(cardGrid.IsEnabled,
                                "The TUNING card grid must be enabled when PawnIO is READY.");
                            Assert.Equal(1.0, cardGrid.Opacity, 3);
                        }
                        else
                        {
                            // NOT READY: overlay visible, card grid disabled and dimmed.
                            Assert.Equal(Visibility.Visible, notReadyOverlay.Visibility);
                            Assert.False(cardGrid.IsEnabled,
                                "The TUNING card grid must be disabled when PawnIO is not ready.");
                            Assert.True(cardGrid.Opacity < 1.0,
                                "The TUNING card grid must be dimmed when PawnIO is not ready.");
                        }
                    }

                    // TUNING + official signed IntelMSR.bin limits: MSR 0x774 (SPEED EPP) and
                    // 0x1FC (BD PROCHOT) are rejected by the module and 0x194 (OC lock) cannot be
                    // read. The view must say so: slider collapsed behind an explicit note, BD
                    // PROCHOT disabled with a note, OC LOCK = N/A instead of a fake UNLOCKED.
                    var limitedTemplate = Assert.IsType<DataTemplate>(
                        app.TryFindResource(new DataTemplateKey(typeof(TuningViewModel))));
                    var limitedPawn = new FakePawnIoOcService
                    {
                        IsReady = true,
                        IsEnabled = true,
                        IsOverclockingLockKnown = false,
                        SupportsSpeedShiftEpp = false,
                        SupportsBdProchot = false
                    };
                    using var limitedVm = new TuningViewModel(limitedPawn, new FakeProfileStore(), new FakeLog());
                    var limitedView = Assert.IsType<TuningView>(limitedTemplate.LoadContent());
                    limitedView.DataContext = limitedVm;
                    limitedView.Measure(sizes[0]);
                    limitedView.Arrange(new Rect(sizes[0]));
                    limitedView.UpdateLayout();
                    app.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);

                    var limitedSliders = new List<Slider>();
                    CollectVisualChildren(limitedView, limitedSliders);
                    var eppSlider = Assert.Single(limitedSliders, s => string.Equals(
                        AutomationProperties.GetName(s), "Speed Shift EPP slider", StringComparison.Ordinal));
                    Assert.Equal(Visibility.Collapsed, eppSlider.Visibility);

                    var limitedTexts = new List<TextBlock>();
                    CollectVisualChildren(limitedView, limitedTexts);
                    var eppNote = Assert.Single(limitedTexts, t => string.Equals(AutomationProperties.GetName(t),
                        "Speed Shift EPP unsupported note", StringComparison.Ordinal));
                    Assert.Equal(Visibility.Visible, eppNote.Visibility);
                    Assert.Equal(limitedVm.EppUnsupportedNote, eppNote.Text);
                    var bdProchotNote = Assert.Single(limitedTexts, t => string.Equals(AutomationProperties.GetName(t),
                        "BD PROCHOT unsupported note", StringComparison.Ordinal));
                    Assert.Equal(Visibility.Visible, bdProchotNote.Visibility);
                    Assert.Equal(limitedVm.BdProchotUnsupportedNote, bdProchotNote.Text);
                    var ocLockState = Assert.Single(limitedTexts, t => string.Equals(
                        AutomationProperties.GetName(t), "OC lock state", StringComparison.Ordinal));
                    Assert.Equal("N/A", ocLockState.Text);

                    // No half-alive controls: the EPP value box and the BD PROCHOT checkbox are
                    // hidden (collapsed), not merely disabled, while their registers are unavailable.
                    var limitedBoxes = new List<TextBox>();
                    CollectVisualChildren(limitedView, limitedBoxes);
                    var eppBox = Assert.Single(limitedBoxes, b => string.Equals(
                        AutomationProperties.GetName(b), "Speed Shift EPP", StringComparison.Ordinal));
                    Assert.Equal(Visibility.Collapsed, eppBox.Visibility);

                    var limitedChecks = new List<CheckBox>();
                    CollectVisualChildren(limitedView, limitedChecks);
                    var bdProchotBox = Assert.Single(limitedChecks, c => string.Equals(
                        AutomationProperties.GetName(c), "BD PROCHOT", StringComparison.Ordinal));
                    Assert.Equal(Visibility.Collapsed, bdProchotBox.Visibility);

                    // Without a base multiplier (probe reported 0) every ratio slider starts at 8x.
                    Assert.Equal(8, limitedSliders.Count(s => s.Minimum == 8));

                    // The operation status line stays hidden until an APPLY / READ has a result,
                    // then reports the refused write instead of a blanket "applied".
                    var statusBorders = new List<Border>();
                    CollectVisualChildren(limitedView, statusBorders);
                    var statusBorder = Assert.Single(statusBorders, b => string.Equals(
                        AutomationProperties.GetName(b), "Tuning operation status", StringComparison.Ordinal));
                    Assert.NotEqual(Visibility.Visible, statusBorder.Visibility);
                    limitedVm.ApplyNowCommand.Execute(null); // the fake refuses every write
                    limitedView.UpdateLayout();
                    app.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                    Assert.Equal(Visibility.Visible, statusBorder.Visibility);
                    Assert.True(limitedVm.OperationStatusIsError);

                    // The other probe result: a module whose allow-list contains 0x774 and 0x1FC.
                    // The controls are live again, the N/A notes are collapsed, and the six core
                    // ratio sliders start at the base multiplier the backend reported (37x here)
                    // while the two ring sliders keep their full 8..53 range.
                    var capablePawn = new FakePawnIoOcService
                    {
                        IsReady = true,
                        IsEnabled = true,
                        IsOverclockingLockKnown = true,
                        MaxNonTurboRatio = 37,
                        SupportsSpeedShiftEpp = true,
                        SupportsBdProchot = true
                    };
                    using var capableVm = new TuningViewModel(capablePawn, new FakeProfileStore(), new FakeLog());
                    var capableView = Assert.IsType<TuningView>(limitedTemplate.LoadContent());
                    capableView.DataContext = capableVm;
                    capableView.Measure(sizes[0]);
                    capableView.Arrange(new Rect(sizes[0]));
                    capableView.UpdateLayout();
                    app.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);

                    var capableSliders = new List<Slider>();
                    CollectVisualChildren(capableView, capableSliders);
                    var liveEppSlider = Assert.Single(capableSliders, s => string.Equals(
                        AutomationProperties.GetName(s), "Speed Shift EPP slider", StringComparison.Ordinal));
                    Assert.Equal(Visibility.Visible, liveEppSlider.Visibility);
                    Assert.Equal(6, capableSliders.Count(s => s.Minimum == 37));
                    Assert.Equal(2, capableSliders.Count(s => s.Minimum == 8));

                    var capableBoxes = new List<TextBox>();
                    CollectVisualChildren(capableView, capableBoxes);
                    var liveEppBox = Assert.Single(capableBoxes, b => string.Equals(
                        AutomationProperties.GetName(b), "Speed Shift EPP", StringComparison.Ordinal));
                    Assert.Equal(Visibility.Visible, liveEppBox.Visibility);
                    Assert.True(liveEppBox.IsEnabled);

                    var capableChecks = new List<CheckBox>();
                    CollectVisualChildren(capableView, capableChecks);
                    var liveBdProchot = Assert.Single(capableChecks, c => string.Equals(
                        AutomationProperties.GetName(c), "BD PROCHOT", StringComparison.Ordinal));
                    Assert.Equal(Visibility.Visible, liveBdProchot.Visibility);
                    Assert.True(liveBdProchot.IsEnabled);

                    var capableTexts = new List<TextBlock>();
                    CollectVisualChildren(capableView, capableTexts);
                    Assert.All(capableTexts.Where(t =>
                            string.Equals(AutomationProperties.GetName(t), "Speed Shift EPP unsupported note", StringComparison.Ordinal) ||
                            string.Equals(AutomationProperties.GetName(t), "BD PROCHOT unsupported note", StringComparison.Ordinal)),
                        t => Assert.Equal(Visibility.Collapsed, t.Visibility));
                    var liveOcLock = Assert.Single(capableTexts, t => string.Equals(
                        AutomationProperties.GetName(t), "OC lock state", StringComparison.Ordinal));
                    Assert.Equal("UNLOCKED", liveOcLock.Text);

                    // TCC OFFSET (MSR 0x1A2 bits 27:24): with a module that can write the register the
                    // slider, the value box and the effective-limit line are visible; with a read-only
                    // 0x1A2 (IntelMSR.bin before 0.2.12) all three collapse behind an explicit N/A note.
                    foreach (var writable in new[] { true, false })
                    {
                        var tccPawn = new FakePawnIoOcService
                        {
                            IsReady = true, SupportsTccActivationOffset = writable, TjMaxC = 100, TccActivationOffsetC = 0
                        };
                        using var tccVm = new TuningViewModel(tccPawn, new FakeProfileStore(), new FakeLog());
                        var tccView = Assert.IsType<TuningView>(limitedTemplate.LoadContent());
                        tccView.DataContext = tccVm;
                        tccView.Measure(sizes[0]);
                        tccView.Arrange(new Rect(sizes[0]));
                        tccView.UpdateLayout();
                        app.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);

                        var expected = writable ? Visibility.Visible : Visibility.Collapsed;
                        var tccSliders = new List<Slider>();
                        CollectVisualChildren(tccView, tccSliders);
                        var tccSlider = Assert.Single(tccSliders, s => string.Equals(
                            AutomationProperties.GetName(s), "TCC activation offset slider", StringComparison.Ordinal));
                        Assert.Equal(expected, tccSlider.Visibility);
                        Assert.Equal(0, tccSlider.Minimum);
                        Assert.Equal(15, tccSlider.Maximum);

                        var tccBoxes = new List<TextBox>();
                        CollectVisualChildren(tccView, tccBoxes);
                        var tccBox = Assert.Single(tccBoxes, b => string.Equals(
                            AutomationProperties.GetName(b), "TCC activation offset", StringComparison.Ordinal));
                        Assert.Equal(expected, tccBox.Visibility);

                        var tccTexts = new List<TextBlock>();
                        CollectVisualChildren(tccView, tccTexts);
                        var tccLimit = Assert.Single(tccTexts, t => string.Equals(
                            AutomationProperties.GetName(t), "TCC effective limit", StringComparison.Ordinal));
                        Assert.Equal(expected, tccLimit.Visibility);
                        var tccNote = Assert.Single(tccTexts, t => string.Equals(
                            AutomationProperties.GetName(t), "TCC offset unsupported note", StringComparison.Ordinal));
                        Assert.Equal(writable ? Visibility.Collapsed : Visibility.Visible, tccNote.Visibility);

                        // The tooltip must be a bindable instance property: as a const the {Binding} could
                        // not resolve, so none of the TCC OFFSET controls showed any tooltip.
                        Assert.Equal(tccVm.TccOffsetToolTip, tccSlider.ToolTip as string);
                        Assert.Equal(tccVm.TccOffsetToolTip, tccBox.ToolTip as string);
                        Assert.Equal(tccVm.TccOffsetToolTip, tccNote.ToolTip as string);

                        if (writable) Assert.Equal("TJ MAX LIMIT: 100 °C (offset 0 °C)", tccLimit.Text);
                        else Assert.Equal(tccVm.TccOffsetUnsupportedNote, tccNote.Text);
                    }

                    // STAGE 1 polish: the readability scale comes from the root LayoutTransform
                    // (WindowScale), not from a giant outer Viewbox or per-control inflation.
                    AssertStyleDouble(app, "TechTabItem", Control.FontSizeProperty, 11);
                    AssertStyleDouble(app, "TechCheckBox", Control.FontSizeProperty, 10.5);

                    // LEDS zone artwork is capped for the logical baseline shell so it can
                    // never balloon into a giant neon blob, whatever the RootScale is.
                    var ledView = new LedView();
                    ledView.Measure(new Size(1460, 850));
                    ledView.Arrange(new Rect(0, 0, 1460, 850));
                    ledView.UpdateLayout();
                    var frontBoxes = new List<Viewbox>();
                    CollectVisualChildren(ledView, frontBoxes);
                    Assert.Contains(frontBoxes, box => Math.Abs(box.MaxHeight - 280) < 0.1);

                    var sideTemplate = Assert.IsType<DataTemplate>(ledView.Resources["SidePanelTemplate"]);
                    var sideContent = Assert.IsAssignableFrom<FrameworkElement>(sideTemplate.LoadContent());
                    sideContent.Measure(new Size(400, 600));
                    sideContent.Arrange(new Rect(0, 0, 400, 600));
                    sideContent.UpdateLayout();
                    var sideBoxes = new List<Viewbox>();
                    CollectVisualChildren(sideContent, sideBoxes);
                    Assert.Contains(sideBoxes, box => Math.Abs(box.MaxHeight - 285) < 0.1);

                    // THERMALS tile: the control chrome is one single 40 px line, and the curve
                    // row is uncapped but has a floor, so the plots fill the space the window
                    // gives them without becoming towers.
                    var tile = new FanTileControl();
                    var tileBorder = Assert.IsType<Border>(tile.Content);
                    var tileGrid = Assert.IsType<Grid>(tileBorder.Child);
                    Assert.Equal(34, tileGrid.RowDefinitions[0].Height.Value);
                    Assert.Equal(40, tileGrid.RowDefinitions[1].Height.Value);
                    Assert.Equal(164, tileGrid.RowDefinitions[2].MinHeight);
                    Assert.True(double.IsPositiveInfinity(tileGrid.RowDefinitions[2].MaxHeight));
                    // The three slider rows collapsed into one compact timing row plus the
                    // ZERO RPM / RPM FILTER switches row.
                    Assert.Equal(7, tileGrid.RowDefinitions.Count);
                    Assert.Equal(46, tileGrid.RowDefinitions[5].Height.Value);
                    Assert.Equal(22, tileGrid.RowDefinitions[6].Height.Value);
                    Assert.IsType<TextBox>(tile.FindName("HysteresisBox"));
                    Assert.IsType<TextBox>(tile.FindName("SmoothingBox"));
                    Assert.IsType<TextBox>(tile.FindName("FallRateBox"));

                    // The timing labels keep their plain-language tooltip and accessibility
                    // HelpText in the new three-column layout; sliders are gone entirely.
                    var allTexts = new List<TextBlock>();
                    CollectVisualChildren(view, allTexts);
                    var timingLabels = new[]
                    {
                        (Text: "HYSTERESIS", ToolTip: FanEditorViewModel.HysteresisToolTip),
                        (Text: "SMOOTHING", ToolTip: FanEditorViewModel.SmoothingToolTip),
                        (Text: "FALL RATE", ToolTip: FanEditorViewModel.FallRateToolTip)
                    };
                    foreach (var label in timingLabels)
                    {
                        var matches = allTexts
                            .Where(t => string.Equals(t.ToolTip as string, label.ToolTip, StringComparison.Ordinal))
                            .ToList();
                        Assert.NotEmpty(matches);
                        Assert.All(matches, text =>
                        {
                            Assert.Equal(label.ToolTip, AutomationProperties.GetHelpText(text));
                            Assert.Equal(label.Text, text.Text);
                            Assert.False(string.IsNullOrWhiteSpace(text.Text));
                        });
                    }
                    var timingSliders = new List<Slider>();
                    CollectVisualChildren(tile, timingSliders);
                    Assert.Empty(timingSliders);

                    // MainWindow itself: the real shell must construct through the same
                    // MainViewModel graph App builds at startup and lay out at the logical
                    // 1460x850 baseline without a XAML parse or layout exception. The startup
                    // tab (LEDS) instantiates its module view through the App DataTemplate.
                    var shellLog = new FakeLog();
                    var shellSettings = new AppSettings();
                    var shellHardware = new FakeHardware { Cpu = 41, Gpu = 47, Chassis = 43 };
                    var shellEngine = TestFakes.CreateFanEngine(shellHardware, shellLog);
                    var shellLed = new LedControllerService(shellHardware, shellLog);
                    shellLed.Initialize(shellSettings);
                    var shellLedVm = new LedViewModel(shellLed, new FakeProfileStore(), shellLog, shellSettings);
                    var shellThermalVm = new ThermalsViewModel(shellEngine, new FakeProfileStore(), shellLog);
                    var shellTuningVm = new TuningViewModel(new FakePawnIoOcService(),
                        new FakeProfileStore(), shellLog, shellSettings);
                    var shellSensorsVm = new SensorsViewModel(new FakeSensorService(), shellLog, null);
                    var shellMiscVm = new MiscViewModel(shellLog, shellHardware, new FakeAutostartService(),
                        shellLed, shellEngine, shellThermalVm, null, "TEST_APPDIR");
                    var shellVm = new MainViewModel(shellHardware, shellEngine, shellLed,
                        shellLedVm, shellThermalVm, shellTuningVm, shellSensorsVm, shellMiscVm, shellSettings);
                    var window = new MainWindow(shellVm);
                    // A Window only produces a real layout pass once its HWND exists, so the
                    // shell is shown briefly (the STA test thread owns no message pump beyond
                    // this synchronous pass), verified, and closed again.
                    window.Show();
                    window.UpdateLayout();
                    Assert.True(window.ActualWidth > 0, "MainWindow failed to arrange at the logical baseline.");
                    Assert.NotNull(window.Content);
                    window.Close();
                    shellEngine.Dispose();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    engine?.Dispose();
                    app?.Dispatcher.InvokeShutdown();
                }
            });

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA XAML load test timed out.");

            if (failure != null)
                throw new XunitException("THERMALS XAML load failed:\n" + failure);
        }

        private static void AssertStyleDouble(Application app, string key, DependencyProperty property, double expected)
        {
            var style = Assert.IsType<Style>(app.TryFindResource(key));
            var setter = style.Setters.OfType<Setter>().FirstOrDefault(s => s.Property == property);
            Assert.NotNull(setter);
            Assert.Equal(expected,
                Convert.ToDouble(setter.Value, System.Globalization.CultureInfo.InvariantCulture), 3);
        }

        /// <summary>
        /// Pumps the STA test thread's dispatcher until every queued binding, layout and Loaded
        /// operation below background priority has run, so assertions can read real binding
        /// values instead of empty defaults.
        /// </summary>
        private static void PumpDispatcher(Window window)
        {
            var frame = new DispatcherFrame();
            window.Dispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }

        private static void CollectVisualChildren<T>(DependencyObject root, List<T> items) where T : DependencyObject
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match) items.Add(match);
                CollectVisualChildren(child, items);
            }
        }

        private static void CollectVisualChildren(DependencyObject root, List<Path> paths)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is Path path) paths.Add(path);
                CollectVisualChildren(child, paths);
            }
        }
    }
}

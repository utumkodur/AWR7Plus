using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace AWR7Plus.Tests
{
    /// <summary>
    /// Windows logoff / shutdown must never hang on the modal unsaved-changes prompt: the
    /// blocked window would stall the whole session teardown while the fans stay in MANUAL PWM.
    /// ExitTool tears the application down, so these guards inspect the source structure.
    /// The same applies to K-25 (event detaching): App is a WPF Application and only one can
    /// exist per AppDomain, so its shutdown wiring is verified on the source as well.
    /// </summary>
    public sealed class ExitSafetyTests
    {
        private const string AppSourcePath = @"src\AWR7Plus\App.xaml.cs";
        private const string ExitToolSignature = "private void ExitTool(bool promptPending = true)";
        private const string DetachEventsSignature = "private void DetachEvents()";

        [Fact]
        public void App_HooksSessionEndingWithImmediateExitWithoutPrompt()
        {
            var source = ReadSource(AppSourcePath);

            // K-25: the hook is a stored delegate, so DetachEvents can take it off again.
            var subscription = "SessionEnding += (_sessionEnding = OnSessionEnding);";
            Assert.Contains(subscription, source, StringComparison.Ordinal);

            // The hook belongs to the startup pipeline, right after the UI exception handler.
            var handler = source.IndexOf("DispatcherUnhandledException +=", StringComparison.Ordinal);
            Assert.True(handler >= 0, "DispatcherUnhandledException subscription not found.");
            Assert.True(source.IndexOf(subscription, StringComparison.Ordinal) > handler,
                "SessionEnding must be subscribed in StartupCore after DispatcherUnhandledException.");

            // The hook itself leaves at once: no pending-changes prompt can block the teardown.
            var sessionEnding = ExtractMethodBody(source,
                "private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)");
            Assert.Contains("ExitTool(promptPending: false)", sessionEnding, StringComparison.Ordinal);

            // A default ExitTool keeps the prompt: tray Exit and window close still ask.
            Assert.Contains("private void ExitTool(bool promptPending = true)", source,
                StringComparison.Ordinal);
            Assert.Contains("_tray.ExitRequested += (_trayExitRequested = OnTrayExitRequested);", source,
                StringComparison.Ordinal);
            Assert.Contains("_mainVm.CloseRequested += (_mainCloseRequested = OnMainCloseRequested);", source,
                StringComparison.Ordinal);
            Assert.Contains("ExitTool();", ExtractMethodBody(source, "private void OnTrayExitRequested(object sender, EventArgs e)"),
                StringComparison.Ordinal);
            Assert.Contains("ExitTool();", ExtractMethodBody(source, "private void OnMainCloseRequested(object sender, EventArgs e)"),
                StringComparison.Ordinal);
        }

        [Fact]
        public void ExitTool_SkipsPendingDialogsWhenPromptIsNotAllowed()
        {
            var body = ExtractMethodBody(ReadSource(AppSourcePath), ExitToolSignature);

            const string guard = "if (promptPending)";
            var guardIndex = body.IndexOf(guard, StringComparison.Ordinal);
            Assert.True(guardIndex >= 0,
                "ExitTool must wrap the PendingDialogs loop in if (promptPending).");
            var guarded = ExtractBlockAt(body, guardIndex + guard.Length);

            // The only place a blocking prompt may be raised is inside the guard.
            Assert.Contains("PendingDialogs.Ask(module.Title)", guarded, StringComparison.Ordinal);
            Assert.Equal(1, CountOccurrences(body, "PendingDialogs.Ask"));
            Assert.Equal(CountOccurrences(body, "PendingDialogs.Ask"),
                CountOccurrences(guarded, "PendingDialogs.Ask"));

            // With promptPending: false the flow continues straight to BIOS Auto restoration.
            var exiting = body.IndexOf("_exiting = true;", StringComparison.Ordinal);
            var autoRestore = body.IndexOf("_fans.Stop(restoreAuto: true)", StringComparison.Ordinal);
            Assert.True(exiting > guardIndex, "ExitTool must set _exiting after the prompt guard.");
            Assert.True(autoRestore > exiting,
                "ExitTool must restore BIOS Auto (0x00000101) after skipping the prompt.");
            Assert.Equal(1, CountOccurrences(body, "_fans.Stop(restoreAuto: true)"));
        }

        // ---- K-25: every subscription is stored and detached again on exit ------------------

        [Fact]
        public void ExitTool_DetachesEventsAfterTheFanStopAndBeforeTheFirstDispose()
        {
            var body = ExtractMethodBody(ReadSource(AppSourcePath), ExitToolSignature);

            var fanStop = body.IndexOf("_fans.Stop(restoreAuto: true)", StringComparison.Ordinal);
            var detach = body.IndexOf("DetachEvents();", StringComparison.Ordinal);
            var firstDispose = body.IndexOf(".Dispose()", StringComparison.Ordinal);

            // With the engine stopped none of its events can fire any more; from here on nothing
            // may reach an object that is about to be disposed.
            Assert.True(fanStop >= 0, "Fan stop not found in ExitTool.");
            Assert.True(detach > fanStop, "DetachEvents() must run after the fan engine stopped.");
            Assert.True(firstDispose > detach, "DetachEvents() must run before the first Dispose().");
            Assert.Equal(1, CountOccurrences(body, "DetachEvents();"));
        }

        [Fact]
        public void ExitTool_KeepsTheCrashHandlersArmedUntilEverythingIsTornDown()
        {
            var body = ExtractMethodBody(ReadSource(AppSourcePath), ExitToolSignature);

            var lastDispose = body.LastIndexOf("_log.Dispose()", StringComparison.Ordinal);
            var domainDetach = body.IndexOf(
                "AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;", StringComparison.Ordinal);
            var taskDetach = body.IndexOf(
                "TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;", StringComparison.Ordinal);
            var shutdown = body.IndexOf("Shutdown();", StringComparison.Ordinal);

            Assert.True(domainDetach > lastDispose,
                "AppDomain.UnhandledException must stay subscribed until every service is disposed.");
            Assert.True(taskDetach > domainDetach, "TaskScheduler.UnobservedTaskException must be detached as well.");
            Assert.True(shutdown > taskDetach, "Both crash handlers go right before Shutdown().");
        }

        [Fact]
        public void App_Subscriptions_OnlyEverUseStoredDelegates()
        {
            // An anonymous lambda can never be unsubscribed. Every "+=" in App.xaml.cs must
            // therefore either hand over a stored delegate, += (_field = OnHandler), or (for the
            // two process-wide crash handlers) a named method that DetachEvents removes by name.
            var source = ReadSource(AppSourcePath);
            var subscriptions = Regex.Matches(source, @"\+=\s*([^\r\n]*)");

            Assert.True(subscriptions.Count >= 25, $"Expected every startup subscription, found {subscriptions.Count}.");
            foreach (Match match in subscriptions)
            {
                var rightHandSide = match.Groups[1].Value.Trim();
                var stored = Regex.IsMatch(rightHandSide, @"^\(\s*_\w+\s*=\s*On\w+\s*\)\s*;$");
                var namedMethod = Regex.IsMatch(rightHandSide, @"^On\w+\s*;$");
                Assert.True(stored || namedMethod,
                    $"Subscription must use a stored delegate, found: '+= {rightHandSide}'");
            }
        }

        [Fact]
        public void DetachEvents_RemovesAndClearsEveryStoredSubscription()
        {
            var source = ReadSource(AppSourcePath);
            var body = ExtractMethodBody(source, DetachEventsSignature);

            // Every delegate stored at subscription time: += (_slot = OnHandler). One slot per
            // subscription, so two events can never share (and detach) the same delegate.
            var slots = Regex.Matches(source, @"\+=\s*\(\s*(_\w+)\s*=")
                .Cast<Match>().Select(m => m.Groups[1].Value).ToList();
            Assert.NotEmpty(slots);
            Assert.Equal(slots.Count, slots.Distinct().Count());

            foreach (var slot in slots)
            {
                // Removed with the very same delegate ...
                Assert.True(Regex.IsMatch(body, @"-=\s*" + Regex.Escape(slot) + @"\s*;"),
                    $"DetachEvents() never unsubscribes {slot}.");
                // ... and cleared, which is what makes a repeated call a harmless no-op.
                Assert.Contains(slot + " = null;", body, StringComparison.Ordinal);
            }

            // The two crash handlers are detached by name in ExitTool, after the teardown.
            var exitBody = ExtractMethodBody(source, ExitToolSignature);
            Assert.Contains("AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;", exitBody,
                StringComparison.Ordinal);
            Assert.Contains("TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;", exitBody,
                StringComparison.Ordinal);
        }

        [Fact]
        public void DetachEvents_CoversTheStaticAndLateStartUpPublishers()
        {
            var body = ExtractMethodBody(ReadSource(AppSourcePath), DetachEventsSignature);

            // A static event would keep the App alive for the whole process lifetime.
            Assert.Contains("ColorDialogs.ColorAccepted -= _colorAccepted;", body, StringComparison.Ordinal);
            // The last view models built by StartupCore are the easiest ones to forget.
            Assert.Contains("_tuningVm.SettingsChanged -= _tuningSettingsChanged;", body, StringComparison.Ordinal);
            Assert.Contains("_thermalVm.CpuSmartSettingsChanged -= _thermalCpuSmartSettingsChanged;", body,
                StringComparison.Ordinal);
            Assert.Contains("_miscVm.AutoStartEnabledChanged -= _miscAutoStartEnabledChanged;", body,
                StringComparison.Ordinal);
            Assert.Contains("_sensorsVm.ColumnWidthsChanged -= _sensorsColumnWidthsChanged;", body,
                StringComparison.Ordinal);
        }

        [Fact]
        public void DetachEvents_DropsTheTrayCallbacks_AndTheTrayInvokesThemNullSafely()
        {
            var body = ExtractMethodBody(ReadSource(AppSourcePath), DetachEventsSignature);
            var traySource = ReadSource(@"src\AWR7Plus\Services\TrayService.cs");

            // The tray callbacks are plain delegate properties: setting them to null is the detach.
            var callbacks = new[]
            {
                "GlobalColorChanged", "GlobalBrightnessChanged", "LedProfileSelected", "ThermalProfileSelected",
                "BiosAutoSelected", "LedProfileNames", "ThermalProfileNames", "IsBiosAutoActive", "TelemetryProvider"
            };
            foreach (var callback in callbacks)
                Assert.Contains("_tray." + callback + " = null;", body, StringComparison.Ordinal);

            // That is only safe while the tray never invokes a callback unguarded: every use must
            // be a null-conditional invocation or go through the SafeNames helper.
            var unguarded = Regex.Matches(traySource,
                @"(?<![?.\w])(" + string.Join("|", callbacks) + @")\s*(?:\(|\.Invoke\()");
            Assert.Empty(unguarded);
        }

        private static string ExtractMethodBody(string source, string signature)
        {
            var start = source.IndexOf(signature, StringComparison.Ordinal);
            Assert.True(start >= 0, $"Missing method signature: {signature}");
            return ExtractBlockAt(source, start + signature.Length);
        }

        private static string ExtractBlockAt(string text, int startIndex)
        {
            var open = text.IndexOf('{', startIndex);
            Assert.True(open >= 0, "Expected an opening brace after the method signature.");

            var depth = 0;
            for (var i = open; i < text.Length; i++)
            {
                if (text[i] == '{') depth++;
                else if (text[i] == '}')
                {
                    depth--;
                    if (depth == 0) return text.Substring(open + 1, i - open - 1);
                }
            }

            throw new InvalidOperationException("Unbalanced braces while reading the ExitTool source.");
        }

        private static int CountOccurrences(string text, string token)
            => text.Split(new[] { token }, StringSplitOptions.None).Length - 1;

        private static string ReadSource(string relativePath)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "AWR7Plus.sln")))
                directory = directory.Parent;

            Assert.NotNull(directory);
            var path = Path.Combine(directory.FullName, relativePath);
            Assert.True(File.Exists(path), $"Missing source file: {path}");
            return File.ReadAllText(path);
        }
    }
}

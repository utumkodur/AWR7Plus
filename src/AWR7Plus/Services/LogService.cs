using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using AWR7Plus.Models;

namespace AWR7Plus.Services
{
    /// <summary>
    /// Full diagnostics go to logs\awr7plus_YYYYMMDD.log. Writes are buffered and flushed every
    /// 30 seconds (or on exit/fatal error) so high-frequency WMI tracing cannot keep the HDD busy.
    /// Only explicit user actions (LogService.User) are mirrored into the MISC console.
    /// </summary>
    public sealed class LogService : ILogService
    {
        private readonly object _gate = new object();
        private readonly string _logDirectory;
        private readonly string _file;
        // Display strings are built at flush time, not inside every hardware/log call.
        private readonly List<LogEntry> _pending = new List<LogEntry>();
        private readonly System.Timers.Timer _flushTimer;
        private const int MaxEntries = 600;
        private const int FlushEveryMs = 30000;
        private const int FlushAtEntries = 512;
        private const int MaxBufferedEntries = 8192;
        private bool _disposed;

        public ObservableCollection<LogEntry> Entries { get; } = new ObservableCollection<LogEntry>();

        public LogService(string appDirectory)
        {
            _logDirectory = Path.Combine(appDirectory, "logs");
            Directory.CreateDirectory(_logDirectory);
            _file = Path.Combine(_logDirectory, $"awr7plus_{DateTime.Now:yyyyMMdd}.log");

            _flushTimer = new System.Timers.Timer(FlushEveryMs) { AutoReset = true };
            _flushTimer.Elapsed += (_, _) => Flush();
            _flushTimer.Start();

            Info($"{AppInfo.Name} v{AppInfo.FullVersion} started - {AppInfo.HardwareId}");
        }

        public void User(string message) => Add(LogLevel.User, message, showInConsole: true);
        public void Info(string message) => Add(LogLevel.Info, message, showInConsole: false);
        public void Hardware(string message) => Add(LogLevel.Hardware, message, showInConsole: false);
        public void Debug(string message) => Add(LogLevel.Debug, message, showInConsole: false);
        public void Warn(string message) => Add(LogLevel.Warn, message, showInConsole: false);
        public void Error(string message) => Add(LogLevel.Error, message, showInConsole: false);

        public void ClearConsole()
        {
            void Clear() => Entries.Clear();
            try
            {
                var app = Application.Current;
                if (app != null && app.Dispatcher.CheckAccess()) Clear();
                else if (app != null) app.Dispatcher.Invoke(Clear);
                else Clear();
            }
            catch { /* shutdown in progress */ }
        }

        /// <summary>Deletes every file under logs, including sensor reports. Directories stay in place.</summary>
        public void ClearLogs()
        {
            lock (_gate)
            {
                // Pending lines belong to the deleted log session; do not flush them back.
                _pending.Clear();
                try
                {
                    foreach (var file in Directory.EnumerateFiles(_logDirectory, "*", SearchOption.AllDirectories))
                        File.Delete(file);
                }
                catch { /* logging must never break hardware control */ }
            }
        }

        /// <summary>Writes buffered diagnostics to the daily log file.</summary>
        public void Flush()
        {
            if (_disposed) return;
            lock (_gate) FlushLocked();
        }

        private void Add(LogLevel level, string message, bool showInConsole)
        {
            var entry = new LogEntry { Time = DateTime.Now, Level = level, Message = message ?? string.Empty };

            if (showInConsole)
            {
                void AppendToUi()
                {
                    Entries.Add(entry);
                    while (Entries.Count > MaxEntries) Entries.RemoveAt(0);
                }

                try
                {
                    var app = Application.Current;
                    if (app != null && app.Dispatcher.CheckAccess()) AppendToUi();
                    // Background threads (fan engine, alert pulse, fades) must never block on
                    // the UI thread: a busy dispatcher would stall hardware control loops.
                    else if (app != null) app.Dispatcher.InvokeAsync(AppendToUi);
                    else AppendToUi();
                }
                catch
                {
                    // Shutdown in progress - the file log still receives the entry.
                }
            }

            lock (_gate)
            {
                if (_disposed) return;
                _pending.Add(entry);
                if (_pending.Count >= FlushAtEntries) FlushLocked();
                if (_pending.Count > MaxBufferedEntries)
                    _pending.RemoveRange(0, _pending.Count - MaxBufferedEntries);
            }
        }

        private void FlushLocked()
        {
            if (_pending.Count == 0) return;
            try
            {
                var lines = new string[_pending.Count];
                for (var i = 0; i < _pending.Count; i++) lines[i] = _pending[i].Display;
                File.AppendAllLines(_file, lines);
                _pending.Clear();
            }
            catch
            {
                // Keep the buffer and retry on the next tick; logging must never break control.
            }
        }

        public void Dispose()
        {
            _flushTimer.Stop();
            _flushTimer.Dispose();
            lock (_gate)
            {
                FlushLocked();
                _disposed = true;
            }
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AWR7Plus.Models
{
    /// <summary>Minimal INotifyPropertyChanged base shared by models and view models.</summary>
    public abstract class ObservableObject : INotifyPropertyChanged
    {
        // One args object per property name, not one allocation per notification. Telemetry
        // updates are frequent, so this keeps the hot path free of short-lived event args.
        private static readonly ConcurrentDictionary<string, PropertyChangedEventArgs> Args =
            new ConcurrentDictionary<string, PropertyChangedEventArgs>(StringComparer.Ordinal);

        public event PropertyChangedEventHandler PropertyChanged;

        protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string name = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            OnPropertyChanged(name);
            return true;
        }

        protected void OnPropertyChanged([CallerMemberName] string name = null)
            => PropertyChanged?.Invoke(this, Args.GetOrAdd(name ?? string.Empty,
                static key => new PropertyChangedEventArgs(key)));
    }
}

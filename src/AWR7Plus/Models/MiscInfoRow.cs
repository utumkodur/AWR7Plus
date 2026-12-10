using System;

namespace AWR7Plus.Models
{
    /// <summary>
    /// One aligned key/value line in the MISC system-details cards. The key is fixed; the value
    /// can be refreshed in place so a subsystem rebuild never recreates the row objects.
    /// </summary>
    public sealed class MiscInfoRow : ObservableObject
    {
        public MiscInfoRow(string key, string value)
        {
            Key = key ?? string.Empty;
            _value = value ?? string.Empty;
        }

        public string Key { get; private set; }

        private string _value;
        public string Value => _value;

        /// <summary>
        /// In-place key refresh (the one availability-dependent MISC row switches between
        /// Instance and Error). Returns true only when the text actually changed.
        /// </summary>
        public bool SetKey(string key)
        {
            key ??= string.Empty;
            if (string.Equals(Key, key, StringComparison.Ordinal)) return false;
            Key = key;
            OnPropertyChanged(nameof(Key));
            return true;
        }

        /// <summary>
        /// In-place value refresh. Returns true only when the text actually changed, so a
        /// subsystem rebuild can skip every notification when nothing moved.
        /// </summary>
        public bool SetValue(string value)
        {
            value ??= string.Empty;
            if (string.Equals(_value, value, StringComparison.Ordinal)) return false;
            _value = value;
            OnPropertyChanged(nameof(Value));
            return true;
        }
    }
}

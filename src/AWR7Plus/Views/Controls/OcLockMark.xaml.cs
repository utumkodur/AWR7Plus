using System.Windows;
using System.Windows.Controls;

namespace AWR7Plus.Views.Controls
{
    /// <summary>
    /// Padlock-only icon for OC lock state: open (unlocked) or closed (locked).
    /// No animation - static icon that changes appearance based on IsActive.
    /// </summary>
    public partial class OcLockMark : UserControl
    {
        public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
            nameof(IsActive), typeof(bool), typeof(OcLockMark),
            new PropertyMetadata(false));

        public bool IsActive
        {
            get => (bool)GetValue(IsActiveProperty);
            set => SetValue(IsActiveProperty, value);
        }
    }
}
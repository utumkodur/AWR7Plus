using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AWR7Plus.Views
{
    /// <summary>
    /// TUNING tab: optional PawnIO overclocking surface. All controls bind straight to
    /// TuningViewModel; there is no code-behind logic beyond constructing the view.
    /// </summary>
    public partial class TuningView : UserControl
    {
        public TuningView()
        {
            InitializeComponent();
        }

        /// <summary>
        /// Forces a complete refresh of all bindings in the visual tree.
        /// Call this after changing DataContext to ensure bindings are re-evaluated.
        /// </summary>
        public void RefreshBindings()
        {
            // Force binding refresh by toggling IsEnabled on each element
            foreach (var element in GetVisualChildren())
            {
                if (element is FrameworkElement fe)
                {
                    try
                    {
                        // Toggle IsEnabled to force WPF to re-evaluate all bindings
                        bool isEnabled = (bool)fe.GetValue(System.Windows.FrameworkElement.IsEnabledProperty);
                        fe.SetValue(System.Windows.FrameworkElement.IsEnabledProperty, !isEnabled);
                        fe.SetValue(System.Windows.FrameworkElement.IsEnabledProperty, isEnabled);
                    }
                    catch { /* Ignore if not available */ }
                }
            }
        }

        private IEnumerable<object> GetVisualChildren()
        {
            // Add direct children using VisualTreeHelper with proper casting
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(this); i++)
            {
                var child = VisualTreeHelper.GetChild(this, i);
                yield return child;
                
                // Recursively get all descendants
                foreach (var descendant in GetVisualChildren(child))
                {
                    yield return descendant;
                }
            }
        }

        private IEnumerable<object> GetVisualChildren(DependencyObject parent)
        {
            // Add direct children of this element
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                yield return child;
                
                // Recursively get descendants
                foreach (var descendant in GetVisualChildren(child))
                {
                    yield return descendant;
                }
            }
        }
    }
}

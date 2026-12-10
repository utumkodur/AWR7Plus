using System;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using AWR7Plus.ViewModels;

namespace AWR7Plus.Views
{
    public partial class MiscView : UserControl
    {
        private INotifyCollectionChanged _currentEntries;

        public MiscView()
        {
            InitializeComponent();
            DataContextChanged += (_, _) => HookConsole();
            Loaded += (_, _) => { HookConsole(); ScrollToEnd(); };
            Unloaded += (_, _) => UnhookConsole();
        }

        private void HookConsole()
        {
            var entries = (DataContext as MiscViewModel)?.Entries as INotifyCollectionChanged;
            if (ReferenceEquals(entries, _currentEntries)) return;

            UnhookConsole();
            _currentEntries = entries;
            if (_currentEntries != null) _currentEntries.CollectionChanged += EntriesChanged;
            ScrollToEnd();
        }

        private void UnhookConsole()
        {
            if (_currentEntries == null) return;
            _currentEntries.CollectionChanged -= EntriesChanged;
            _currentEntries = null;
        }

        private void EntriesChanged(object sender, NotifyCollectionChangedEventArgs e)
            => Dispatcher.BeginInvoke(new Action(ScrollToEnd));

        private void AutoScroll_Checked(object sender, RoutedEventArgs e) => ScrollToEnd();

        private void ScrollToEnd()
        {
            if ((DataContext as MiscViewModel)?.AutoScroll == false) return;
            if (ConsoleList.Items.Count == 0) return;
            ConsoleList.ScrollIntoView(ConsoleList.Items[ConsoleList.Items.Count - 1]);
        }
    }
}

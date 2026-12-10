using System;

namespace AWR7Plus.ViewModels
{
    /// <summary>
    /// A tab module. To add a module later: implement this interface, add a DataTemplate in
    /// App.xaml and register it in MainViewModel's constructor - no other code changes needed.
    /// </summary>
    public interface IModuleViewModel
    {
        string Title { get; }
        string Tagline { get; }
    }

    /// <summary>
    /// A module whose edits are live but only become persistent after ACCEPT. Tab changes ask
    /// whether to save or discard; discarding restores the last accepted snapshot.
    /// </summary>
    public interface IEditableModuleViewModel : IModuleViewModel
    {
        bool HasPendingChanges { get; }
        event EventHandler PendingChangesChanged;
        /// <summary>Argument is the profile label to persist: a saved name, LED "custom", or thermal "none".</summary>
        event EventHandler<string> ChangesAccepted;
        void AcceptChanges();
        void RejectChanges();
        void ResetBaseline();
    }
}

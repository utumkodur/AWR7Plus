using System;
using System.Threading.Tasks;
using System.Windows;

namespace AWR7Plus.Services
{
    /// <summary>UI-thread marshalling without tying services to a specific window.</summary>
    public static class UiDispatcher
    {
        public static void Invoke(Action action)
        {
            var app = Application.Current;
            if (app == null || app.Dispatcher.CheckAccess()) action();
            else app.Dispatcher.Invoke(action);
        }

        public static Task InvokeAsync(Action action)
        {
            var app = Application.Current;
            if (app == null || app.Dispatcher.CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }
            return app.Dispatcher.InvokeAsync(action).Task;
        }
    }
}

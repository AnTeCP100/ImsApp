using System;
using System.Windows;
using System.Windows.Threading;

namespace ImsApp.Services
{
    /// <summary>
    /// Marshals events raised by Core back onto the UI thread.
    ///
    /// Core's SIP events come up from doubango's native threads, where touching a
    /// bound property throws InvalidOperationException. Core deliberately does not
    /// depend on WPF, so the UI layer supplies this.
    /// </summary>
    public interface IUiDispatcher
    {
        void Invoke(Action action);
        bool CheckAccess();
    }

    public sealed class UiDispatcher : IUiDispatcher
    {
        private Dispatcher D => Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        public bool CheckAccess() => D.CheckAccess();

        public void Invoke(Action action)
        {
            if (action == null) return;

            var d = D;
            if (d.CheckAccess()) action();
            else d.BeginInvoke(action);
        }
    }
}

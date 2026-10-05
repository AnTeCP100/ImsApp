using System.Collections.Generic;
using System.Linq;
using System.Windows;
using ImsApp.Model;
using ImsApp.ViewModels;
using ImsApp.Views;

namespace ImsApp.Services
{
    /// <summary>
    /// Owns the conversation windows: at most one per contact, and opening an
    /// existing one just brings it forward.
    /// </summary>
    public interface IConversationLauncher
    {
        /// <param name="activate">
        /// true: opened by the user, so the window takes keyboard focus.
        /// false: raised by an incoming call or message; the window comes to the front
        /// but does not steal focus.
        /// </param>
        void Open(Contact contact, bool activate = true);
        void CloseAll();
    }

    public class ConversationLauncher : IConversationLauncher
    {
        private readonly IMessagingService _messaging;
        private readonly ICallService _calls;
        private readonly IAudioDeviceService _audio;
        private readonly Dictionary<Contact, ConversationWindow> _windows = new();

        public ConversationLauncher(IMessagingService messaging, ICallService calls, IAudioDeviceService audio)
        {
            _messaging = messaging;
            _calls = calls;
            _audio = audio;
        }

        public void Open(Contact contact, bool activate = true)
        {
            if (contact == null) return;

            if (_windows.TryGetValue(contact, out var existing))
            {
                if (existing.WindowState == WindowState.Minimized)
                    existing.WindowState = WindowState.Normal;

                if (activate) existing.Activate();
                else BringToFrontWithoutFocus(existing);
                return;
            }

            var window = new ConversationWindow(new ConversationViewModel(_messaging, _calls, _audio, contact))
            {
                Owner = Application.Current?.MainWindow,
            };

            // Offset each window slightly so they do not stack exactly on top of each other.
            int offset = _windows.Count * 24;
            window.WindowStartupLocation = offset > 0 ? WindowStartupLocation.Manual : WindowStartupLocation.CenterOwner;
            if (offset > 0 && window.Owner != null)
            {
                window.Left = window.Owner.Left + 60 + offset;
                window.Top = window.Owner.Top + 60 + offset;
            }

            window.Closed += (s, e) =>
            {
                _windows.Remove(contact);

                // Hand focus back on close. Owner is set above, but WPF still often gives
                // focus to another application instead of the owner, which is especially
                // likely for a window that popped up on an incoming call while the app was
                // in the background.
                Window target = _windows.Values.LastOrDefault();
                target ??= Application.Current?.MainWindow;

                if (target != null && target.IsVisible)
                {
                    if (target.WindowState == WindowState.Minimized)
                        target.WindowState = WindowState.Normal;
                    target.Activate();
                }
            };
            _windows[contact] = window;

            // Windows opened by an incoming call or message must not take keyboard focus:
            // Show() activates by default, which would divert the user's typing into the
            // message box.
            window.ShowActivated = activate;
            window.Show();

            if (!activate) BringToFrontWithoutFocus(window);
        }

        /// <summary>
        /// Bring the window to the front without taking keyboard focus.
        ///
        /// Not Activate(): it calls SetForegroundWindow, which Windows ignores from a
        /// non-foreground process, so on an incoming call it only flashes the taskbar.
        ///
        /// Toggling Topmost changes z-order instead, which needs no foreground rights
        /// and does not touch keyboard focus.
        /// </summary>
        private static void BringToFrontWithoutFocus(Window w)
        {
            if (w == null) return;

            var wasTopmost = w.Topmost;
            w.Topmost = true;
            w.Topmost = wasTopmost;
        }

        public void CloseAll()
        {
            foreach (var w in _windows.Values.ToList())
            {
                try { w.Close(); } catch { /* a failed close must not block the rest */ }
            }
            _windows.Clear();
        }
    }
}

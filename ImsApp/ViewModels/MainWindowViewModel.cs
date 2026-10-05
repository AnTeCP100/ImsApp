using ImsApp.Core.Services;
using ImsApp.Core.Sip.Events;
using ImsApp.Services;
using Prism.Mvvm;
using Prism.Navigation;

namespace ImsApp.ViewModels
{
    public class MainWindowViewModel : BindableBase, IDestructible
    {
        public const int TabAccount = 0;
        public const int TabContacts = 1;
        public const int TabSettings = 2;

        private readonly ISipService _sip;
        private readonly IUiDispatcher _ui;

        public MainWindowViewModel(ISipService sip, IUiDispatcher ui)
        {
            _sip = sip;
            _ui = ui;

            _sip.onRegistrationEvent += OnRegistrationEvent;
            _sip.onStackEvent += OnStackEvent;
            _sip.onHeartbeatEvent += OnHeartbeatEvent;
        }

        #region Tab Control

        private int _selectedTabIndex = TabAccount;
        public int SelectedTabIndex
        {
            get => _selectedTabIndex;
            set => SetProperty(ref _selectedTabIndex, value);
        }

        #endregion

        #region Register Status

        private string _status = "未註冊";
        public string Status { get => _status; private set => SetProperty(ref _status, value); }

        private string _statusDetail = string.Empty;
        public string StatusDetail { get => _statusDetail; private set => SetProperty(ref _statusDetail, value); }

        private bool _isRegistered;
        public bool IsRegistered { get => _isRegistered; private set => SetProperty(ref _isRegistered, value); }

        private bool _isBusy;
        public bool IsBusy { get => _isBusy; private set => SetProperty(ref _isBusy, value); }

        /// <summary>
        /// Server reachability as judged by the heartbeat. Goes false after several
        /// unanswered OPTIONS while IsRegistered is still true, because the stack does
        /// not know the far end is gone. The status light reads this, not IsRegistered.
        /// </summary>
        private bool _isServerReachable = true;
        public bool IsServerReachable { get => _isServerReachable; private set => SetProperty(ref _isServerReachable, value); }

        #endregion

        private void OnRegistrationEvent(object sender, RegistrationEventArgs e)
        {
            _ui.Invoke(() =>
            {
                switch (e.Type)
                {
                    case RegistrationEventTypes.REGISTRATION_OK:
                        IsBusy = false; IsRegistered = true;
                        IsServerReachable = true;
                        Status = "已註冊";
                        SelectedTabIndex = TabContacts;
                        break;

                    case RegistrationEventTypes.REGISTRATION_NOK:
                        IsBusy = false; IsRegistered = false;
                        Status = "註冊失敗";
                        break;

                    case RegistrationEventTypes.UNREGISTRATION_OK:
                        IsBusy = false; IsRegistered = false;
                        Status = "未註冊";
                        break;

                    case RegistrationEventTypes.UNREGISTRATION_NOK:
                        IsBusy = false;
                        Status = "解除註冊失敗";
                        break;
                }
                StatusDetail = $"{e.SipCode} {e.Phrase}";
            });
        }

        private void OnStackEvent(object sender, StackEventArgs e)
        {
            _ui.Invoke(() =>
            {
                StatusDetail = $"{e.Type} — {e.Phrase}";

                if (e.Type == StackEventTypes.DISCONNECTED ||
                    e.Type == StackEventTypes.START_NOK ||
                    e.Type == StackEventTypes.STOP_OK)
                {
                    IsBusy = false; IsRegistered = false;
                    Status = "未註冊";
                }
            });
        }

        /// <summary>
        /// Heartbeat result.
        ///
        /// Silent while healthy: writing "200 OK" to the status bar every 30 seconds
        /// would only wash out the registration responses and error reasons that matter.
        /// Speaks up on change only, once when it drops and once when it recovers.
        ///
        /// Deliberately does not touch IsRegistered: a silent server does not mean the
        /// registration was released, and conflating the two would leave the user unable
        /// to press unregister.
        /// </summary>
        private void OnHeartbeatEvent(object sender, HeartbeatEventArgs e)
        {
            _ui.Invoke(() =>
            {
                var wasReachable = IsServerReachable;
                IsServerReachable = e.Reachable;

                if (!e.Reachable)
                {
                    IsRegistered = false;
                    Status = "連線中斷";
                    StatusDetail = $"IMS 伺服器無回應（{e.Detail}），已自動解除註冊";
                }
                else if (!wasReachable && IsRegistered)
                {

                    Status = "已註冊";
                    StatusDetail = "連線已恢復";
                }
            });
        }

        public void Destroy()
        {
            _sip.onRegistrationEvent -= OnRegistrationEvent;
            _sip.onStackEvent -= OnStackEvent;
            _sip.onHeartbeatEvent -= OnHeartbeatEvent;
        }
    }
}

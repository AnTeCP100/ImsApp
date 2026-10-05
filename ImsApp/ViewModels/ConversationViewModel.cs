using System;
using System.Windows.Threading;
using ImsApp.Model;
using ImsApp.Services;
using Prism.Commands;
using Prism.Mvvm;

namespace ImsApp.ViewModels
{
    /// <summary>
    /// One contact's conversation window: the message thread plus the in-call control
    /// bar. One window per contact, shared by calls and messages.
    /// </summary>
    public class ConversationViewModel : BindableBase, IDisposable
    {
        private readonly IMessagingService _messaging;
        private readonly ICallService _calls;
        private readonly IAudioDeviceService _audio;
        private readonly DispatcherTimer _timer;
        private DateTime _callStarted;

        public ConversationViewModel(IMessagingService messaging, ICallService calls,
                                     IAudioDeviceService audio, Contact contact)
        {
            _messaging = messaging;
            _calls = calls;
            _audio = audio;
            Contact = contact;

            SendCommand = new DelegateCommand(Send, () => CanSend).ObservesProperty(() => Draft);

            // Every one of these is disabled while IsCallBusy: the call action is on a
            // worker thread now, so without the guard the button stays live and a second
            // press fires the same action into doubango again.
            CallCommand = new DelegateCommand(() => _calls.Call(Contact), () => CanCall && !IsCallBusy)
                .ObservesProperty(() => Phase);

            //Check with HasMicrophone
            AcceptCommand = new DelegateCommand(() => _calls.Accept(Contact),
                                                () => Phase == CallPhase.Incoming && HasMicrophone && !IsCallBusy)
                .ObservesProperty(() => Phase);
            HangUpCommand = new DelegateCommand(() => _calls.HangUp(Contact), () => IsCallActive && !IsCallBusy)
                .ObservesProperty(() => Phase);

            // Disabled while being held: that hold is not ours to release.
            HoldCommand = new DelegateCommand(ToggleHold, () => Phase == CallPhase.InCall || Phase == CallPhase.Held)
                .ObservesProperty(() => Phase);
            MuteCommand = new DelegateCommand(ToggleMute, () => Phase == CallPhase.InCall)
                .ObservesProperty(() => Phase);

            _calls.CallStateChanged += OnCallStateChanged;
            _calls.BusyChanged += OnCallBusyChanged;
            Phase = _calls.GetPhase(contact);

            //Real-time microphone detection
            if (_audio != null) _audio.Changed += OnAudioDeviceChanged;

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (s, e) => RaisePropertyChanged(nameof(DurationText));

            contact.Unread = 0;
        }

        public Contact Contact { get; }
        public string Title => string.IsNullOrWhiteSpace(Contact.SubCaption)
            ? Contact.Caption
            : $"{Contact.Caption}　—　{Contact.SubCaption}";

        #region 訊息

        private string _draft = string.Empty;
        public string Draft
        {
            get => _draft;
            set
            {
                if (!SetProperty(ref _draft, value)) return;
                RaisePropertyChanged(nameof(MaxLength));
                RaisePropertyChanged(nameof(LengthText));
                RaisePropertyChanged(nameof(IsOverLength));
            }
        }

        private string _hint = string.Empty;
        public string Hint { get => _hint; private set => SetProperty(ref _hint, value); }

        #region 長度限制

        /// <summary>TP-User-Data of a single SMS is capped at 140 octets (3GPP TS 23.040).</summary>
        private const int MaxSeptets = 160; // GSM 7-bit：140 octets = 160 septets
        private const int MaxUcs2Chars = 70; // UCS2：140 octets = 70 個 UTF-16 碼元

        /// <summary>
        /// Whether the draft has to go out as UCS2.
        ///
        /// Must match doubango's _smsencoder_is_ascii(): a single non-ASCII character
        /// anywhere switches the whole message to UCS2 and the capacity from 160 to 70.
        /// </summary>
        private bool NeedsUcs2
        {
            get
            {
                var s = Draft;
                if (string.IsNullOrEmpty(s)) return false;
                foreach (var ch in s)
                {
                    if (ch > 0x7F) return true;
                }
                return false;
            }
        }

        /// <summary>Character limit for the draft under the alphabet it will use.</summary>
        public int MaxLength => NeedsUcs2 ? MaxUcs2Chars : MaxSeptets;

        /// <summary>
        /// Whether the draft exceeds one message.
        ///
        /// Blocking here is necessary: doubango does not segment on the sending side, so
        /// oversized text goes into a single TPDU and the SMS-C truncates it to 160
        /// octets. The user sees "sent" while the other side gets a fragment.
        ///
        /// Segmentation is Phase 2 in Document/待做事項.md.
        /// </summary>
        public bool IsOverLength => (Draft?.Length ?? 0) > MaxLength;

        /// <summary>Character counter shown beside the input box.</summary>
        public string LengthText
        {
            get
            {
                int len = Draft?.Length ?? 0;
                if (len == 0) return string.Empty;

                string alpha = NeedsUcs2 ? "中文" : "英數";
                return IsOverLength
                    ? $"{len} / {MaxLength}（{alpha}）超過 {len - MaxLength} 字，無法送出"
                    : $"{len} / {MaxLength}（{alpha}）";
            }
        }

        #endregion

        public bool CanSend => !string.IsNullOrWhiteSpace(Draft) && !IsOverLength;

        public bool IsLocalMode => _messaging.IsLocalMode;

        public string ModeText => IsLocalMode
            ? "本機測試模式 — 尚未註冊，訊息與通話都只在本機模擬，不會實際送出"
            : string.Empty;

        public DelegateCommand SendCommand { get; }

        private void Send()
        {
            var text = Draft?.Trim();
            if (string.IsNullOrEmpty(text)) return;

            var msg = new Message
            {
                Direction = MessageDirection.Outgoing,
                Text = text,
                State = MessageState.Sending,
            };
            Contact.Messages.Add(msg);

            bool ok;
            try { ok = _messaging.SendSms(Contact, text); }
            catch (Exception ex) { ok = false; Hint = ex.Message; }

            msg.State = ok ? MessageState.Sent : MessageState.Failed;
            Hint = ok ? string.Empty
                      : (string.IsNullOrEmpty(Hint) ? "傳送失敗 — 請確認已註冊，且「設定」頁的 SMSC 位址正確" : Hint);

            Contact.LastActivity = DateTime.Now;
            Contact.LastMessage = text;
            _messaging.Save();

            Draft = string.Empty;
            RaiseModeChanged();
        }

        #endregion

        #region 通話

        private CallPhase _phase;
        public CallPhase Phase
        {
            get => _phase;
            private set
            {
                if (!SetProperty(ref _phase, value)) return;
                RaisePropertyChanged(nameof(IsCallActive));
                RaisePropertyChanged(nameof(IsCallBarVisible));
                RaisePropertyChanged(nameof(CanCall));
                RaisePropertyChanged(nameof(IsHeld));
            }
        }

        private string _callDetail = string.Empty;
        public string CallDetail { get => _callDetail; private set => SetProperty(ref _callDetail, value); }

        /// <summary>A call is in progress, dialling and ringing and held included.</summary>
        public bool IsCallActive =>
            Phase == CallPhase.Dialing || Phase == CallPhase.Ringing ||
            Phase == CallPhase.Incoming || Phase == CallPhase.InCall ||
            Phase == CallPhase.Held || Phase == CallPhase.RemoteHeld;

        /// <summary>Whether the call bar is shown.</summary>
        public bool IsCallBarVisible => IsCallActive;

        /// <summary>
        /// Re-detects on every read. waveInGetNumDevs() is cheap, and this way plugging
        /// a headset in mid-session works without restarting the app.
        /// </summary>
        public bool HasMicrophone => _audio == null || _audio.HasMicrophone;

        public bool CanCall => (Phase == CallPhase.Idle || Phase == CallPhase.Ended) && HasMicrophone;

        /// <summary>A call action for this contact is still running on the worker thread.</summary>
        public bool IsCallBusy => _calls != null && _calls.IsBusy(Contact);

        /// <summary>Explanation shown on the call button when there is no microphone.</summary>
        public string CallBlockedReason => HasMicrophone
            ? string.Empty
            : "未偵測到麥克風，無法通話";

        /// <summary>Pressed state of the hold button. Local hold only, not being held.</summary>
        public bool IsHeld => Phase == CallPhase.Held;

        /// <summary>In a connected call, held by either side included. Drives the timer and the call bar.</summary>
        private bool IsConnectedPhase =>
            Phase == CallPhase.InCall || Phase == CallPhase.Held || Phase == CallPhase.RemoteHeld;

        private bool _isMuted;
        public bool IsMuted { get => _isMuted; private set => SetProperty(ref _isMuted, value); }

        public string DurationText
        {
            get
            {
                if (!IsConnectedPhase) return string.Empty;
                var span = DateTime.Now - _callStarted;
                return span.TotalHours >= 1
                    ? span.ToString(@"h\:mm\:ss")
                    : span.ToString(@"mm\:ss");
            }
        }

        public DelegateCommand CallCommand { get; }
        public DelegateCommand AcceptCommand { get; }
        public DelegateCommand HangUpCommand { get; }
        public DelegateCommand HoldCommand { get; }
        public DelegateCommand MuteCommand { get; }

        private void ToggleHold()
        {
            var hold = Phase != CallPhase.Held;
            _calls.Hold(Contact, hold);
        }

        private void ToggleMute()
        {
            IsMuted = !IsMuted;
            _calls.Mute(Contact, IsMuted);
        }

        private void OnCallBusyChanged(object sender, Contact contact)
        {
            if (!ReferenceEquals(contact, Contact)) return;

            RaisePropertyChanged(nameof(IsCallBusy));
            CallCommand.RaiseCanExecuteChanged();
            AcceptCommand.RaiseCanExecuteChanged();
            HangUpCommand.RaiseCanExecuteChanged();
        }

        private void OnCallStateChanged(object sender, CallStateChangedEventArgs e)
        {
            if (!ReferenceEquals(e.Contact, Contact)) return;

            var wasInCall = IsConnectedPhase;
            Phase = e.Phase;
            CallDetail = e.Detail;

            if (IsConnectedPhase && !wasInCall)
            {
                _callStarted = DateTime.Now;
                _timer.Start();
            }
            else if (!IsCallActive)
            {
                _timer.Stop();
                IsMuted = false;
                RaisePropertyChanged(nameof(DurationText));
            }

            RaiseModeChanged();
        }

        #endregion

        private void RaiseModeChanged()
        {
            RaisePropertyChanged(nameof(IsLocalMode));
            RaisePropertyChanged(nameof(ModeText));
        }

        public void MarkRead() => Contact.Unread = 0;

        private void OnAudioDeviceChanged(object sender, EventArgs e)
        {
            RaisePropertyChanged(nameof(HasMicrophone));
            RaisePropertyChanged(nameof(CallBlockedReason));
            CallCommand.RaiseCanExecuteChanged();
            AcceptCommand.RaiseCanExecuteChanged();
        }

        public void Dispose()
        {
            _calls.CallStateChanged -= OnCallStateChanged;
            _calls.BusyChanged -= OnCallBusyChanged;
            if (_audio != null) _audio.Changed -= OnAudioDeviceChanged;
            _timer.Stop();
        }
    }
}

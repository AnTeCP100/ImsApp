using System;
using ImsApp.Services;
using ImsApp.Core.Model;
using ImsApp.Core.Services;
using ImsApp.Core.Sip.Events;
using Prism.Commands;
using Prism.Navigation;

using C = ImsApp.Core.Model.Configuration.ConfFolder;
using E = ImsApp.Core.Model.Configuration.ConfEntry;

namespace ImsApp.ViewModels
{
    /// <summary>
    /// Account page: identities, realm, registration controls and status.
    /// Environment settings (P-CSCF, AMF/OP, ...) live on the settings page.
    /// </summary>
    public class AccountViewModel : ConfigBackedViewModel, IDestructible
    {
        private readonly ISipService _sip;
        private readonly IUiDispatcher _ui;
        private readonly IAudioDeviceService _audio;

        /// <summary>
        /// The HSS impi.k field holds "0x" + AuthKey. The prefix is added here, so the
        /// user enters the raw AuthKey exactly as shown on the IMS server.
        /// </summary>
        private const string KeyPrefix = "0x";

        public AccountViewModel(IConfigurationService config, ISipService sip, IUiDispatcher ui,
                                IAudioDeviceService audio)
            : base(config)
        {
            _sip = sip;
            _ui = ui;
            _audio = audio;

            if (_audio != null) _audio.Changed += OnAudioDeviceChanged;

            ResetCommand = new DelegateCommand(Reset, () => !IsRegistered && !IsBusy)
                .ObservesProperty(() => IsRegistered).ObservesProperty(() => IsBusy);
            // Disabled once registered. A second REGISTER starts another registration
            // the UI does not reflect, and on failure it tears down a working one.
            RegisterCommand = new DelegateCommand(Register, () => !IsBusy && !IsRegistered)
                .ObservesProperty(() => IsBusy).ObservesProperty(() => IsRegistered);
            UnRegisterCommand = new DelegateCommand(UnRegister, () => IsRegistered && !IsBusy)
                .ObservesProperty(() => IsRegistered).ObservesProperty(() => IsBusy);

            _sip.onRegistrationEvent += OnRegistrationEvent;
            _sip.onStackEvent += OnStackEvent;

            Load();
        }

        #region 身分

        private string _displayName;
        public string DisplayName
        {
            get => _displayName;
            set => SetCfg(ref _displayName, value, C.IDENTITY, E.DISPLAY_NAME);
        }

        private string _impi;
        public string Impi
        {
            get => _impi;
            set => SetCfg(ref _impi, value, C.IDENTITY, E.IMPI);
        }

        private string _impu;
        public string Impu
        {
            get => _impu;
            set => SetCfg(ref _impu, value, C.IDENTITY, E.IMPU);
        }

        private string _authKey;
        /// <summary>Raw AuthKey as shown on the IMS server; the 0x prefix is added on save.</summary>
        public string AuthKey
        {
            get => _authKey;
            set
            {
                if (!SetProperty(ref _authKey, value)) return;
                if (IsLoading) return;

                var stored = string.IsNullOrEmpty(value) ? string.Empty : KeyPrefix + value;
                Config.Set(C.IDENTITY, E.PASSWORD, stored);
                RaisePropertyChanged(nameof(EffectiveKeyHint));
            }
        }

        private bool _useTestAkaAlgorithm;
        /// <summary>
        /// Checked selects the 3GPP TS 34.108 Annex 8 test algorithm, unchecked Milenage.
        ///
        /// Must match the IMS server (/etc/config/aka_milenage: 0 = Test, non-zero =
        /// Milenage). A mismatch produces a completely different MAC and registration
        /// always fails, and the error (XMAC_A &lt;&gt; MAC_A) gives no hint that this
        /// setting is involved -- which is why it sits next to AuthKey.
        ///
        /// Stored as a string, presented as a checkbox so it cannot be mistyped.
        /// </summary>
        public bool UseTestAkaAlgorithm
        {
            get => _useTestAkaAlgorithm;
            set
            {
                if (!SetProperty(ref _useTestAkaAlgorithm, value)) return;

                // The two options are exclusive; notify the other or its radio button
                // will not follow.
                RaisePropertyChanged(nameof(UseMilenageAkaAlgorithm));

                if (IsLoading) return;

                Config.Set(C.SECURITY, E.IMSAKA_ALGORITHM,
                    value ? Configuration.IMSAKA_ALGORITHM_TEST : Configuration.IMSAKA_ALGORITHM_MILENAGE);
            }
        }

        /// <summary>
        /// Inverse of <see cref="UseTestAkaAlgorithm"/> for the Milenage radio button.
        /// Both share one setting, so this one does not write.
        /// </summary>
        public bool UseMilenageAkaAlgorithm
        {
            get => !_useTestAkaAlgorithm;
            set
            {
                if (value) UseTestAkaAlgorithm = false;
            }
        }

        /// <summary>Shows the exact string sent to IMS, so it can be compared with the HSS impi.k.</summary>
        public string EffectiveKeyHint
        {
            get
            {
                if (string.IsNullOrEmpty(AuthKey)) return "（未設定）";
                var stored = KeyPrefix + AuthKey;
                var mode = stored.Length == 34 ? "解碼為 16 bytes 二進位金鑰" : "取字串位元組前 16 個";
                return $"實際使用：{stored}　（{stored.Length} 字元，{mode}）";
            }
        }

        private string _realm;
        public string Realm
        {
            get => _realm;
            set => SetCfg(ref _realm, value, C.NETWORK, E.REALM);
        }

        #endregion

        #region 狀態

        private string _status = "未註冊";
        public string Status { get => _status; private set => SetProperty(ref _status, value); }

        private string _statusDetail = string.Empty;
        public string StatusDetail { get => _statusDetail; private set => SetProperty(ref _statusDetail, value); }

        private bool _isRegistered;
        public bool IsRegistered
        {
            get => _isRegistered;
            private set
            {
                if (SetProperty(ref _isRegistered, value)) RaisePropertyChanged(nameof(CanEditIdentity));
            }
        }

        private bool _isBusy;
        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value)) RaisePropertyChanged(nameof(CanEditIdentity));
            }
        }

        /// <summary>
        /// Whether the identity fields are editable. Not while registering or
        /// registered: the values went into the stack when register was pressed, so
        /// editing them afterwards only desynchronises the UI from what is in use.
        /// </summary>
        public bool CanEditIdentity => !IsRegistered && !IsBusy;

        #endregion

        public DelegateCommand ResetCommand { get; }
        public DelegateCommand RegisterCommand { get; }
        public DelegateCommand UnRegisterCommand { get; }

        #region 設定讀寫

        private void Load()
        {
            IsLoading = true;
            try
            {
                DisplayName = Config.Get(C.IDENTITY, E.DISPLAY_NAME, Configuration.DEFAULT_IDENTITY_DISPLAY_NAME);
                Impi = Config.Get(C.IDENTITY, E.IMPI, Configuration.DEFAULT_IDENTITY_IMPI);
                Impu = Config.Get(C.IDENTITY, E.IMPU, Configuration.DEFAULT_IDENTITY_IMPU);
                Realm = Config.Get(C.NETWORK, E.REALM, Configuration.DEFAULT_NETWORK_REALM);

                // Stored with the prefix; strip it for display.
                var stored = Config.Get(C.IDENTITY, E.PASSWORD, string.Empty) ?? string.Empty;
                AuthKey = stored.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase)
                    ? stored.Substring(KeyPrefix.Length)
                    : stored;

                UseTestAkaAlgorithm = string.Equals(
                    Config.Get(C.SECURITY, E.IMSAKA_ALGORITHM, Configuration.DEFAULT_IMSAKA_ALGORITHM),
                    Configuration.IMSAKA_ALGORITHM_TEST,
                    StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                IsLoading = false;
                RaisePropertyChanged(nameof(EffectiveKeyHint));
            }
        }

        private void Reset()
        {
            DisplayName = Configuration.DEFAULT_IDENTITY_DISPLAY_NAME;
            Impi = Configuration.DEFAULT_IDENTITY_IMPI;
            Impu = Configuration.DEFAULT_IDENTITY_IMPU;
            Realm = Configuration.DEFAULT_NETWORK_REALM;
            AuthKey = string.Empty;

            StatusDetail = "帳號欄位已還原為預設值";
        }

        #endregion

        #region 動作

        /// <summary>
        /// Fix up the IMPI / IMPU formats.
        ///   IMPU is the public identity and must be a valid SIP URI with a sip: scheme,
        ///        or doubango fails to parse it when building From / To.
        ///   IMPI is the private identity, a plain string with no scheme.
        /// They look alike and are easily swapped, so correct them before use.
        /// </summary>
        private void NormalizeIdentities()
        {
            var impi = (Impi ?? string.Empty).Trim();
            var impu = (Impu ?? string.Empty).Trim();

            // IMPI: drop any sip: / sips: prefix.
            foreach (var scheme in new[] { "sips:", "sip:" })
            {
                if (impi.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
                {
                    impi = impi.Substring(scheme.Length);
                    break;
                }
            }

            // IMPU: add the sip: prefix.
            if (!string.IsNullOrEmpty(impu) &&
                !impu.StartsWith("sip:", StringComparison.OrdinalIgnoreCase) &&
                !impu.StartsWith("sips:", StringComparison.OrdinalIgnoreCase) &&
                !impu.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
            {
                impu = "sip:" + impu;
            }

            if (impi != Impi) Impi = impi;
            if (impu != Impu) Impu = impu;
        }

        private void Register()
        {
            NormalizeIdentities();
            Persist();
            IsBusy = true;
            Status = "註冊中…";
            StatusDetail = string.Empty;

            try
            {
                _sip.Start();
                _sip.DefaultIdentity = Impu;

                if (!_sip.Register())
                {
                    IsBusy = false;
                    Status = "註冊失敗";
                    StatusDetail = "Register() 呼叫失敗，請檢查「設定」頁的 P-CSCF 與本機來源位址";
                }
            }
            catch (Exception ex)
            {
                IsBusy = false;
                Status = "註冊失敗";
                StatusDetail = ex.Message;
            }
        }

        private void UnRegister()
        {
            IsBusy = true;
            Status = "解除註冊中…";
            try { _sip.UnRegister(); }
            catch (Exception ex)
            {
                IsBusy = false;
                Status = "解除註冊失敗";
                StatusDetail = ex.Message;
            }
        }

        #endregion

        #region Core 事件（由原生執行緒回呼，需切回 UI 執行緒）

        private void OnRegistrationEvent(object sender, RegistrationEventArgs e)
        {
            _ui.Invoke(() =>
            {
                switch (e.Type)
                {
                    case RegistrationEventTypes.REGISTRATION_OK:
                        IsBusy = false; IsRegistered = true;
                        Status = "已註冊";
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

                // STOP_OK matters too: the heartbeat unregisters through stack.stop() on
                // connectivity loss, and this is its completion event. Without it the
                // stack is stopped while the UI still reads registered.
                if (e.Type == StackEventTypes.DISCONNECTED ||
                    e.Type == StackEventTypes.START_NOK ||
                    e.Type == StackEventTypes.STOP_OK)
                {
                    IsBusy = false; IsRegistered = false;
                    Status = "未註冊";
                }
            });
        }

        #endregion

        #region 音訊裝置

        /// <summary>
        /// Whether a recording device was detected.
        ///
        /// Microphone only, not speaker: ret in tdav_session_av.c:718-727 is overwritten
        /// rather than accumulated, so a failed consumer is masked by a successful
        /// producer. A missing speaker costs one direction of audio; a missing microphone
        /// makes the far end skip the ACK and send BYE, ending the call on connect.
        /// </summary>
        public bool HasMicrophone => _audio == null || _audio.HasMicrophone;

        /// <summary>
        /// Whether the status line has anything to complain about. Separate from
        /// HasMicrophone, which gates calling: a denied privacy setting is worth showing
        /// in red, but the consent store is not reliable enough to refuse a call over.
        /// </summary>
        public bool MicrophoneStatusOk
        {
            get
            {
                if (_audio == null) return true;
                return _audio.HasMicrophone && _audio.Access != MicrophoneAccess.Denied;
            }
        }

        public string MicrophoneText
        {
            get
            {
                if (_audio == null) return string.Empty;

                // Permission before presence: when access is denied Windows also stops
                // enumerating the endpoint for this process, so "no recording device"
                // would name the wrong cause.
                if (_audio.Access == MicrophoneAccess.Denied)
                {
                    return "權限已封鎖 — Windows 隱私權設定未允許存取麥克風";
                }

                if (!_audio.HasMicrophone) return "未偵測到錄音裝置 — 無法通話";

                var name = _audio.MicrophoneName;
                var device = string.IsNullOrWhiteSpace(name) ? "已偵測" : name;

                return _audio.Access == MicrophoneAccess.Allowed
                    ? device + "（權限：已允許）"
                    : device + "（權限：未知）";
            }
        }

        private void OnAudioDeviceChanged(object sender, EventArgs e)
        {
            _ui.Invoke(() =>
            {
                RaisePropertyChanged(nameof(HasMicrophone));
                RaisePropertyChanged(nameof(MicrophoneStatusOk));
                RaisePropertyChanged(nameof(MicrophoneText));
            });
        }

        #endregion

        public void Destroy()
        {
            _sip.onRegistrationEvent -= OnRegistrationEvent;
            _sip.onStackEvent -= OnStackEvent;
            if (_audio != null) _audio.Changed -= OnAudioDeviceChanged;
        }
    }
}

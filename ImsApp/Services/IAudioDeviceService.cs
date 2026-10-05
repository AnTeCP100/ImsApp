using System;
using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace ImsApp.Services
{
    /// <summary>
    /// Whether Windows privacy settings let this process record.
    /// </summary>
    public enum MicrophoneAccess
    {
        /// <summary>The consent store could not be read, so no claim either way.</summary>
        Unknown = 0,

        /// <summary>Nothing in the consent store blocks recording.</summary>
        Allowed,

        /// <summary>Group policy, the machine switch, the user switch or the
        /// per-executable entry says no.</summary>
        Denied,
    }

    /// <summary>
    /// Availability of a recording device.
    ///
    /// doubango opens the audio devices while setting the call up, and if the
    /// microphone will not open, tsip_dialog_invite.client.c:210 skips the ACK and
    /// sends BYE. The call then ends right after 200 OK with nothing on either UI to
    /// suggest audio was involved, so block the call before it starts instead.
    ///
    /// Recording devices only, not playback: ret in tdav_session_av.c:718-727 is
    /// overwritten rather than accumulated, so a failed consumer is masked by a
    /// successful producer. A missing speaker only costs one direction of audio;
    /// a missing microphone drops the call.
    /// </summary>
    public interface IAudioDeviceService
    {
        /// <summary>Whether a recording device is currently available.</summary>
        bool HasMicrophone { get; }

        /// <summary>Name of the default recording device, empty when there is none.</summary>
        string MicrophoneName { get; }

        /// <summary>
        /// What Windows privacy settings say about recording, read from the consent
        /// store without touching the device.
        ///
        /// This is a display value, not a gate: the consent store is undocumented and
        /// the per-executable entry only appears once the process has tried to record,
        /// so Unknown is common and must never block a call. CanOpenMicrophone() stays
        /// the check that decides anything.
        /// </summary>
        MicrophoneAccess Access { get; }

        /// <summary>Re-detect. Cheap enough to call whenever a device may have been plugged in.</summary>
        void Refresh();

        /// <summary>
        /// Actually open the recording device the way doubango will, and close it again.
        ///
        /// HasMicrophone only counts endpoints, which is not the same question. A device
        /// can be present and still refuse to open: microphone access turned off for
        /// desktop apps in Windows privacy settings, another application holding it in
        /// exclusive mode, or a driver that cannot do 8 kHz mono. In all of those cases
        /// doubango's producer fails inside tdav_session_av_start(), the return value
        /// propagates out of tsip_dialog_invite_process_ro(), and the call is torn down
        /// with a BYE that carries no SIP response code - which surfaces as the
        /// meaningless "903". Ask the question before dialling instead.
        /// </summary>
        /// <param name="reason">Why it cannot be opened, ready to show; empty on success.</param>
        bool CanOpenMicrophone(out string reason);

        /// <summary>Raised when the detection result changes.</summary>
        event EventHandler Changed;
    }

    public sealed class AudioDeviceService : IAudioDeviceService
    {
        private bool _hasMic;
        private string _micName = string.Empty;
        private MicrophoneAccess _access = MicrophoneAccess.Unknown;

        public AudioDeviceService()
        {
            Refresh();
        }

        public bool HasMicrophone
        {
            get { Refresh(); return _hasMic; }
        }

        public string MicrophoneName
        {
            get { Refresh(); return _micName; }
        }

        public MicrophoneAccess Access
        {
            get { Refresh(); return _access; }
        }

        public event EventHandler Changed;

        public void Refresh()
        {
            bool has;
            string name;

            try
            {
                // waveInGetNumDevs is old winmm, but it enumerates the same endpoints as
                // DirectSound, which is what doubango actually uses. Core Audio would be
                // more precise at the cost of a pile of COM interop.
                uint count = waveInGetNumDevs();
                has = count > 0;
                name = has ? GetDeviceName(0) : string.Empty;
            }
            catch
            {
                // Assume a device exists if detection fails: better to let the call fail
                // with a real error than to lock calling out over our own broken check.
                has = true;
                name = string.Empty;
            }

            MicrophoneAccess access = ReadAccess();

            if (has == _hasMic
                && access == _access
                && string.Equals(name, _micName, StringComparison.Ordinal)) return;

            _hasMic = has;
            _micName = name;
            _access = access;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        #region Privacy consent

        // Where Windows keeps the microphone privacy switches. Undocumented, which is
        // why every failure here degrades to Unknown rather than to Denied.
        private const string ConsentPath =
            @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

        private const string AppPrivacyPolicyPath =
            @"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy";

        /// <summary>
        /// Read the privacy switches, most authoritative first: group policy, the
        /// machine-wide switch, the per-user switch, then the entry for this executable.
        /// </summary>
        private static MicrophoneAccess ReadAccess()
        {
            try
            {
                // Registry64 on purpose: this process is x86, so an unqualified HKLM
                // read under SOFTWARE would be redirected into Wow6432Node, where none
                // of these keys exist.
                using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
                {
                    // LetAppsAccessMicrophone: 0 = ask, 1 = force allow, 2 = force deny.
                    using (var policy = hklm.OpenSubKey(AppPrivacyPolicyPath))
                    {
                        if (policy != null && policy.GetValue("LetAppsAccessMicrophone") is int rule)
                        {
                            if (rule == 2) return MicrophoneAccess.Denied;
                            if (rule == 1) return MicrophoneAccess.Allowed;
                        }
                    }

                    if (ReadConsent(hklm, ConsentPath) == MicrophoneAccess.Denied) return MicrophoneAccess.Denied;

                    MicrophoneAccess user = ReadConsent(hkcu, ConsentPath);
                    if (user == MicrophoneAccess.Denied) return MicrophoneAccess.Denied;

                    // The per-executable entry is written the first time the process
                    // actually opens a capture device, so it is missing on a clean
                    // machine; missing means it inherits the switches above.
                    MicrophoneAccess self = ReadConsent(hkcu, ConsentPath + @"\NonPackaged\" + ExecutableKeyName());
                    return self == MicrophoneAccess.Unknown ? user : self;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AudioDeviceService] consent store read failed: " + ex);
                return MicrophoneAccess.Unknown;
            }
        }

        private static MicrophoneAccess ReadConsent(RegistryKey root, string path)
        {
            using (var key = root.OpenSubKey(path))
            {
                var value = key?.GetValue("Value") as string;
                if (string.Equals(value, "Allow", StringComparison.OrdinalIgnoreCase)) return MicrophoneAccess.Allowed;
                if (string.Equals(value, "Deny", StringComparison.OrdinalIgnoreCase)) return MicrophoneAccess.Denied;
                return MicrophoneAccess.Unknown;
            }
        }

        /// <summary>Full path of this executable with backslashes replaced by '#',
        /// which is how the consent store names a non-packaged application.</summary>
        private static string ExecutableKeyName()
        {
            string path = Environment.ProcessPath ?? string.Empty;
            return path.Replace('\\', '#');
        }

        #endregion

        /// <summary>
        /// Two probes, because they fail on different things: DirectSoundCaptureCreate is
        /// the exact call doubango makes first (tdav_producer_dsound.c), while waveInOpen
        /// actually opens the endpoint with the format a call will use and therefore also
        /// catches "in use" and "format not supported".
        /// </summary>
        public bool CanOpenMicrophone(out string reason)
        {
            reason = string.Empty;

            try
            {
                if (waveInGetNumDevs() == 0)
                {
                    reason = "找不到錄音裝置";
                    return false;
                }

                IntPtr capture;
                int hr = DirectSoundCaptureCreate(IntPtr.Zero, out capture, IntPtr.Zero);
                if (hr != 0)
                {
                    reason = string.Format("DirectSound 開不了麥克風 (0x{0:X8})", hr);
                    return false;
                }
                if (capture != IntPtr.Zero) Marshal.Release(capture);

                // The format doubango negotiates for AMR-NB / PCMA / PCMU alike.
                var wfx = new WAVEFORMATEX
                {
                    wFormatTag = WAVE_FORMAT_PCM,
                    nChannels = 1,
                    nSamplesPerSec = 8000,
                    wBitsPerSample = 16,
                    nBlockAlign = 2,
                    nAvgBytesPerSec = 16000,
                    cbSize = 0,
                };

                IntPtr wave;
                uint mm = waveInOpen(out wave, WAVE_MAPPER, ref wfx, IntPtr.Zero, IntPtr.Zero, CALLBACK_NULL);
                if (mm != MMSYSERR_NOERROR)
                {
                    reason = DescribeWaveInError(mm);
                    return false;
                }
                if (wave != IntPtr.Zero) waveInClose(wave);

                return true;
            }
            catch (Exception ex)
            {
                // Same policy as Refresh(): our own probe failing must not lock calling
                // out. Let the call go ahead and fail with a real error instead.
                reason = string.Empty;
                System.Diagnostics.Debug.WriteLine("[AudioDeviceService] microphone probe failed: " + ex);
                return true;
            }
        }

        private static string DescribeWaveInError(uint code)
        {
            switch (code)
            {
                case MMSYSERR_BADDEVICEID:
                case MMSYSERR_NODRIVER:
                    return "找不到可用的錄音裝置";
                case MMSYSERR_ALLOCATED:
                    return "麥克風正被其他程式佔用";
                case MMSYSERR_NOMEM:
                    return "系統資源不足，無法開啟麥克風";
                case WAVERR_BADFORMAT:
                    return "錄音裝置不支援 8 kHz 單聲道";
                default:
                    return string.Format("無法開啟麥克風（waveInOpen={0}），請確認 Windows 隱私權設定已允許桌面應用程式存取麥克風", code);
            }
        }

        private static string GetDeviceName(uint index)
        {
            var caps = new WAVEINCAPS();
            if (waveInGetDevCaps((IntPtr)index, ref caps, (uint)Marshal.SizeOf<WAVEINCAPS>()) != 0)
            {
                return string.Empty;
            }
            return caps.szPname ?? string.Empty;
        }

        #region Win32

        private const uint WAVE_MAPPER = 0xFFFFFFFF;
        private const uint CALLBACK_NULL = 0x00000000;
        private const ushort WAVE_FORMAT_PCM = 1;

        private const uint MMSYSERR_NOERROR = 0;
        private const uint MMSYSERR_BADDEVICEID = 2;
        private const uint MMSYSERR_NODRIVER = 6;
        private const uint MMSYSERR_NOMEM = 7;
        private const uint MMSYSERR_ALLOCATED = 4;
        private const uint WAVERR_BADFORMAT = 32;

        [DllImport("winmm.dll", SetLastError = true)]
        private static extern uint waveInGetNumDevs();

        [DllImport("winmm.dll", SetLastError = true)]
        private static extern uint waveInOpen(out IntPtr phwi, uint uDeviceID, ref WAVEFORMATEX pwfx,
                                              IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

        [DllImport("winmm.dll", SetLastError = true)]
        private static extern uint waveInClose(IntPtr hwi);

        // The same entry point doubango calls in tdav_producer_dsound.c; a NULL GUID
        // means the default capture device, exactly as it passes.
        [DllImport("dsound.dll", EntryPoint = "DirectSoundCaptureCreate")]
        private static extern int DirectSoundCaptureCreate(IntPtr lpcGUID, out IntPtr ppDSC, IntPtr pUnkOuter);

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "waveInGetDevCapsW", SetLastError = true)]
        private static extern uint waveInGetDevCaps(IntPtr deviceId, ref WAVEINCAPS caps, uint capsSize);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WAVEINCAPS
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;

            // MAXPNAMELEN is 32; longer names are truncated by the driver.
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szPname;

            public uint dwFormats;
            public ushort wChannels;
            public ushort wReserved1;
        }

        #endregion
    }
}

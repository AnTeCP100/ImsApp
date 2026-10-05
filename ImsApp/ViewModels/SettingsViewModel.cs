using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ImsApp.Core.Model;
using ImsApp.Core.Services;
using Prism.Commands;

using C = ImsApp.Core.Model.Configuration.ConfFolder;
using E = ImsApp.Core.Model.Configuration.ConfEntry;

namespace ImsApp.ViewModels
{
    /// <summary>
    /// Settings page: network and security, i.e. the environment. Kept apart from the
    /// account page because these rarely change once set.
    /// </summary>
    public class SettingsViewModel : ConfigBackedViewModel
    {
        public SettingsViewModel(IConfigurationService config) : base(config)
        {
            DetectLocalIpCommand = new DelegateCommand(DetectLocalIp);
            ResetCommand = new DelegateCommand(Reset);
            Load();
        }

        #region 網路

        // Two P-CSCF addresses are kept, one per IP version. PCSCF_HOST, which is what
        // SipService and the startup local-address detection read, always mirrors the
        // one matching IpVersion, so nothing outside this page needs to know about it.

        private string _pcscfHostV4;
        public string PcscfHostV4
        {
            get => _pcscfHostV4;
            set
            {
                if (SetCfg(ref _pcscfHostV4, value, C.NETWORK, E.PCSCF_HOST_V4) && !IsLoading)
                    SyncActivePcscf();
            }
        }

        private string _pcscfHostV6;
        public string PcscfHostV6
        {
            get => _pcscfHostV6;
            set
            {
                if (SetCfg(ref _pcscfHostV6, value, C.NETWORK, E.PCSCF_HOST_V6) && !IsLoading)
                    SyncActivePcscf();
            }
        }

        /// <summary>The P-CSCF address in use, i.e. the one matching <see cref="IpVersion"/>.</summary>
        public string PcscfHost => IsIpv6 ? PcscfHostV6 : PcscfHostV4;

        private bool IsIpv6 => IpVersion == "ipv6";

        private int _pcscfPort;
        public int PcscfPort
        {
            get => _pcscfPort;
            set => SetCfg(ref _pcscfPort, value, C.NETWORK, E.PCSCF_PORT);
        }

        private string _transport;
        public string Transport
        {
            get => _transport;
            set => SetCfg(ref _transport, value, C.NETWORK, E.TRANSPORT);
        }

        public string[] TransportOptions { get; } = { "udp", "tcp" };

        private string _ipVersion;
        /// <summary>
        /// IP version of the SIP transport. doubango derives the media session's
        /// address family from it as well, so this also decides whether the SDP
        /// carries "c=IN IP4" or "c=IN IP6". It must match the address family the
        /// remote UE uses on its IMS PDN, or the UE rejects the offer with 488.
        /// </summary>
        public string IpVersion
        {
            get => _ipVersion;
            set
            {
                if (!SetCfg(ref _ipVersion, value, C.NETWORK, E.IP_VERSION) || IsLoading) return;
                SyncActivePcscf();
                FixLocalIpFamily();
                CheckAddressFamily();
            }
        }

        public string[] IpVersionOptions { get; } = { "ipv4", "ipv6" };

        private string _localIp;
        public string LocalIp
        {
            get => _localIp;
            set => SetCfg(ref _localIp, value, C.NETWORK, E.LOCAL_IP);
        }

        #endregion

        #region 安全性

        private string _amf;
        public string Amf
        {
            get => _amf;
            set => SetCfg(ref _amf, value, C.SECURITY, E.IMSAKA_AMF);
        }

        private string _operatorId;
        public string OperatorId
        {
            get => _operatorId;
            set => SetCfg(ref _operatorId, value, C.SECURITY, E.IMSAKA_OPID);
        }

        private bool _ipsecSecAgree;
        public bool IpsecSecAgree
        {
            get => _ipsecSecAgree;
            set => SetCfg(ref _ipsecSecAgree, value, C.SECURITY, E.IPSEC_SEC_AGREE);
        }

        #endregion

        #region SMS

        private string _smsc;
        /// <summary>
        /// SMS Center (IP-SM-GW) address. Outgoing messages are wrapped as RP-DATA and
        /// handed to it. Server side this is /etc/config/smsc_number.
        /// </summary>
        public string Smsc
        {
            get => _smsc;
            set => SetCfg(ref _smsc, value, C.RCS, E.SMSC);
        }

        #endregion

        private string _hint = string.Empty;
        public string Hint { get => _hint; private set => SetProperty(ref _hint, value); }

        public DelegateCommand DetectLocalIpCommand { get; }
        public DelegateCommand ResetCommand { get; }

        private void Load()
        {
            IsLoading = true;
            try
            {
                // Older profiles only have PCSCF_HOST: seed the per-version entry that
                // matches its address family from it.
                var legacy = Config.Get(C.NETWORK, E.PCSCF_HOST, Configuration.DEFAULT_NETWORK_PCSCF_HOST);
                bool legacyIsV6 = IsFamily(legacy, AddressFamily.InterNetworkV6);
                PcscfHostV4 = Config.Get(C.NETWORK, E.PCSCF_HOST_V4,
                                         legacyIsV6 ? Configuration.DEFAULT_NETWORK_PCSCF_HOST : legacy);
                PcscfHostV6 = Config.Get(C.NETWORK, E.PCSCF_HOST_V6,
                                         legacyIsV6 ? legacy : Configuration.DEFAULT_NETWORK_PCSCF_HOST_V6);
                PcscfPort = Config.Get(C.NETWORK, E.PCSCF_PORT, Configuration.DEFAULT_NETWORK_PCSCF_PORT);
                Transport = Config.Get(C.NETWORK, E.TRANSPORT, Configuration.DEFAULT_NETWORK_TRANSPORT).ToLowerInvariant();
                IpVersion = Config.Get(C.NETWORK, E.IP_VERSION, Configuration.DEFAULT_NETWORK_IP_VERSION).ToLowerInvariant();
                LocalIp = Config.Get(C.NETWORK, E.LOCAL_IP, string.Empty);

                Amf = Config.Get(C.SECURITY, E.IMSAKA_AMF, Configuration.DEFAULT_IMSAKA_AMF);
                OperatorId = Config.Get(C.SECURITY, E.IMSAKA_OPID, Configuration.DEFAULT_IMSAKA_OPID);
                IpsecSecAgree = Config.Get(C.SECURITY, E.IPSEC_SEC_AGREE, false);

                Smsc = Config.Get(C.RCS, E.SMSC, Configuration.DEFAULT_RCS_SMSC);
            }
            finally { IsLoading = false; }

            // Persist the seeded values and make PCSCF_HOST follow the selected version.
            Config.Set(C.NETWORK, E.PCSCF_HOST_V4, PcscfHostV4 ?? string.Empty);
            Config.Set(C.NETWORK, E.PCSCF_HOST_V6, PcscfHostV6 ?? string.Empty);
            SyncActivePcscf();

            // Not used in a voice and SMS build; kept off.
            Config.Set(C.NETWORK, E.PCSCF_DISCOVERY_DNS, false);
            Config.Set(C.NETWORK, E.SIGCOMP, false);
            Config.Set(C.NETWORK, E.EARLY_IMS, false);
            Config.Set(C.XCAP, E.ENABLED, false);
            Config.Set(C.RCS, E.PRESENCE_PUB, false);
            Config.Set(C.RCS, E.PRESENCE_SUB, false);
            Config.Set(C.RCS, E.RLS, false);
            Config.Set(C.RCS, E.MWI, false);
            Config.Set(C.NATT, E.USE_STUN_FOR_SIP, false);
            Config.Set(C.NATT, E.STUN_DISCO, false);
        }

        private void Reset()
        {
            PcscfHostV4 = Configuration.DEFAULT_NETWORK_PCSCF_HOST;
            PcscfHostV6 = Configuration.DEFAULT_NETWORK_PCSCF_HOST_V6;
            PcscfPort = Configuration.DEFAULT_NETWORK_PCSCF_PORT;
            Transport = Configuration.DEFAULT_NETWORK_TRANSPORT.ToLowerInvariant();
            IpVersion = Configuration.DEFAULT_NETWORK_IP_VERSION.ToLowerInvariant();
            LocalIp = string.Empty;

            Amf = Configuration.DEFAULT_IMSAKA_AMF;
            OperatorId = Configuration.DEFAULT_IMSAKA_OPID;
            IpsecSecAgree = false;
            Smsc = Configuration.DEFAULT_RCS_SMSC;

            Hint = "設定已還原為預設值";
        }

        private void DetectLocalIp()
        {
            var ip = PickLocalIp(PcscfHost);
            if (ip != null)
            {
                LocalIp = ip;
                Hint = $"已選用與 {PcscfHost} 同網段的位址";
            }
            else
            {
                Hint = $"找不到與 {PcscfHost} 同網段的本機位址";
            }
            CheckAddressFamily();
        }

        /// <summary>Write the P-CSCF matching the selected IP version into PCSCF_HOST.</summary>
        private void SyncActivePcscf()
        {
            Config.Set(C.NETWORK, E.PCSCF_HOST, PcscfHost ?? string.Empty);
            RaisePropertyChanged(nameof(PcscfHost));
        }

        /// <summary>
        /// After switching IP version, a local address of the old family is useless:
        /// re-detect one on the new P-CSCF's subnet, or clear it so doubango picks.
        /// An empty local address is re-detected too, since it is usually empty only
        /// because an earlier switch could not find one.
        /// </summary>
        private void FixLocalIpFamily()
        {
            var want = IsIpv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
            if (!string.IsNullOrWhiteSpace(LocalIp) && !IsOtherFamily(LocalIp, want))
            {
                Hint = $"已切換為 {IpVersion}，使用 P-CSCF {PcscfHost}";
                return;
            }

            var ip = PickLocalIp(PcscfHost);
            LocalIp = ip ?? string.Empty;
            Hint = ip != null
                ? $"已切換為 {IpVersion}，本機來源位址改為 {ip}"
                : $"已切換為 {IpVersion}，找不到與 {PcscfHost} 同網段的本機位址，本機來源位址已清空";
        }

        /// <summary>
        /// Warn when an address is in the wrong family: the IPv4 / IPv6 P-CSCF fields
        /// holding the other kind, or the local address not matching the selected version.
        /// A mismatch makes doubango open the wrong socket type, so REGISTER never leaves.
        /// </summary>
        private void CheckAddressFamily()
        {
            var want = IsIpv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
            if (IsOtherFamily(PcscfHostV4, AddressFamily.InterNetwork))
                Hint = "注意：P-CSCF IPv4 位址欄填的不是 IPv4 位址";
            else if (IsOtherFamily(PcscfHostV6, AddressFamily.InterNetworkV6))
                Hint = "注意：P-CSCF IPv6 位址欄填的不是 IPv6 位址";
            else if (IsOtherFamily(LocalIp, want))
                Hint = $"注意：IP 版本為 {IpVersion}，但本機來源位址不是同一種格式";
            else if (string.IsNullOrWhiteSpace(PcscfHost))
                Hint = $"注意：IP 版本為 {IpVersion}，但對應的 P-CSCF 位址尚未填寫";
        }

        private static bool IsFamily(string text, AddressFamily family)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            text = text.Trim().TrimStart('[').TrimEnd(']');
            return IPAddress.TryParse(text, out var ip) && ip.AddressFamily == family;
        }

        private static bool IsOtherFamily(string text, AddressFamily want)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            text = text.Trim().TrimStart('[').TrimEnd(']');
            return IPAddress.TryParse(text, out var ip) && ip.AddressFamily != want;
        }

        /// <summary>
        /// Pick a local address on the P-CSCF's subnet, in the P-CSCF's address family.
        /// IPv4: by netmask first, then a /24 prefix.
        /// IPv6: by on-link prefix length first, then a /64 prefix. Link-local addresses
        /// are skipped because they cannot be used as a SIP Via/Contact or SDP address.
        /// </summary>
        internal static string PickLocalIp(string peer)
        {
            if (string.IsNullOrWhiteSpace(peer)) return null;
            peer = peer.Trim().TrimStart('[').TrimEnd(']');
            if (!IPAddress.TryParse(peer, out var peerIp)) return null;

            var family = peerIp.AddressFamily;
            if (family != AddressFamily.InterNetwork && family != AddressFamily.InterNetworkV6) return null;

            var p = peerIp.GetAddressBytes();
            int fallbackBits = family == AddressFamily.InterNetwork ? 24 : 64;

            string fallback = null;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    var addr = ua.Address;
                    if (addr.AddressFamily != family) continue;
                    if (family == AddressFamily.InterNetworkV6 && addr.IsIPv6LinkLocal) continue;

                    var a = addr.GetAddressBytes();
                    int prefixBits = GetPrefixLength(ua, family);
                    if (prefixBits > 0 && SamePrefix(a, p, prefixBits))
                        return FormatAddress(addr);

                    if (fallback == null && SamePrefix(a, p, fallbackBits))
                        fallback = FormatAddress(addr);
                }
            }
            return fallback;
        }

        /// <summary>On-link prefix length of a unicast address, or 0 if unknown.</summary>
        private static int GetPrefixLength(UnicastIPAddressInformation ua, AddressFamily family)
        {
            try
            {
                if (ua.PrefixLength > 0) return ua.PrefixLength;
            }
            catch (System.PlatformNotSupportedException) { }

            if (family == AddressFamily.InterNetwork)
            {
                var mask = ua.IPv4Mask?.GetAddressBytes();
                if (mask != null && mask.Length == 4)
                    return mask.Sum(b => System.Numerics.BitOperations.PopCount(b));
            }
            return 0;
        }

        /// <summary>True if the first <paramref name="bits"/> bits of both addresses match.</summary>
        private static bool SamePrefix(byte[] a, byte[] b, int bits)
        {
            if (a.Length != b.Length || bits > a.Length * 8) return false;
            int full = bits / 8, rest = bits % 8;
            for (int i = 0; i < full; i++)
                if (a[i] != b[i]) return false;
            if (rest == 0) return true;
            int mask = 0xFF << (8 - rest) & 0xFF;
            return (a[full] & mask) == (b[full] & mask);
        }

        /// <summary>Address text without the IPv6 scope id ("%12"), which doubango cannot parse.</summary>
        private static string FormatAddress(IPAddress addr)
        {
            if (addr.AddressFamily == AddressFamily.InterNetworkV6 && addr.ScopeId != 0)
                addr = new IPAddress(addr.GetAddressBytes());
            return addr.ToString();
        }
    }
}

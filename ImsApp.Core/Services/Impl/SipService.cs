/*
* Boghe IMS/RCS Client - Copyright (C) 2010 Mamadou Diop.
*
* Contact: Mamadou Diop <diopmamadou(at)doubango.org>
*	
* This file is part of Boghe Project (http://code.google.com/p/boghe)
*
* Boghe is free software: you can redistribute it and/or modify it under the terms of 
* the GNU General Public License as published by the Free Software Foundation, either version 3 
* of the License, or (at your option) any later version.
*	
* Boghe is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY;
* without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  
* See the GNU General Public License for more details.
*	
* You should have received a copy of the GNU General Public License along 
* with this program; if not, write to the Free Software Foundation, Inc., 
* 59 Temple Place - Suite 330, Boston, MA  02111-1307, USA.
*
*/
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ImsApp.Core.Logging;
using ImsApp.Core.Sip;
using ImsApp.Core.Sip.Events;
using ImsApp.Core.Model;
using System.Threading;
using ImsApp.Core.Events;
using org.doubango.tinyWRAP;
#if WINRT
using tmedia_srtp_type_t = doubango_rt.BackEnd.rt_tmedia_srtp_type_t;
#endif

namespace ImsApp.Core.Services.Impl
{
    public partial class SipService : ISipService
    {
        private static readonly ILog LOG = LogManager.GetLogger(typeof(SipService));

        // Constructor injection rather than Boghe's ServiceManager service locator,
        // so Core does not depend on WPF.
        private readonly IConfigurationService configurationService;

        private readonly Preferences mPreferences;
        private MySipStack mSipStack;
        private MySipCallback mSipCallback;
        private MySipDebugCallback mDebugCallback;

        private MyRegistrationSession mRegSession;

        private String defaultIdentity;
        private int codecs;

        // Deduplication of incoming messages: when the server does not see our RP-ACK
        // it retransmits the same MESSAGE, which would otherwise appear twice.
        private const int MAX_SEEN_INCOMING_MESSAGES = 64;
        private readonly object mSeenIncomingLock = new object();
        private readonly HashSet<String> mSeenIncoming = new HashSet<String>();
        private readonly Queue<String> mSeenIncomingOrder = new Queue<String>();

        /// <summary>
        /// Mark an incoming message as seen. True the first time, false for a
        /// retransmission.
        /// </summary>
        /// <param name="key">Message identifier, e.g. "Call-ID|CSeq" or "OA|MR".</param>
        internal bool MarkIncomingMessageSeen(String key)
        {
            if (String.IsNullOrEmpty(key))
            {
                // No usable identifier: let it through rather than risk dropping a real
                // message.
                return true;
            }

            lock (this.mSeenIncomingLock)
            {
                if (!this.mSeenIncoming.Add(key))
                {
                    return false;
                }

                this.mSeenIncomingOrder.Enqueue(key);
                while (this.mSeenIncomingOrder.Count > MAX_SEEN_INCOMING_MESSAGES)
                {
                    this.mSeenIncoming.Remove(this.mSeenIncomingOrder.Dequeue());
                }

                return true;
            }
        }

        public SipService(IConfigurationService configurationService)
        {
            if (configurationService == null) throw new ArgumentNullException("configurationService");
            this.configurationService = configurationService;
            mPreferences = new Preferences();

            // The heartbeat follows registration state. Subscribing to our own events
            // keeps all the start/stop conditions in one place.
            //
            // EventHandlerTrigger is synchronous, so both handlers run on doubango's
            // event thread and must do no more than start or stop a timer.
            this.onRegistrationEvent += OnRegistrationEventForHeartbeat;
            this.onStackEvent += OnStackEventForHeartbeat;
        }

        private void OnRegistrationEventForHeartbeat(object sender, RegistrationEventArgs e)
        {
            switch (e.Type)
            {
                case RegistrationEventTypes.REGISTRATION_OK:
                    StartHeartbeat();
                    break;

                case RegistrationEventTypes.REGISTRATION_NOK:
                case RegistrationEventTypes.UNREGISTRATION_OK:
                case RegistrationEventTypes.UNREGISTRATION_NOK:
                    StopHeartbeat();
                    break;
            }
        }

        private void OnStackEventForHeartbeat(object sender, StackEventArgs e)
        {
            if (e.Type == StackEventTypes.DISCONNECTED ||
                e.Type == StackEventTypes.START_NOK ||
                e.Type == StackEventTypes.STOP_OK)
            {
                StopHeartbeat();
            }
        }

        ~SipService()
        {
            LOG.Debug("~SipService");
        }

        #region IService

        public bool Start()
        {
            // configurationService is injected by the constructor. The original
            // XcapService / ContactService subscriptions are gone.

            this.Codecs = this.configurationService.Get(Configuration.ConfFolder.MEDIA,
                        Configuration.ConfEntry.CODECS, Configuration.DEFAULT_MEDIA_CODECS);

            // Only worth a log line when someone has overridden the codec list.
            if (this.Codecs != Configuration.DEFAULT_MEDIA_CODECS)
            {
                LOG.Info(String.Format("Codecs overridden by profile: 0x{0:X} [{1}] (default 0x{2:X})",
                        this.Codecs, DescribeCodecs(this.Codecs), Configuration.DEFAULT_MEDIA_CODECS));
            }

            return true;
        }

#if WINDOWS_PHONE
        public bool Stop(bool bEnteringBackground)
#else
        public bool Stop()
#endif
        {
            bool ret = true;

            // Stop the heartbeat first, or its timer can build an OptionsSession on a
            // stack that is already gone.
            StopHeartbeat();

#if WINDOWS_PHONE
            if (bEnteringBackground)
            {
                if (mSipStack != null && mSipStack.WrappedStack != null)
                {
                    mSipStack.WrappedStack.setDebugCallback(null);
                }
            }
#endif

            if (mSipStack != null && (mSipStack.State == MySipStack.STACK_STATE.STARTED || mSipStack.State == MySipStack.STACK_STATE.STARTING))
            {
                ret = mSipStack.WrappedStack.stop();
            }

#if WINDOWS_PHONE
            if (bEnteringBackground)
            {
                mSipStack = null;
                mSipCallback = null;
                mDebugCallback = null;
                mRegSession = null;
            }
#endif
            return ret;
        }

        #endregion

        #region ISipService

        public event EventHandler<RegistrationEventArgs> onRegistrationEvent;
        public event EventHandler<StackEventArgs> onStackEvent;
        public event EventHandler<InviteEventArgs> onInviteEvent;
        public event EventHandler<MessagingEventArgs> onMessagingEvent;
        public event EventHandler<InfoEventArgs> onInfoEvent;

        public String DefaultIdentity 
        {
            get { return this.defaultIdentity; }
            set { this.defaultIdentity = value; }
        }

        public MySipStack SipStack
        {
            get { return this.mSipStack; }
        }

        public bool IsRegistered
        {
            get
            {
                if (mRegSession != null)
                {
                    return mRegSession.IsConnected;
                }
                return false;
            }
        }

        // Removed: IsXcapEnabled / IsPublicationEnabled / IsSubscriptionEnabled /
        //          IsSubscriptionToRLSEnabled, plus SubRLSContent / SubRegContent /
        //          SubMwiContent / SubWinfoContent
        //          (out of scope for a voice and SMS build)

        public int Codecs
        {
            get { return this.codecs; }
            set 
            {
                this.codecs = value;
#if WINRT
                doubango_rt.BackEnd.rtSipStack.setCodecs((doubango_rt.BackEnd.rt_tdav_codec_id_t)value);
#else
                org.doubango.tinyWRAP.SipStack.setCodecs((tdav_codec_id_t)value);
#endif
            }
        }

        public bool StopStack()
        {
            if (this.mSipStack != null)
            {
                return mSipStack.WrappedStack.stop();
            }
            return true;
        }

        public bool Register()
        {
            mPreferences.realm = this.configurationService.Get(
                    Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.REALM,
                    Configuration.DEFAULT_NETWORK_REALM);
            mPreferences.impi = this.configurationService.Get(
                    Configuration.ConfFolder.IDENTITY, Configuration.ConfEntry.IMPI,
                    Configuration.DEFAULT_IDENTITY_IMPI);
            mPreferences.impu = this.configurationService.Get(
                    Configuration.ConfFolder.IDENTITY, Configuration.ConfEntry.IMPU,
                    Configuration.DEFAULT_IDENTITY_IMPU);
            mPreferences.local_ip = this.configurationService.Get(
                    Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.LOCAL_IP,
                    Configuration.DEFAULT_NETWORK_LOCAL_IP);
            mPreferences.local_port = this.configurationService.Get(
                    Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.LOCAL_PORT,
                    Configuration.DEFAULT_NETWORK_LOCAL_PORT);
            tmedia_srtp_type_t srtpType = (tmedia_srtp_type_t)Enum.Parse(typeof(tmedia_srtp_type_t), this.configurationService.Get(Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.SRTP_TYPE, Configuration.DEFAULT_SECURITY_SRTP_TYPE), true);
            mPreferences.dtls_srtp = ((srtpType & tmedia_srtp_type_t.tmedia_srtp_type_dtls) == tmedia_srtp_type_t.tmedia_srtp_type_dtls);

            LOG.Info(String.Format(
                    "realm='{0}', impu='{1}', impi='{2}', local_ip='{3}', local_port='{4}'", mPreferences.realm, mPreferences.impu, mPreferences.impi, mPreferences.local_ip, mPreferences.local_port));

            if (mSipCallback == null)
            {
                mSipCallback = new MySipCallback(this);
            }
            if (mDebugCallback == null)
            {
                mDebugCallback = new MySipDebugCallback();
            }

            if (mSipStack == null)
            {
                mSipStack = new MySipStack(this.mSipCallback, mPreferences.realm, mPreferences.impi, mPreferences.impu);
                mSipStack.SipService = this;
                mSipStack.WrappedStack.setDebugCallback(mDebugCallback);
            }
            else
            {
                if (!mSipStack.WrappedStack.setRealm(mPreferences.realm))
                {
                    LOG.Error(String.Format("Failed to set realm: {0}", mPreferences.realm));
                    return false;
                }
                if (!mSipStack.WrappedStack.setIMPI(mPreferences.impi))
                {
                    LOG.Error(String.Format("Failed to set IMPI: {0}", mPreferences.impi));
                    return false;
                }
                if (!mSipStack.WrappedStack.setIMPU(mPreferences.impu))
                {
                    LOG.Error(String.Format("Failed to set IMPU: {0}", mPreferences.impu));
                    return false;
                }
            }

            // Set local IP
            if (!String.IsNullOrEmpty(mPreferences.local_ip))
            {
                if (!mSipStack.WrappedStack.setLocalIP(mPreferences.local_ip))
                {
                    LOG.Error(String.Format("Failed to set Local IP: {0}", mPreferences.local_ip));
                    return false;
                }
            }

            // Set local Port
            if (mPreferences.local_port > 1024 && mPreferences.local_port < 0xFFFF)
            {
                if (!mSipStack.WrappedStack.setLocalPort((ushort)mPreferences.local_port))
                {
                    LOG.Error(String.Format("Failed to set Local Port: {0}", mPreferences.local_port));
                    return false;
                }
            }

            // Set the display name
            // Applied here rather than in the UI layer, so From/To still get a display
            // name when Core is used on its own.
            String displayName = this.configurationService.Get(
                    Configuration.ConfFolder.IDENTITY, Configuration.ConfEntry.DISPLAY_NAME,
                    Configuration.DEFAULT_IDENTITY_DISPLAY_NAME);
            if (!String.IsNullOrEmpty(displayName))
            {
                mSipStack.WrappedStack.setDisplayName(displayName);
            }

            // Set the password
            mSipStack.WrappedStack.setPassword(this.configurationService.Get(
                    Configuration.ConfFolder.IDENTITY, Configuration.ConfEntry.PASSWORD,
                    ImsApp.Core.Utils.StringUtils.nullptr));

            // Set AMF
            mSipStack.WrappedStack.setAMF(this.configurationService.Get(
                    Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.IMSAKA_AMF,
                    Configuration.DEFAULT_IMSAKA_AMF));

            // Set Operator Id
            mSipStack.WrappedStack.setOperatorId(this.configurationService.Get(
                    Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.IMSAKA_OPID,
                    Configuration.DEFAULT_IMSAKA_OPID));

            // Set the IMS-AKA algorithm.
            // Must match the IMS server: Milenage and the TS 34.108 Annex 8 test
            // algorithm produce completely different MACs, so a mismatch fails
            // registration every time with "XMAC_A <> MAC_A" and no other clue.
            String akaAlgorithm = this.configurationService.Get(
                    Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.IMSAKA_ALGORITHM,
                    Configuration.DEFAULT_IMSAKA_ALGORITHM);
            bool useTestAlgo = String.Equals(akaAlgorithm, Configuration.IMSAKA_ALGORITHM_TEST,
                    StringComparison.InvariantCultureIgnoreCase);
            LOG.Info(String.Format("IMS-AKA algorithm = {0}", useTestAlgo ? "test (TS 34.108 Annex 8)" : "milenage"));
            mSipStack.WrappedStack.setIMSAKAUseTestAlgo(useTestAlgo);

            // Check stack validity
            if (!mSipStack.WrappedStack.isValid())
            {
                LOG.Error("Trying to use invalid stack");
                return false;
            }

            // Set STUN information
            if (this.configurationService.Get(Configuration.ConfFolder.NATT, Configuration.ConfEntry.USE_STUN_FOR_SIP, Configuration.DEFAULT_NATT_USE_STUN_FOR_SIP))
            {
                LOG.Debug("STUN=yes");
                mSipStack.WrappedStack.setSTUNEnabled(true);
                if (this.configurationService.Get(Configuration.ConfFolder.NATT, Configuration.ConfEntry.STUN_DISCO, Configuration.DEFAULT_NATT_STUN_DISCO))
                {
                    String domain = mPreferences.realm.Substring(mPreferences.realm.IndexOf(':') + 1);
                    ushort port = 0;
                    String server;
#if WINRT
#if WINDOWS_PHONE
                    doubango_rt.BackEnd.rtDnsResult dnsResult = mSipStack.WrappedStack.dnsSrv(String.Format("_stun._udp.{0}", domain));
                    server = dnsResult.Address;
                    port = dnsResult.Port;
#else
                    IntPtr _port = System.Runtime.InteropServices.Marshal.AllocHGlobal(sizeof(ushort));
                    server = mSipStack.WrappedStack.dnsSrv(String.Format("_stun._udp.{0}", domain), _port);
                    port = (ushort)System.Runtime.InteropServices.Marshal.ReadInt16(_port);
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(_port);
#endif
#else
                    server = mSipStack.WrappedStack.dnsSrv(String.Format("_stun._udp.{0}", domain), out port);
#endif
                    if (server == null)
                    {
                        LOG.Error("STUN discovery has failed");
                    }
                    LOG.Debug(String.Format("STUN1 - server={0} and port={1}", server, port));
                    mSipStack.WrappedStack.setSTUNServer(server, port);// Needed event if null
                }
                else
                {
                    String server = this.configurationService.Get(Configuration.ConfFolder.NATT, Configuration.ConfEntry.STUN_SERVER, Configuration.DEFAULT_NATT_STUN_SERVER);
                    int port = this.configurationService.Get(Configuration.ConfFolder.NATT, Configuration.ConfEntry.STUN_PORT, Configuration.DEFAULT_NATT_STUN_PORT);
                    LOG.Info(String.Format("STUN2 - server={0} and port={1}", server, port));
                    mSipStack.WrappedStack.setSTUNServer(server, (ushort)port);
                }
            }
            else
            {
                LOG.Debug("STUN=no");
                mSipStack.WrappedStack.setSTUNEnabled(false);
            }

            // Set Proxy-CSCF
            mPreferences.pcscf_host = this.configurationService.Get(
                    Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.PCSCF_HOST,
                    ImsApp.Core.Utils.StringUtils.nullptr); // null will trigger DNS NAPTR+SRV
            mPreferences.pcscf_port = this.configurationService.Get(
                    Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.PCSCF_PORT,
                    Configuration.DEFAULT_NETWORK_PCSCF_PORT);
            mPreferences.transport = this.configurationService.Get(
                    Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.TRANSPORT,
                    Configuration.DEFAULT_NETWORK_TRANSPORT);
            mPreferences.ipversion = this.configurationService.Get(
                    Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.IP_VERSION,
                    Configuration.DEFAULT_NETWORK_IP_VERSION);

            LOG.Debug(String.Format(
                    "pcscf-host='{0}', pcscf-port='{1}', transport='{2}', ipversion='{3}'",
                    mPreferences.pcscf_host, mPreferences.pcscf_port, mPreferences.transport, mPreferences.ipversion));

            if (!mSipStack.WrappedStack.setProxyCSCF(mPreferences.pcscf_host, (ushort)mPreferences.pcscf_port, mPreferences.transport,
                    mPreferences.ipversion))
            {
                LOG.Error("Failed to set Proxy-CSCF parameters");
                return false;
            }

            // Set TLS parameters (used for both DTLS-SRTP and TLS)
            String privKey = this.configurationService.Get(Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.TLS_PRIV_KEY_FILE, Configuration.DEFAULT_TLS_PRIV_KEY_FILE);
            String pubKey = this.configurationService.Get(Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.TLS_PUB_KEY_FILE, Configuration.DEFAULT_TLS_PUB_KEY_FILE);
            String caKey = this.configurationService.Get(Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.TLS_CA_FILE, Configuration.DEFAULT_TLS_CA_FILE);

            LOG.Debug(String.Format("TLS pubKey={0} privKey={1} caKey={2} dtls-strp={3}", privKey, pubKey, caKey, mPreferences.dtls_srtp));
            if (!mSipStack.WrappedStack.setSSLCertificates(privKey, pubKey, caKey))
            {
                LOG.Error("Failed to set SSL certificates");
            }

            // Set IPSec => only if TLS is disabled
            if (this.configurationService.Get(Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.IPSEC_SEC_AGREE, Configuration.DEFAULT_SECURITY_IPSEC_SEC_AGREE))
            {
                mPreferences.ipsec_secagree = true;
                String algo = this.configurationService.Get(Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.IPSEC_ALGO, Configuration.DEFAULT_SECURITY_IPSEC_ALGO);
                String ealgo = this.configurationService.Get(Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.IPSEC_EALGO, Configuration.DEFAULT_SECURITY_IPSEC_EALGO);
                String mode = this.configurationService.Get(Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.IPSEC_MODE, Configuration.DEFAULT_SECURITY_IPSEC_MODE);
                String proto = this.configurationService.Get(Configuration.ConfFolder.SECURITY, Configuration.ConfEntry.IPSEC_PROTO, Configuration.DEFAULT_SECURITY_IPSEC_PROTO);

                LOG.Debug(String.Format("IPSec secagree enable with algo={0} ealgo={1} mode={2} proto={3}", algo, ealgo, mode, proto));
                if (!mSipStack.WrappedStack.setIPSecParameters(algo, ealgo, mode, proto) || !mSipStack.WrappedStack.setIPSecSecAgree(true))
                {
                    LOG.Error("Failed to set IPSec parameters");
                }
            }
            else if (mPreferences.ipsec_secagree)
            {
                mPreferences.ipsec_secagree = false;
                // Disable IPSec secagree
                mSipStack.WrappedStack.setIPSecSecAgree(false);
            }
           

            // Whether to use DNS NAPTR+SRV for the Proxy-CSCF discovery (even if the DNS requests are sent only when the stack starts,
            // should be done after setProxyCSCF())
            mSipStack.WrappedStack.setDnsDiscovery(this.configurationService.Get(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.PCSCF_DISCOVERY_DNS, Configuration.DEFAULT_NETWORK_PCSCF_DISCOVERY_DNS));

            // enable/disable 3GPP early IMS
            mSipStack.WrappedStack.setEarlyIMS(this.configurationService.Get(
                    Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.EARLY_IMS,
                    Configuration.DEFAULT_NETWORK_EARLY_IMS));

            // SigComp (only update compartment Id if changed)
            if (this.configurationService.Get(Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.SIGCOMP, Configuration.DEFAULT_NETWORK_SIGCOMP))
            {
                String compId = String.Format("urn:uuid:{0}", Guid.NewGuid().ToString());
                this.mSipStack.SigCompId = compId;
                LOG.Debug(String.Format("SigComp enable with uuid={0}", compId));
            }
            else
            {
                this.mSipStack.SigCompId = null;
            }

            // Set Privacy
            this.mSipStack.Privacy = this.configurationService.Get(Configuration.ConfFolder.IDENTITY, Configuration.ConfEntry.PRIVACY, Configuration.DEFAULT_IDENTITY_PRIVACY);

            // SDP offer switches (AVPF / rtcp-mux / precondition), read on every register
            ApplyMediaDefaults();

            // Start the Stack
            if (!mSipStack.WrappedStack.start())
            {
                LOG.Error("Failed to start the SIP stack");
                return false;
            }

            // Other Preference values
            mPreferences.xcap_enabled = this.configurationService.Get(
                    Configuration.ConfFolder.XCAP, Configuration.ConfEntry.ENABLED,
                    Configuration.DEFAULT_XCAP_ENABLED);
            mPreferences.presence_sub = this.configurationService.Get(
                    Configuration.ConfFolder.RCS, Configuration.ConfEntry.PRESENCE_SUB,
                    Configuration.DEFAULT_RCS_PRESENCE_SUB);
            mPreferences.presence_rls = this.configurationService.Get(
                    Configuration.ConfFolder.RCS, Configuration.ConfEntry.RLS,
                    Configuration.DEFAULT_RCS_RLS);
            mPreferences.presence_pub = this.configurationService.Get(
                    Configuration.ConfFolder.RCS, Configuration.ConfEntry.PRESENCE_PUB,
                    Configuration.DEFAULT_RCS_PRESENCE_PUB);
            mPreferences.mwi = this.configurationService.Get(
                    Configuration.ConfFolder.RCS, Configuration.ConfEntry.MWI,
                    Configuration.DEFAULT_RCS_MWI);

            // Create registration session
            if (mRegSession == null)
            {
                mRegSession = new MyRegistrationSession(this.mSipStack);
            }
            else
            {
                mRegSession.SigCompId = this.mSipStack.SigCompId;
            }

            // Set/update From URI. For Registration ToUri should be equals to realm
            // (done by the stack)
            mRegSession.FromUri = mPreferences.impu;
            /* this.regSession.setToUri(mPreferences.impu); */

            // Update default identity to the current IMPU before registering
            this.DefaultIdentity = mPreferences.impu;

            if (!mRegSession.register())
            {
                LOG.Error("Failed to send REGISTER request");
                return false;
            }

            return true;
        }

        /// <summary>
        /// Apply the SDP-shaping switches from the profile. They exist so a strict VoLTE
        /// terminal that rejects our offer with 488 can be probed one attribute at a time:
        ///   MEDIA / AVPF_MODE        none | optional | mandatory  -> a=tcap/a=pcfg, RTP/AVPF
        ///   QOS   / USE_RTCPMUX      true | false                 -> a=rtcp-mux
        ///   QOS   / PRECOND_TYPE     none | segmented | e2e       -> precondition (RFC 3312)
        ///   QOS   / PRECOND_STRENGTH none | optional | mandatory
        /// AVPF and rtcp-mux are process-wide doubango defaults read when a media session
        /// is created; precondition is per call and is applied in MyAVSession.
        /// Values are read on every register, so a change takes effect after re-login.
        /// </summary>
        private void ApplyMediaDefaults()
        {
            var avpfText = this.configurationService.Get(Configuration.ConfFolder.MEDIA,
                    Configuration.ConfEntry.AVPF_MODE, Configuration.DEFAULT_MEDIA_AVPF_MODE);
            var avpf = ParseEnum(avpfText, "tmedia_mode_", tmedia_mode_t.tmedia_mode_optional);
            if (!MediaSessionMgr.defaultsSetAvpfMode(avpf))
            {
                LOG.Error(String.Format("Failed to set AVPF mode: {0}", avpf));
            }

            var rtcpMux = this.configurationService.Get(Configuration.ConfFolder.QOS,
                    Configuration.ConfEntry.USE_RTCPMUX, Configuration.DEFAULT_QOS_USE_RTCPMUX);
            if (!MediaSessionMgr.defaultsSetRtcpMuxEnabled(rtcpMux))
            {
                LOG.Error(String.Format("Failed to set rtcp-mux: {0}", rtcpMux));
            }

            var precondType = ParseEnum(this.configurationService.Get(Configuration.ConfFolder.QOS,
                    Configuration.ConfEntry.PRECOND_TYPE, Configuration.DEFAULT_QOS_PRECOND_TYPE),
                    "tmedia_qos_stype_", tmedia_qos_stype_t.tmedia_qos_stype_none);
            var precondStrength = ParseEnum(this.configurationService.Get(Configuration.ConfFolder.QOS,
                    Configuration.ConfEntry.PRECOND_STRENGTH, Configuration.DEFAULT_QOS_PRECOND_STRENGTH),
                    "tmedia_qos_strength_", tmedia_qos_strength_t.tmedia_qos_strength_none);

            // A type without a strength (or the reverse) would emit half a precondition.
            if (precondType == tmedia_qos_stype_t.tmedia_qos_stype_none ||
                precondStrength == tmedia_qos_strength_t.tmedia_qos_strength_none)
            {
                precondType = tmedia_qos_stype_t.tmedia_qos_stype_none;
                precondStrength = tmedia_qos_strength_t.tmedia_qos_strength_none;
            }
            mSipStack.PrecondType = precondType;
            mSipStack.PrecondStrength = precondStrength;

            // Log only the switches that differ from the defaults, so a normal profile
            // stays quiet and an experiment left switched on is easy to spot.
            var overridden = new List<String>();
            if (avpf != tmedia_mode_t.tmedia_mode_optional)
                overridden.Add(String.Format("avpf={0}", avpf));
            if (rtcpMux != Configuration.DEFAULT_QOS_USE_RTCPMUX)
                overridden.Add(String.Format("rtcp-mux={0}", rtcpMux));
            if (precondType != tmedia_qos_stype_t.tmedia_qos_stype_none)
                overridden.Add(String.Format("precond={0}/{1}", precondType, precondStrength));
            if (overridden.Count > 0)
            {
                LOG.Info("SDP switches overridden by profile: " + String.Join(", ", overridden));
            }
        }

        /// <summary>Names of the codecs set in a CODECS bit mask, e.g. "amr_nb_oa, amr_nb_be".</summary>
        private static String DescribeCodecs(int codecs)
        {
            // Walk the names in declaration order and keep the first name per value:
            // several deprecated aliases (h264_bp10/20/30) share h264_bp's value, and
            // Enum.ToString() would pick one of them arbitrarily.
            var names = new List<String>();
            var seen = new HashSet<int>();
            foreach (String name in Enum.GetNames(typeof(tdav_codec_id_t)))
            {
                int bit = (int)Enum.Parse(typeof(tdav_codec_id_t), name);
                // Single-bit values only; skips "none" and any combined values.
                if (bit != 0 && (bit & (bit - 1)) == 0 && (codecs & bit) == bit && seen.Add(bit))
                {
                    names.Add(name.Replace("tdav_codec_id_", String.Empty));
                }
            }
            return String.Join(", ", names);
        }

        /// <summary>
        /// Parse a profile value into a doubango enum. Accepts both the full enum name
        /// ("tmedia_mode_none") and the short form without the prefix ("none"), case-insensitive.
        /// Falls back to <paramref name="fallback"/> on anything unrecognised.
        /// </summary>
        private static T ParseEnum<T>(String text, String prefix, T fallback) where T : struct
        {
            if (String.IsNullOrWhiteSpace(text)) return fallback;
            text = text.Trim();
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                text = prefix + text;
            }
            T value;
            if (Enum.TryParse<T>(text, true, out value) && Enum.IsDefined(typeof(T), value))
            {
                return value;
            }
            LOG.Warn(String.Format("Unrecognised value '{0}' for {1}, using {2}", text, typeof(T).Name, fallback));
            return fallback;
        }

        public bool UnRegister()
        {
            if (this.IsRegistered)
            {
                new Thread(new ThreadStart(delegate
                {
                    mSipStack.WrappedStack.stop();
                })).Start();
            }
            else
            {
                LOG.Debug("Already unregistered");
            }
            return true;
        }

        // [removed: XCAP / presence / subscription code]

        public bool RaiseEvent(EventArgs eargs)
        {
            if (eargs is MessagingEventArgs)
            {
                EventHandlerTrigger.TriggerEvent<MessagingEventArgs>(this.onMessagingEvent, this, (eargs as MessagingEventArgs));
                return true;
            }
            LOG.Error("Cannot raise event with type = " + eargs);
            return false;
        }

        #endregion


        private void DoPostRegistrationOp()
        {
            LOG.Debug("Post Registration Operations");

            // Guard
            if (!this.IsRegistered)
            {
                return;
            }

        // [removed: XCAP / presence / subscription code]
        }
    }
}

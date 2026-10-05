/*
* ImsApp.Core -- ported from the Boghe IMS/RCS Client (GPLv3)
* Copyright (C) 2010 Mamadou Diop.
*
* Keeps only what voice calls and SMS over VoLTE need. XCAP, presence, the various
* subscriptions and HyperAvailability have been removed.
*/
using System;
using ImsApp.Core.Sip;
using ImsApp.Core.Sip.Events;

namespace ImsApp.Core.Services
{
    public interface ISipService : IService
    {
        /// <summary>The public identity (IMPU) currently in use.</summary>
        String DefaultIdentity { get; set; }

        MySipStack SipStack { get; }

        bool IsRegistered { get; }

        /// <summary>Bit mask of enabled codecs, a combination of tdav_codec_id_t values.</summary>
        int Codecs { get; set; }

        bool StopStack();

        bool Register();

        bool UnRegister();

        /// <summary>Forwards an event from the internal callbacks; also accepts simulated events.</summary>
        bool RaiseEvent(EventArgs eargs);

        /// <summary>
        /// IMS service reachability as judged by the heartbeat. True while the heartbeat
        /// is not running: not measuring is not the same as down.
        /// </summary>
        bool IsServerReachable { get; }

        event EventHandler<HeartbeatEventArgs> onHeartbeatEvent;

        event EventHandler<RegistrationEventArgs> onRegistrationEvent;
        event EventHandler<StackEventArgs> onStackEvent;
        event EventHandler<InviteEventArgs> onInviteEvent;
        event EventHandler<MessagingEventArgs> onMessagingEvent;
    }
}

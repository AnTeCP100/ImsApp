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
using org.doubango.tinyWRAP;
using ImsApp.Core.Events;
using ImsApp.Core.Sip.Events;
using System.Threading;
using ImsApp.Core.Sip;
using ImsApp.Core.Utils;
using ImsApp.Core.Model;
using System.Runtime.InteropServices;
#if WINRT
using SipEvent = doubango_rt.BackEnd.rtISipEvent;
using DialogEvent = doubango_rt.BackEnd.rtDialogEvent;
using StackEvent = doubango_rt.BackEnd.rtStackEvent;
using InviteEvent = doubango_rt.BackEnd.rtInviteEvent;
using MessagingEvent = doubango_rt.BackEnd.rtMessagingEvent;
using InfoEvent = doubango_rt.BackEnd.rtInfoEvent;
using OptionsEvent = doubango_rt.BackEnd.rtOptionsEvent;
using PublicationEvent = doubango_rt.BackEnd.rtPublicationEvent;
using RegistrationEvent = doubango_rt.BackEnd.rtRegistrationEvent;
using SubscriptionEvent = doubango_rt.BackEnd.rtSubscriptionEvent;

using SipSession = doubango_rt.BackEnd.rtISipSession;
using MsrpSession = doubango_rt.BackEnd.rtMsrpSession;
using OptionsSession = doubango_rt.BackEnd.rtOptionsSession;
using InviteSession = doubango_rt.BackEnd.rtIInviteSession;
using CallSession = doubango_rt.BackEnd.rtCallSession;
using SubscriptionSession = doubango_rt.BackEnd.rtSubscriptionSession;
using InfoSession = doubango_rt.BackEnd.rtInfoSession;
using MessagingSession = doubango_rt.BackEnd.rtMessagingSession;

using ActionConfig = doubango_rt.BackEnd.rtActionConfig;
using SipMessage = doubango_rt.BackEnd.rtSipMessage;

using tsip_options_event_type_t = doubango_rt.BackEnd.rt_tsip_options_event_type_t;
using tsip_request_type_t = doubango_rt.BackEnd.rt_tsip_request_type_t;
using tsip_invite_event_type_t = doubango_rt.BackEnd.rt_tsip_invite_event_type_t;
using tsip_message_event_type_t = doubango_rt.BackEnd.rt_tsip_message_event_type_t;
using tsip_subscribe_event_type_t = doubango_rt.BackEnd.rt_tsip_subscribe_event_type_t;
using tsip_info_event_type_t = doubango_rt.BackEnd.rt_tsip_info_event_type_t;
using twrap_media_type_t = doubango_rt.BackEnd.rt_twrap_media_type_t;

#endif

namespace ImsApp.Core.Services.Impl
{
    partial class SipService
    {
        internal class MySipCallback : SipCallback
        {
            private readonly SipService sipService;

            internal MySipCallback(SipService sipService)
                : base()
            {
                this.sipService = sipService;
            }

            /// <summary>
            /// Runs a callback body and swallows anything it throws.
            ///
            /// These overrides are SWIG director callbacks: doubango calls them from its
            /// own native event thread. A managed exception escaping one unwinds into
            /// native code, and the CLR's answer to an unhandled exception on a thread
            /// that entered from native code is to kill the process - no dialog, no log,
            /// no stack. One null session reference is enough. Every failure here has to
            /// stop at this boundary and become a log line instead.
            ///
            /// Returning 0 is what doubango treats as "handled"; returning an error code
            /// makes it tear the session down, which is not what a bug on our side should
            /// cause.
            /// </summary>
            private static int Guarded(string name, Func<int> body)
            {
                try
                {
                    return body();
                }
                catch (Exception ex)
                {
                    try { LOG.Error(String.Format("Unhandled exception in {0}; swallowed to keep the process alive", name), ex); }
                    catch { /* logging must never be the thing that kills us */ }
                    return 0;
                }
            }

            /// <summary>
            /// Registration events
            /// </summary>
            /// <param name="e"></param>
            /// <returns></returns>
            public override int OnRegistrationEvent(RegistrationEvent e)
            {
                return 0;
            }

            /// <summary>
            /// Publication events
            /// </summary>
            /// <param name="e"></param>
            /// <returns></returns>
            // [removed: public override int OnPublicationEvent]

            /// <summary>
            /// Messaging events
            /// </summary>
            /// <param name="e"></param>
            /// <returns></returns>
            public override int OnInfoEvent(InfoEvent e)
            {
                return Guarded("OnInfoEvent", () => OnInfoEventCore(e));
            }

            private int OnInfoEventCore(InfoEvent e)
            {
                tsip_info_event_type_t type = e.getType();

                switch (type)
                {
                    case tsip_info_event_type_t.tsip_ao_info:
                        {
                            break;
                        }
                    case tsip_info_event_type_t.tsip_i_info:
                        {
                            SipMessage message = e.getSipMessage();
                            InfoSession session = e.getSession();
                            uint sessionId;

                            if (session == null)
                            {
                                /* "Server-side-session" e.g. Initial MESSAGE sent by the remote party */
                                session = e.takeSessionOwnership();
                            }

                            if (session == null)
                            {
                                LOG.Error("Failed to take session ownership");
                            }

                            if (message == null)
                            {
                                LOG.Error("Invalid message");

                                session.reject();
                                session.Dispose();
                                return 0;
                            }

                            sessionId = session.getId();
                            String from = message.getSipHeaderValue("f");
                            String contentType = message.getSipHeaderValue("c");
#if WINRT
#if WINDOWS_PHONE
                            byte[] bytes = Encoding.UTF8.GetBytes(message.getSipContent());
#else
                            uint contentLength = message.getSipContentLength();
                            IntPtr payloadPtr = Marshal.AllocHGlobal((int)contentLength);
                            contentLength = message.getSipContent(payloadPtr, contentLength);
                            byte[] bytes = new byte[contentLength];
                            Marshal.Copy(payloadPtr, bytes, 0, bytes.Length);
                            Marshal.FreeHGlobal(payloadPtr);
#endif
#else
                            byte[] bytes = message.getSipContent();
#endif

                            if (bytes == null || bytes.Length == 0)
                            {
                                LOG.Error("Invalid INFO");
                                session.reject();
                                session.Dispose();
                                return 0;
                            }

                            // Send 200 OK
                            session.accept();
                            session.Dispose();

                            if (String.Equals(contentType, ContentType.DOUBANGO_DEVICE_INFO, StringComparison.InvariantCultureIgnoreCase))
                            {
                                if (bytes != null)
                                {
                                    InfoEventArgs eargs = new InfoEventArgs(sessionId, InfoEventTypes.INCOMING, e.getPhrase(), bytes);
                                    eargs
                                        .AddExtra(InfoEventArgs.EXTRA_CODE, e.getCode())
                                        .AddExtra(InfoEventArgs.EXTRA_REMOTE_PARTY_STRING, from)
                                        .AddExtra(InfoEventArgs.EXTRA_CONTENT_TYPE_STRING, contentType == null ? ContentType.UNKNOWN : contentType);
                                    EventHandlerTrigger.TriggerEvent<InfoEventArgs>(this.sipService.onInfoEvent, this.sipService, eargs);
                                }
                            }

                            break;
                        }
                }

                return 0;
            }

            /// <summary>
            /// Messaging events
            /// </summary>
            /// <param name="e"></param>
            /// <returns></returns>
            public override int OnMessagingEvent(MessagingEvent e)
            {
                return Guarded("OnMessagingEvent", () => OnMessagingEventCore(e));
            }

            private int OnMessagingEventCore(MessagingEvent e)
            {
                tsip_message_event_type_t type = e.getType();

                switch (type)
                {
                    case tsip_message_event_type_t.tsip_ao_message:
                        break;

                    case tsip_message_event_type_t.tsip_i_message:
                        {
                            SipMessage message = e.getSipMessage();
                            MessagingSession session = e.getSession();
                            uint sessionId;

                            if (session == null)
                            {
                                /* "Server-side-session" e.g. Initial MESSAGE sent by the remote party */
                                session = e.takeSessionOwnership();
                            }

                            if (session == null)
                            {
                                LOG.Error("Failed to take session ownership");
                            }

                            if (message == null)
                            {
                                LOG.Error("Invalid message");

                                session.reject();
                                session.Dispose();
                                return 0;
                            }

                            sessionId = session.getId();
                            String from = message.getSipHeaderValue("f");
					        String contentType = message.getSipHeaderValue("c");

                            // A retransmitted MESSAGE carries the same Call-ID and CSeq. It still
                            // has to be answered, but must not raise a second UI event.
                            String callId = message.getSipHeaderValue("call-id");
                            String cseq = message.getSipHeaderValue("cseq");
                            bool isDuplicate = !this.sipService.MarkIncomingMessageSeen(
                                String.IsNullOrEmpty(callId) && String.IsNullOrEmpty(cseq)
                                    ? null
                                    : String.Format("sip:{0}|{1}", callId, cseq));
                            if (isDuplicate)
                            {
                                LOG.Info(String.Format("Duplicate incoming MESSAGE (Call-ID={0}, CSeq={1}); will re-ACK but not re-notify", callId, cseq));
                            }
#if WINRT
#if WINDOWS_PHONE
                            byte[] bytes = Encoding.UTF8.GetBytes(message.getSipContent());
#else
                            uint contentLength = message.getSipContentLength();
                            IntPtr payloadPtr = Marshal.AllocHGlobal((int)contentLength);
                            contentLength = message.getSipContent(payloadPtr, contentLength);
                            byte[] bytes = new byte[contentLength];
                            Marshal.Copy(payloadPtr, bytes, 0, bytes.Length);
                            Marshal.FreeHGlobal(payloadPtr);
#endif
#else
                            byte[] bytes = message.getSipContent();
#endif
                            byte[] content = null;

                            if (bytes == null || bytes.Length == 0)
                            {
                                LOG.Error("Invalid MESSAGE");
                                session.reject();
                                session.Dispose();
                                return 0;
                            }

                            // Send 200 OK
                            session.accept();
                            session.Dispose();
                            /* ==== 3GPP SMSIP ==== */
                            if (String.Equals(contentType, ContentType.SMS_3GPP, StringComparison.InvariantCultureIgnoreCase))
                            {
                                /* ==== 3GPP SMSIP  === */
						        byte[] buffer = (bytes.Clone() as byte[]);
                                IntPtr ptr = Marshal.AllocHGlobal(buffer.Length);
                                Marshal.Copy(buffer, 0, ptr, buffer.Length);
                                SMSData smsData = SMSEncoder.decode(ptr, (uint)buffer.Length, false);
                                Marshal.FreeHGlobal(ptr);
                                
                                if (smsData != null){
                                    twrap_sms_type_t smsType = smsData.getType();
                                    if (smsType == twrap_sms_type_t.twrap_sms_type_rpdata){
                            	        /* === We have received a RP-DATA message === */
                                        long payLength = smsData.getPayloadLength();
                                        String SMSC = message.getSipHeaderValue("P-Asserted-Identity");
                                        String SMSCPhoneNumber;
                                        String origPhoneNumber = smsData.getOA();
                                        
                                        /* Destination address */
                                        if(origPhoneNumber != null){
                                	        from = UriUtils.GetValidSipUri(origPhoneNumber);
                                        }
                                        else if((origPhoneNumber = UriUtils.GetValidPhoneNumber(from)) == null){
                                	        LOG.Error("Invalid destination address");
                                	        return 0;
                                        }
                                        
                                        /* SMS Center
                                         * 3GPP TS 24.341 - 5.3.2.4	Sending a delivery report
                                         * The address of the IP-SM-GW is received in the P-Asserted-Identity header in the SIP MESSAGE
                                         * request including the delivered short message.
                                         * */
                                        // The SMSC in the settings is a full SIP URI, e.g.
                                        // sip:886932400821@ims.mnc001.mcc001.3gppnetwork.org
                                        String smscConfUri = this.sipService.configurationService.Get(
                                            Configuration.ConfFolder.RCS, Configuration.ConfEntry.SMSC, Configuration.DEFAULT_RCS_SMSC);

                                        // P-Asserted-Identity supplies the number for the RP address;
                                        // fall back to the configured value.
                                        if((SMSCPhoneNumber = UriUtils.GetValidPhoneNumber(SMSC)) == null){
                                	        if((SMSCPhoneNumber = UriUtils.GetValidPhoneNumber(smscConfUri)) == null){
                                		        LOG.Error("Invalid IP-SM-GW address");
                                		        return 0;
                                	        }
                                        }

                                        /* Request-URI for RP-ACK / RP-ERROR must never be a bare
                                         * tel: URI, which P-Asserted-Identity often is: the S-CSCF
                                         * answers 403 and the SMSC then retransmits forever.
                                         * Use the full SMSC SIP URI from the settings, or build one
                                         * from the number and the realm. */
                                        String smscRouteUri = UriUtils.GetValidSipUri(smscConfUri);
                                        if (String.IsNullOrEmpty(smscRouteUri) || smscRouteUri.StartsWith("tel:", StringComparison.InvariantCultureIgnoreCase))
                                        {
                                            smscRouteUri = UriUtils.GetValidSipUri(SMSCPhoneNumber);
                                        }
                                        LOG.Info(String.Format("SMS delivery report -> {0} (P-Asserted-Identity={1}, MSISDN={2})", smscRouteUri, SMSC, SMSCPhoneNumber));

                                        if (payLength > 0) {
                                            /* Send RP-ACK */
                                            RPMessage rpACK = SMSEncoder.encodeACK(smsData.getMR(), SMSCPhoneNumber, origPhoneNumber, false);
                                            if (rpACK != null){
                                                long ack_len = rpACK.getPayloadLength();
                                                if (ack_len > 0){
                                                    buffer = rpACK.getPayload();

                                                    MessagingSession m = new MessagingSession(this.sipService.SipStack.WrappedStack);
                                                    m.setToUri(smscRouteUri);
                                                    m.addHeader("Content-Type", ContentType.SMS_3GPP);
                                                    m.addHeader("Content-Transfer-Encoding", "binary");
                                                    m.addCaps("+g.3gpp.smsip");
                                                    m.send(buffer);
                                                    m.Dispose();
                                                }
                                                rpACK.Dispose();
                                            }

                                            /* Do not deduplicate on "OA + RP-MR": RP-MR is a uint8
                                             * per-user counter on the SMSC side that resets when the
                                             * user record is rebuilt, so unrelated messages reuse it
                                             * and good messages get swallowed. Call-ID + CSeq above
                                             * is the reliable basis. */

                                            /* Get ascii content */
                                            content = smsData.getPayload();
                                        }
                                        else{
                                            /* Send RP-ERROR */
                                            RPMessage rpError = SMSEncoder.encodeError(smsData.getMR(), SMSCPhoneNumber, origPhoneNumber, false);
                                            if (rpError != null){
                                                long err_len = rpError.getPayloadLength();
                                                if (err_len > 0){
                                                    buffer = rpError.getPayload();

                                                    MessagingSession m = new MessagingSession(this.sipService.SipStack.WrappedStack);
                                                    m.setToUri(smscRouteUri);
                                                    m.addHeader("Content-Type", ContentType.SMS_3GPP);
                                                    m.addHeader("Transfer-Encoding", "binary");
                                                    m.addCaps("+g.3gpp.smsip");
                                                    m.send(buffer);
                                                    m.Dispose();
                                                }
                                                rpError.Dispose();
                                            }
                                        }
                                    }
                                    else{
                            	        /* === We have received any non-RP-DATA message === */
                            	        if(smsType == twrap_sms_type_t.twrap_sms_type_ack){
                            		        /* Find message from the history (by MR) an update it's status */
                            		        LOG.Debug("RP-ACK");
                            	        }
                            	        else if(smsType == twrap_sms_type_t.twrap_sms_type_error){
                            		        /* Find message from the history (by MR) an update it's status */
                                            LOG.Debug("RP-ERROR");
                            	        }
                                    }
                                }
                            }
                            else
                            {
                                /* ==== text/plain or any other  === */
                                content = bytes;
                            }


                            /* Alert the user and add the message to the history
                             * (a retransmission was already answered above, so it is deliberately
                             * not announced a second time) */
                            if (content != null && !isDuplicate)
                            {
                                MessagingEventArgs eargs = new MessagingEventArgs(sessionId, MessagingEventTypes.INCOMING, e.getPhrase(), content);
                                eargs
                                    .AddExtra(MessagingEventArgs.EXTRA_CODE, e.getCode())
                                    .AddExtra(MessagingEventArgs.EXTRA_REMOTE_PARTY, from)
                                    .AddExtra(MessagingEventArgs.EXTRA_CONTENT_TYPE, contentType == null ? ContentType.UNKNOWN : contentType);
                                EventHandlerTrigger.TriggerEvent<MessagingEventArgs>(this.sipService.onMessagingEvent, this.sipService, eargs);
                            }
                            break;
                        }
                }

                return 0;
            }

            /// <summary>
            /// Subscription events
            /// </summary>
            /// <param name="e"></param>
            /// <returns></returns>
            // [removed: public override int OnSubscriptionEvent]

            /// <summary>
            /// Dialog events (Common to all)
            /// </summary>
            /// <param name="e"></param>
            /// <returns></returns>
            public override int OnDialogEvent(DialogEvent e)
            {
                return Guarded("OnDialogEvent", () => OnDialogEventCore(e));
            }

            private int OnDialogEventCore(DialogEvent e)
            {
                String phrase = e.getPhrase();
                short code = e.getCode();
                SipSession session = e.getBaseSession();
                SipMessage message = e.getSipMessage();
                if (session == null)
                {
                    LOG.Info(String.Format("OnDialogEvent ({0}) with Null session", phrase));
                    return 0;
                }

                uint sessionId = session.getId();
                MySipSession mySession = null;

                // NOTE: when there is no SIP response to read, this falls back to `code`,
                // which in the terminated branch is always tsip_event_code_dialog_terminated
                // (903) - a doubango event code, not a SIP code. That is why a call torn down
                // without a final response surfaces as "903" in the UI. Left as-is for now so
                // the marker stays visible while diagnosing; see the teardown log below.
                short sipCode = message != null && message.isResponse() ? message.getResponseCode() : code;

                LOG.Info(String.Format("OnDialogEvent ({0})", phrase));

                // Teardown diagnostics. A call that dies with no SIP response can only be
                // told apart afterwards by what doubango held at teardown: a remote BYE, a
                // transport error, or a local BYE fired from
                // c0000_Outgoing_2_Connected_X_i2xxINVITE because the 200 OK's remote offer
                // could not be processed. That last path never raises the 200 to this layer,
                // so its signature is: RINGING, then teardown carrying no SIP message.
                if (code == tinyWRAP.tsip_event_code_dialog_terminating
                    || code == tinyWRAP.tsip_event_code_dialog_terminated)
                {
                    String carried;
                    if (message == null)
                    {
                        carried = "no SIP message";
                    }
                    else if (message.isResponse())
                    {
                        carried = String.Format("response {0}", message.getResponseCode());
                    }
                    else
                    {
                        carried = String.Format("request {0}", message.getRequestType());
                    }
                    LOG.Info(String.Format(
                        "Dialog teardown: sessionId={0} eventCode={1} phrase='{2}' carried={3}",
                        sessionId, code, phrase, carried));
                }

                if (code == tinyWRAP.tsip_event_code_dialog_connecting)
                {
                    // Registration
                    if (this.sipService.mRegSession != null && this.sipService.mRegSession.Id == sessionId)
                    {
                        EventHandlerTrigger.TriggerEvent<RegistrationEventArgs>(this.sipService.onRegistrationEvent, this.sipService, 
                            new RegistrationEventArgs(RegistrationEventTypes.REGISTRATION_INPROGRESS, code, phrase));
                    }
                    // Audio/Video/MSRP
                    else if ((mySession = MyAVSession.GetSession(sessionId)) != null)
                    {
                        (mySession as MyInviteSession).State = MyInviteSession.InviteState.INPROGRESS;
                        InviteEventArgs eargs = new InviteEventArgs(sessionId, InviteEventTypes.INPROGRESS, phrase);
                        eargs.AddExtra(InviteEventArgs.EXTRA_SIP_CODE, sipCode);
                        eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, mySession);
                        EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                    } 

                    // Subscription

                    // Publication
                    
                }


                else if (code == tinyWRAP.tsip_event_code_dialog_connected)
                {
                    // Registration
                    if (this.sipService.mRegSession != null && this.sipService.mRegSession.Id == sessionId)
                    {
                        this.sipService.mRegSession.IsConnected = true;
                        // Update default identity (vs barred)
                        String _defaultIdentity = this.sipService.SipStack.WrappedStack.getPreferredIdentity();
                        if (!String.IsNullOrEmpty(_defaultIdentity))
                        {
                            this.sipService.defaultIdentity = _defaultIdentity;
                        }
                        // Do PostRegistrationOp() in new thread to avoid blocking callbacks
                        new Thread(new ThreadStart(delegate
                        {
                            this.sipService.DoPostRegistrationOp();
                        }))
                        .Start();
                        EventHandlerTrigger.TriggerEvent<RegistrationEventArgs>(this.sipService.onRegistrationEvent, this.sipService, 
                            new RegistrationEventArgs(RegistrationEventTypes.REGISTRATION_OK, code, phrase));
                    }

                    // Audio/Video/MSRP
                    else if ((mySession = MyAVSession.GetSession(sessionId)) != null)
                    {
                        (mySession as MyInviteSession).State = MyInviteSession.InviteState.INCALL;
                        mySession.IsConnected = true;
                        {
                            // Subscribers resolve the contact through EXTRA_SESSION; without it
                            // the event is silently dropped.
                            InviteEventArgs eargs = new InviteEventArgs(sessionId, InviteEventTypes.CONNECTED, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, mySession);
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                        }
                    }

                    // [removed: presence subscription lookup]

                    // Publication
        // [removed: XCAP / presence / subscription code]
                }


                else if (code == tinyWRAP.tsip_event_code_dialog_terminating)
                {
                    // Registration
                    if (this.sipService.mRegSession != null && this.sipService.mRegSession.Id == sessionId)
                    {
                        SipService.LOG.Info("OnDialogEvent (Unregistering)");
                        EventHandlerTrigger.TriggerEvent<RegistrationEventArgs>(this.sipService.onRegistrationEvent, this.sipService,
                            new RegistrationEventArgs(RegistrationEventTypes.UNREGISTRATION_INPROGRESS, code, phrase));
                    }

                    // Audio/Video/MSRP
                    else if ((mySession = MyAVSession.GetSession(sessionId)) != null)
                    {
                        (mySession as MyInviteSession).State = MyInviteSession.InviteState.TERMINATING;
                        {
                            InviteEventArgs eargs = new InviteEventArgs(sessionId, InviteEventTypes.TERMWAIT, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, mySession);
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                        }
                    }

                    // Subscription

                    // Publication
                }


                else if (code == tinyWRAP.tsip_event_code_dialog_terminated)
                {
                    // Registration
                    if (this.sipService.mRegSession != null && this.sipService.mRegSession.Id == sessionId)
                    {
                        SipService.LOG.Info("OnDialogEvent (Unregistered)");
                        this.sipService.mRegSession.IsConnected = false;
                        // To PostRegistration() in new thread
                        EventHandlerTrigger.TriggerEvent<RegistrationEventArgs>(this.sipService.onRegistrationEvent, this.sipService,
                            new RegistrationEventArgs(RegistrationEventTypes.UNREGISTRATION_OK, code, phrase));
                        /* Stop the stack (as we are already in the stack-thread, then do it in a new thread) */
                        new Thread(new ThreadStart(delegate
                        {
                            if (this.sipService.mSipStack.State == MySipStack.STACK_STATE.STARTED)
                            {
                                this.sipService.mSipStack.WrappedStack.stop();
                            }
                        })).Start();
                    }

                    // Audio/Video/MSRP
                    else if ((mySession = MyAVSession.GetSession(sessionId)) != null)
                    {
                        mySession.IsConnected = false;
                        (mySession as MyInviteSession).State = MyInviteSession.InviteState.TERMINATED;
                        InviteEventArgs eargs = new InviteEventArgs(sessionId, InviteEventTypes.DISCONNECTED, phrase);
                        eargs.AddExtra(InviteEventArgs.EXTRA_SIP_CODE, sipCode);
                        // Without this the hangup event cannot be matched to a contact and the
                        // call UI never closes.
                        eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, mySession);
                        EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                        if (mySession is MyAVSession)
                        {
                            MyAVSession.ReleaseSession((mySession as MyAVSession));
                        }
                        // [removed: MSRP session release branch]
                    }

                    // Subscription
        // [removed: XCAP / presence / subscription code]
                     
                    // Publication
        // [removed: XCAP / presence / subscription code]
                }

                return 0;
            }

            /// <summary>
            /// Stack events
            /// </summary>
            /// <param name="e"></param>
            /// <returns></returns>
            public override int OnStackEvent(StackEvent e)
            {
                return Guarded("OnStackEvent", () => OnStackEventCore(e));
            }

            private int OnStackEventCore(StackEvent e)
            {
                short code = e.getCode();
                String phrase = e.getPhrase();

                LOG.Info(String.Format("OnStackEvent ({0})", phrase));
                
                if (code == tinyWRAP.tsip_event_code_stack_started)
                {
                    this.sipService.SipStack.State = MySipStack.STACK_STATE.STARTED;

                    // Now that the stack is up we can set the codecs
#if WINRT
                    doubango_rt.BackEnd.rtSipStack.setCodecs((doubango_rt.BackEnd.rt_tdav_codec_id_t)this.sipService.Codecs);
#else
                    org.doubango.tinyWRAP.SipStack.setCodecs((tdav_codec_id_t)this.sipService.Codecs);
#endif

                    EventHandlerTrigger.TriggerEvent<StackEventArgs>(this.sipService.onStackEvent, this.sipService,
                        new StackEventArgs(StackEventTypes.START_OK, phrase));
                }
                else if (code == tinyWRAP.tsip_event_code_stack_starting)
                {
                    this.sipService.SipStack.State = MySipStack.STACK_STATE.STARTING;
                    EventHandlerTrigger.TriggerEvent<StackEventArgs>(this.sipService.onStackEvent, this.sipService,
                        new StackEventArgs(StackEventTypes.STARING, phrase));
                }
                else if (code == tinyWRAP.tsip_event_code_stack_failed_to_start)
                {
                    this.sipService.SipStack.State = MySipStack.STACK_STATE.STOPPED;
                    EventHandlerTrigger.TriggerEvent<StackEventArgs>(this.sipService.onStackEvent, this.sipService,
                        new StackEventArgs(StackEventTypes.START_NOK, phrase));
                }

                else if (code == tinyWRAP.tsip_event_code_stack_failed_to_stop)
                {
                    EventHandlerTrigger.TriggerEvent<StackEventArgs>(this.sipService.onStackEvent, this.sipService,
                        new StackEventArgs(StackEventTypes.STOP_NOK, phrase));
                }
                else if (code == tinyWRAP.tsip_event_code_stack_stopping)
                {
                    this.sipService.SipStack.State = MySipStack.STACK_STATE.STOPPING;
                    EventHandlerTrigger.TriggerEvent<StackEventArgs>(this.sipService.onStackEvent, this.sipService,
                        new StackEventArgs(StackEventTypes.STOPPING, phrase));
                }
                else if (code == tinyWRAP.tsip_event_code_stack_stopped)
                {
                    if (this.sipService.SipStack != null)
                    {
                        this.sipService.SipStack.State = MySipStack.STACK_STATE.STOPPED;
                    }

                    // Reset contents
        // [removed: XCAP / presence / subscription code]

                    EventHandlerTrigger.TriggerEvent<StackEventArgs>(this.sipService.onStackEvent, this.sipService,
                        new StackEventArgs(StackEventTypes.STOP_OK, phrase));
                }
                else if (code == tinyWRAP.tsip_event_code_stack_disconnected)
                {
                    EventHandlerTrigger.TriggerEvent<StackEventArgs>(this.sipService.onStackEvent, this.sipService,
                        new StackEventArgs(StackEventTypes.DISCONNECTED, phrase));
                }

                return 0;
            }

            /// <summary>
            /// Call (MSRP, Audio, Video, T.38, ...) events
            /// </summary>
            /// <param name="e"></param>
            /// <returns></returns>
            public override int OnInviteEvent(InviteEvent e)
            {
                return Guarded("OnInviteEvent", () => OnInviteEventCore(e));
            }

            private int OnInviteEventCore(InviteEvent e)
            {
                tsip_invite_event_type_t type = e.getType();
                short code = e.getCode();
                String phrase = e.getPhrase();
                InviteSession session = e.getSession();

                /* Every event below must carry EXTRA_SESSION. Subscribers match an event
                 * to a call through it, and one without it is silently dropped: the call
                 * state never moves and nothing reports an error. */
                switch (type)
                {
                    case tsip_invite_event_type_t.tsip_i_newcall:
                    case tsip_invite_event_type_t.tsip_i_ect_newcall:
                        {
                            if (session != null) /* As we are not the owner, then the session MUST be null */
                            {
                                LOG.Error("Invalid incoming session");
                                session.hangup(null); // To avoid another callback event
                                return -1;
                            }

                            SipMessage message = e.getSipMessage();
                            if (message == null)
                            {
                                LOG.Error("Invalid message");
                                return -1;
                            }
                            twrap_media_type_t sessionType = e.getMediaType();

                            switch (sessionType)
                            {
                                case twrap_media_type_t.twrap_media_msrp:
                                    {
                                        // MSRP is out of scope here; reject it rather than leave a
                                        // session nobody owns.
                                        LOG.Info("Incoming MSRP session rejected (not supported in this build)");
                                        if ((session = e.takeMsrpSessionOwnership()) != null)
                                        {
                                            session.hangup(null);
                                            (session as IDisposable).Dispose();
                                        }
                                        return 0;
                                    }

                                case twrap_media_type_t.twrap_media_audio:
                                case twrap_media_type_t.twrap_media_audiovideo:
                                case twrap_media_type_t.twrap_media_video:
                                case (twrap_media_type_t.twrap_media_audio | twrap_media_type_t.twrap_media_t140):
                                case (twrap_media_type_t.twrap_media_audio | twrap_media_type_t.twrap_media_video | twrap_media_type_t.twrap_media_t140):
                                case twrap_media_type_t.twrap_media_t140:
                                    {
                                        if ((session = e.takeCallSessionOwnership()) == null)
                                        {
                                            LOG.Error("Failed to take audio/video session ownership");
                                            return -1;
                                        }
                                        if (type == tsip_invite_event_type_t.tsip_i_newcall)
                                        {
                                            MyAVSession avSession = MyAVSession.TakeIncomingSession(this.sipService.SipStack, session as CallSession, sessionType, message);
                                            avSession.State = MyInviteSession.InviteState.INCOMING;

                                            InviteEventArgs eargs = new InviteEventArgs(avSession.Id, InviteEventTypes.INCOMING, phrase);
                                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, avSession);
                                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                                        }
                                        else
                                        {
                                            MyAVSession avSession = MyAVSession.TakeOutgoingTranferSession(this.sipService.SipStack, (session as CallSession), sessionType, message);
                                            InviteEventArgs eargs = new InviteEventArgs(avSession.Id, InviteEventTypes.REMOTE_TRANSFER_INPROGESS, phrase);
                                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, avSession);
                                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                                        }
                                        break;
                                    }

                                default:
                                    LOG.Error("Invalid media type");
                                    return 0;

                            }
                            break;
                        }

                    case tsip_invite_event_type_t.tsip_ao_request:
                        // Log every answer to our outgoing INVITE, not just 180. Whether a 200
                        // ever reaches this layer is what separates "the far end rejected us"
                        // from "we hung up on the far end's 200 OK": doubango sends BYE from
                        // c0000_Outgoing_2_Connected_X_i2xxINVITE before raising this event
                        // when tsip_dialog_invite_process_ro() fails on the answer's SDP.
                        LOG.Info(String.Format("Outgoing INVITE answered: code={0} phrase='{1}'", code, phrase));
                        if (code == 180 && session != null)
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.RINGING, phrase);
                            // Subscribers resolve the contact through this.
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                        }
                        break;

                    case tsip_invite_event_type_t.tsip_i_request:
                        {
                            SipMessage message = e.getSipMessage();
                            if (message != null)
                            {
                                if (message.getRequestType() == tsip_request_type_t.tsip_INFO)
                                {
                                    String from = message.getSipHeaderValue("f");
                                    String contentType = message.getSipHeaderValue("c");
                                    //byte[] bytes = message.getSipContent();
                                    //if (!String.IsNullOrEmpty(contentType) && String.Equals(contentType, ContentType.DOUBANGO_DEVICE_INFO, StringComparison.InvariantCultureIgnoreCase))
                                    //{
                                    //    if (bytes != null)
                                    //    {
                                   //         //InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.INFO, e.getPhrase());
                                    //       // eargs
                                   //        //     .AddExtra(InviteEventArgs.EXTRA_CONTENT, from)
                                    //       //     .AddExtra(InviteEventArgs.EXTRA_REMOTE_PARTY, from)
                                    //       //     .AddExtra(InviteEventArgs.EXTRA_CONTENT_TYPE, contentType == null ? ContentType.UNKNOWN : contentType);
                                   //        // EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                                   //     }
                                   // }
                                }
                            }
                            break;
                        }
                    case tsip_invite_event_type_t.tsip_o_ect_trying:
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.LOCAL_TRANSFER_TRYING, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            break;
                        }
                    case tsip_invite_event_type_t.tsip_o_ect_accepted:
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.LOCAL_TRANSFER_ACCEPTED, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            break;
                        }
                    case tsip_invite_event_type_t.tsip_o_ect_completed:
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.LOCAL_TRANSFER_COMPLETED, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            break;
                        }
                    case tsip_invite_event_type_t.tsip_o_ect_failed:
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.LOCAL_TRANSFER_FAILED, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            break;
                        }
                    case tsip_invite_event_type_t.tsip_o_ect_notify:
                    case tsip_invite_event_type_t.tsip_i_ect_notify:
                        {
                            InviteEventTypes eType = type == tsip_invite_event_type_t.tsip_o_ect_notify ? InviteEventTypes.LOCAL_TRANSFER_NOTIFY : InviteEventTypes.REMOTE_TRANSFER_NOTIFY;
                            InviteEventArgs args = new InviteEventArgs(session.getId(), eType, phrase);
                            args.AddExtra(InviteEventArgs.EXTRA_SIP_CODE, code);
                            args.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, args);
                            break;
                        }
                    case tsip_invite_event_type_t.tsip_i_ect_requested:
                        {
                            SipMessage message = e.getSipMessage();
                            if (message != null)
                            {
                                if (message.getRequestType() == tsip_request_type_t.tsip_REFER)
                                {
                                    String referToUri = message.getSipHeaderValue("refer-to");
                                    if (!String.IsNullOrEmpty(referToUri))
                                    {
                                        InviteEventArgs args = new InviteEventArgs(session.getId(), InviteEventTypes.REMOTE_TRANSFER_REQUESTED, phrase);
                                        args.AddExtra(InviteEventArgs.EXTRA_REFERTO_URI, referToUri);
                                        args.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                                        EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, args);
                                    }
                                }
                            }
                            
                            break;
                        }
                    case tsip_invite_event_type_t.tsip_i_ect_failed:
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.REMOTE_TRANSFER_FAILED, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            break;
                        }
                    case tsip_invite_event_type_t.tsip_i_ect_completed:
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.REMOTE_TRANSFER_COMPLETED, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            break;
                        }


                    case tsip_invite_event_type_t.tsip_m_early_media:
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.EARLY_MEDIA, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            break;
                        }

                    case tsip_invite_event_type_t.tsip_m_updating:
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.MEDIA_UPDATING, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            break;
                        }
                    case tsip_invite_event_type_t.tsip_m_updated:
                        {
                            if (MyAVSession.HandleMediaUpdate(session.getId(), e.getMediaType()))
                            {
                                InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.MEDIA_UPDATED, phrase);
                                eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                                EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            }
                            break;
                        }

                    case tsip_invite_event_type_t.tsip_m_local_hold_ok:
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.LOCAL_HOLD_OK, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            break;
                        }
                    case tsip_invite_event_type_t.tsip_m_local_hold_nok:
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.LOCAL_HOLD_NOK, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            break;
                        }
                    case tsip_invite_event_type_t.tsip_m_local_resume_ok:
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.LOCAL_RESUME_OK, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            break;
                        }
                    case tsip_invite_event_type_t.tsip_m_local_resume_nok:
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.LOCAL_RESUME_NOK, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            break;
                        }
                    case tsip_invite_event_type_t.tsip_m_remote_hold:
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.REMOTE_HOLD, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            break;
                        }
                    case tsip_invite_event_type_t.tsip_m_remote_resume:
                        {
                            InviteEventArgs eargs = new InviteEventArgs(session.getId(), InviteEventTypes.REMOTE_RESUME, phrase);
                            eargs.AddExtra(InviteEventArgs.EXTRA_SESSION, MyAVSession.GetSession(session.getId()));
                            EventHandlerTrigger.TriggerEvent<InviteEventArgs>(this.sipService.onInviteEvent, this.sipService, eargs);
                            break;
                        }
                }


                return 0;
            }

            /// <summary>
            /// Option events
            /// </summary>
            /// <param name="e"></param>
            /// <returns></returns>
            public override int OnOptionsEvent(OptionsEvent e)
            {
                return Guarded("OnOptionsEvent", () => OnOptionsEventCore(e));
            }

            private int OnOptionsEventCore(OptionsEvent e)
            {
                tsip_options_event_type_t type = e.getType();
                OptionsSession ptSession = e.getSession();

                switch (type)
                {
                    case tsip_options_event_type_t.tsip_i_options:
                        if (ptSession == null) // New session
                        {
                            if ((ptSession = e.takeSessionOwnership()) != null)
                            {
                                ActionConfig config =
#if WINDOWS_PHONE
 org.doubango.WindowsPhone.BackgroundProcessController.Instance.rtActionConfigNew();
#else
            new ActionConfig();
#endif
                                config.addHeader("Allow", "PRACK, INVITE, ACK, BYE, CANCEL, UPDATE, SUBSCRIBE, NOTIFY, REFER, MESSAGE, OPTIONS");
                                ptSession.accept(config);
                                ptSession.Dispose();
                                config.Dispose();
                            }
                        }
                        break;

                    case tsip_options_event_type_t.tsip_ao_options:
                        // The heartbeat's success path. Any response code counts as alive,
                        // 405 included. Nothing arrives on failure, so the watchdog in
                        // SipService.Heartbeat.cs is what detects that.
                        this.sipService.NotifyHeartbeatResponse(e.getCode(), e.getPhrase());
                        break;

                    default:
                        break;
                }
                return 0;
            }
        }


        internal class MySipDebugCallback : DDebugCallback
        {
            internal MySipDebugCallback()
                : base()
            {

            }

            /// <summary>
            /// Info level
            /// </summary>
            /// <param name="message"></param>
            /// <returns></returns>
            public override int OnDebugInfo(string message)
            {
                // Same native-thread boundary as MySipCallback: nothing may escape.
                try { SipService.LOG.Info(message); } catch { }
                return 0;
            }

            /// <summary>
            /// Warn level
            /// </summary>
            /// <param name="message"></param>
            /// <returns></returns>
            public override int OnDebugWarn(string message)
            {
                // Same native-thread boundary as MySipCallback: nothing may escape.
                try { SipService.LOG.Warn(message); } catch { }
                return 0;
            }

            /// <summary>
            /// Error level
            /// </summary>
            /// <param name="message"></param>
            /// <returns></returns>
            public override int OnDebugError(string message)
            {
                // Same native-thread boundary as MySipCallback: nothing may escape.
                try { SipService.LOG.Error(message); } catch { }
                return 0;
            }

            /// <summary>
            /// Fatal level
            /// </summary>
            /// <param name="message"></param>
            /// <returns></returns>
            public override int OnDebugFatal(string message)
            {
                // Same native-thread boundary as MySipCallback: nothing may escape.
                try { SipService.LOG.Fatal(message); } catch { }
                return 0;
            }
        }
    }
}

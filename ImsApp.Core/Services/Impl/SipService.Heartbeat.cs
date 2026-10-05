using System;
using System.Threading;
using ImsApp.Core.Model;
using ImsApp.Core.Sip;
using ImsApp.Core.Sip.Events;
using ImsApp.Core.Events;

#if WINRT
using OptionsSession = doubango_rt.BackEnd.rtOptionsSession;
#else
using org.doubango.tinyWRAP;
#endif

namespace ImsApp.Core.Services.Impl
{
    /// <summary>
    /// Heartbeat: periodic SIP OPTIONS after registration, to confirm the IMS
    /// service is still there.
    ///
    /// doubango reports responses but never their absence (the transportError
    /// handler in tsip_dialog_options.c is empty), so the watchdog here is the only
    /// thing that detects failure.
    ///
    /// 5s watchdog: well under SIP's Timer F of 32s, which is how long doubango
    /// waits before giving up silently.
    ///
    /// NotifyHeartbeatResponse() runs on doubango's single event thread and must
    /// stay short, or it delays every INVITE and BYE queued behind it.
    /// </summary>
    public partial class SipService
    {
        /// <summary>Interval between two pings.</summary>
        private const int HEARTBEAT_INTERVAL_MS = 30 * 1000;

        /// <summary>How long to wait for a response before counting the ping as failed.</summary>
        private const int HEARTBEAT_TIMEOUT_MS = 5 * 1000;

        /// <summary>Consecutive failures needed to declare the link down; one timeout is most likely a lost packet.</summary>
        private const int HEARTBEAT_MAX_FAILURES = 3;

        private readonly object mHeartbeatLock = new object();
        private Timer mHeartbeatTimer;      // fires each ping
        private Timer mHeartbeatWatchdog;   // response deadline for one ping

        /// <summary>Ping sequence number, used to ignore responses that arrive after the watchdog already failed them.</summary>
        private long mHeartbeatSeq;

        /// <summary>Sequence number currently awaiting a response; 0 means no ping is in flight.</summary>
        private long mHeartbeatPending;

        private int mHeartbeatFailures;
        private bool mServerReachable = true;
        private bool mHeartbeatRunning;

        /// <summary>Heartbeat verdict. Always reachable before registration, so the UI does not open showing a dead link.</summary>
        public bool IsServerReachable
        {
            get { lock (mHeartbeatLock) { return mServerReachable; } }
        }

        public event EventHandler<HeartbeatEventArgs> onHeartbeatEvent;

        #region Start / stop

        /// <summary>Started once registration succeeds. Safe to call more than once.</summary>
        internal void StartHeartbeat()
        {
            lock (mHeartbeatLock)
            {
                if (mHeartbeatRunning) return;
                mHeartbeatRunning = true;

                mHeartbeatFailures = 0;
                mServerReachable = true;
                mHeartbeatPending = 0;

                // Wait one interval before the first ping; the server is obviously alive
                // right now.
                mHeartbeatTimer = new Timer(OnHeartbeatTick, null,
                                            HEARTBEAT_INTERVAL_MS, HEARTBEAT_INTERVAL_MS);
            }
            LOG.Info(String.Format("Heartbeat started (interval={0}ms, timeout={1}ms, maxFailures={2})",
                                   HEARTBEAT_INTERVAL_MS, HEARTBEAT_TIMEOUT_MS, HEARTBEAT_MAX_FAILURES));
        }

        /// <summary>Stopped on unregistration, registration failure or stack disconnect. Safe to call more than once.</summary>
        internal void StopHeartbeat()
        {
            bool wasRunning;
            lock (mHeartbeatLock)
            {
                wasRunning = mHeartbeatRunning;
                mHeartbeatRunning = false;
                mHeartbeatPending = 0;
                mHeartbeatFailures = 0;

                // Report reachable once stopped: not measuring is not the same as down.
                mServerReachable = true;

                DisposeTimer(ref mHeartbeatTimer);
                DisposeTimer(ref mHeartbeatWatchdog);
            }
            if (wasRunning) LOG.Info("Heartbeat stopped");
        }

        private static void DisposeTimer(ref Timer timer)
        {
            if (timer == null) return;
            try { timer.Dispose(); } catch { /* a failed teardown does not affect anything else */ }
            timer = null;
        }

        #endregion

        #region Sending

        private void OnHeartbeatTick(object state)
        {
            long seq;

            lock (mHeartbeatLock)
            {
                if (!mHeartbeatRunning) return;

                // Guards against an interval shorter than the timeout; normally the
                // watchdog has already ended the previous ping.
                if (mHeartbeatPending != 0)
                {
                    LOG.Debug("Heartbeat: previous ping still pending, skipping this tick");
                    return;
                }

                seq = ++mHeartbeatSeq;
                mHeartbeatPending = seq;
            }

            if (!SendOptionsPing())
            {
                // Nothing was sent, so there is nothing for the watchdog to wait for.
                // The reason string reaches the status bar, hence Chinese.
                HandleHeartbeatFailure(seq, "無法送出 OPTIONS");
                return;
            }

            lock (mHeartbeatLock)
            {
                if (!mHeartbeatRunning || mHeartbeatPending != seq) return;
                DisposeTimer(ref mHeartbeatWatchdog);
                mHeartbeatWatchdog = new Timer(OnHeartbeatWatchdog, seq,
                                               HEARTBEAT_TIMEOUT_MS, Timeout.Infinite);
            }
        }

        /// <summary>
        /// Send one OPTIONS to the realm, not to the P-CSCF address: pinging the
        /// P-CSCF would keep reporting healthy with a dead S-CSCF.
        /// </summary>
        private bool SendOptionsPing()
        {
            OptionsSession session = null;
            try
            {
                var stack = this.SipStack;
                if (stack == null || stack.State != MySipStack.STACK_STATE.STARTED)
                {
                    LOG.Debug("Heartbeat: stack not started, skipping ping");
                    return false;
                }

                String realm = this.configurationService.Get(
                    Configuration.ConfFolder.NETWORK, Configuration.ConfEntry.REALM,
                    Configuration.DEFAULT_NETWORK_REALM);

                if (String.IsNullOrEmpty(realm)) return false;
                if (!realm.StartsWith("sip:", StringComparison.InvariantCultureIgnoreCase) &&
                    !realm.StartsWith("sips:", StringComparison.InvariantCultureIgnoreCase))
                {
                    realm = "sip:" + realm;
                }

                session = new OptionsSession(stack.WrappedStack);
                session.setToUri(realm);

                bool ok = session.send();
                if (!ok) LOG.Warn(String.Format("Heartbeat: failed to send OPTIONS to {0}", realm));
                return ok;
            }
            catch (Exception ex)
            {
                LOG.Error("Heartbeat: exception while sending OPTIONS", ex);
                return false;
            }
            finally
            {
                // The response arrives through the stack's event callback, so this object
                // is not needed afterwards. Leaving it undisposed leaks one per ping.
                if (session != null)
                {
                    try { session.Dispose(); } catch { /* a failed teardown does not affect anything else */ }
                }
            }
        }

        #endregion

        #region Responses and timeouts

        /// <summary>
        /// A response to our OPTIONS arrived. Runs on doubango's event thread, so it
        /// has to stay short.
        ///
        /// Any response counts as alive, 405 Method Not Allowed included: answering at
        /// all proves the request reached the far end and was processed.
        /// </summary>
        internal void NotifyHeartbeatResponse(short code, String phrase)
        {
            long seq;
            lock (mHeartbeatLock)
            {
                if (!mHeartbeatRunning) return;

                seq = mHeartbeatPending;
                if (seq == 0) return;   // nothing pending, so this is almost certainly a late response

                mHeartbeatPending = 0;
                DisposeTimer(ref mHeartbeatWatchdog);
            }

            bool recovered;
            lock (mHeartbeatLock)
            {
                mHeartbeatFailures = 0;
                recovered = !mServerReachable;
                mServerReachable = true;
            }

            if (recovered) LOG.Info(String.Format("Heartbeat: server reachable again ({0} {1})", code, phrase));
            else LOG.Debug(String.Format("Heartbeat: {0} {1}", code, phrase));

            EventHandlerTrigger.TriggerEvent<HeartbeatEventArgs>(
                this.onHeartbeatEvent, this,
                new HeartbeatEventArgs(true, 0, String.Format("{0} {1}", code, phrase)));
        }

        private void OnHeartbeatWatchdog(object state)
        {
            if (!(state is long)) return;
            // The reason string ends up in the status bar, hence Chinese.
            HandleHeartbeatFailure((long)state, "無回應");
        }

        private void HandleHeartbeatFailure(long seq, String reason)
        {
            int failures;
            bool reachable;
            bool justLost;

            lock (mHeartbeatLock)
            {
                if (!mHeartbeatRunning) return;

                // Sequence mismatch: already answered, so this watchdog is stale.
                if (mHeartbeatPending != seq) return;
                mHeartbeatPending = 0;

                failures = ++mHeartbeatFailures;
                justLost = mServerReachable && failures >= HEARTBEAT_MAX_FAILURES;
                if (justLost) mServerReachable = false;
                reachable = mServerReachable;
            }

            // Shown in the status bar, so this one stays in Chinese.
            String detail = String.Format("{0}（連續 {1} 次）", reason, failures);

            if (justLost) LOG.Error(String.Format("Heartbeat: server unreachable after {0} consecutive failures", failures));
            else LOG.Warn(String.Format("Heartbeat: {0}", detail));

            EventHandlerTrigger.TriggerEvent<HeartbeatEventArgs>(
                this.onHeartbeatEvent, this,
                new HeartbeatEventArgs(reachable, failures, detail));

            if (justLost)
            {
                // Staying on "registered" would leave dialling and SMS failing in ways
                // that are hard to interpret, so unregister and hand the button back.
                //
                // Stop the heartbeat first: UnRegister() goes through stack.stop(), which
                // will time out against a silent far end, and a running heartbeat would
                // only pile on more failures meanwhile. Calling it twice is safe.
                StopHeartbeat();

                LOG.Info("Heartbeat: unregistering because the server stopped responding");
                try
                {
                    UnRegister();
                }
                catch (Exception ex)
                {
                    LOG.Error("Heartbeat: failed to unregister after connectivity loss", ex);
                }
            }
        }

        #endregion
    }
}

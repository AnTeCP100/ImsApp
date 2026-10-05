using System;
using ImsApp.Core.Events;

namespace ImsApp.Core.Sip.Events
{
    /// <summary>
    /// Result of one heartbeat, i.e. one periodic SIP OPTIONS.
    /// </summary>
    public class HeartbeatEventArgs : MyEventArgs
    {
        public HeartbeatEventArgs(bool reachable, int consecutiveFailures, String detail)
            : base()
        {
            this.Reachable = reachable;
            this.ConsecutiveFailures = consecutiveFailures;
            this.Detail = detail;
        }

        /// <summary>Whether the server is currently considered reachable.</summary>
        public bool Reachable { get; private set; }

        /// <summary>Consecutive failures so far. Any response at all resets it to zero.</summary>
        public int ConsecutiveFailures { get; private set; }

        /// <summary>Text for the status bar, e.g. "200 OK". User facing, hence Chinese.</summary>
        public String Detail { get; private set; }
    }
}

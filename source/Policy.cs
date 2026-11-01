using System;
using System.Collections.Generic;

namespace WindscribeWatchdog
{
    public enum Tunnel { Unknown, Disconnected, Connecting, Disconnecting, TestPending, Connected, Interference }
    public enum Operation { None, StartApp, Connect }
    public sealed class Snapshot
    {
        public bool AppRunning, ServiceRunning, Valid, LoggedIn, Internet, ActionRequired;
        public string City = ""; // Location only, kept in memory. No IP/status output is persisted.
        public Tunnel Tunnel = Tunnel.Unknown;
    }
    public sealed class Decision
    {
        public Operation Operation;
        public string Status;
        public bool Notify;
        public Decision(string status, Operation op, bool notify) { Status = status; Operation = op; Notify = notify; }
    }
    // Pure policy. All calls run on the tray's UI thread; time is monotonic seconds.
    public sealed class Policy
    {
        readonly Queue<double> actions = new Queue<double>();
        double nextAction, cooldownUntil, unhealthySince = -1, stableSince = -1, lastNotice = -3600;
        int failures;
        bool wasOffline, requested;
        public double PausedUntil { get; private set; }
        public int ConnectAttempts { get; private set; }
        public void Pause(double now, int minutes) { PausedUntil = now + minutes * 60; }
        public void RestorePause(double now, double seconds) { PausedUntil = now + Math.Max(0, Math.Min(3600, seconds)); }
        public void Resume(double now) { PausedUntil = 0; nextAction = now; }
        public void Request(double now) { Resume(now); actions.Clear(); failures = 0; cooldownUntil = 0; ConnectAttempts = 0; requested = true; }
        public void Unissued(double now, bool explicitReconnect) { nextAction = now + 10; requested = explicitReconnect; }
        bool Notice(double now) { if (now - lastNotice < 3600) return false; lastNotice = now; return true; }
        public Decision Evaluate(Snapshot s, double now)
        {
            if (now < PausedUntil) return new Decision("Paused", Operation.None, false);
            if (s.Valid && s.Tunnel == Tunnel.Connected && s.LoggedIn)
            {
                if (requested) { requested = false; return new Decision("Reconnecting at your request", Operation.Connect, false); }
                unhealthySince = -1;
                if (stableSince < 0) stableSince = now;
                if (now - stableSince >= 30) { failures = 0; ConnectAttempts = 0; nextAction = now; }
                wasOffline = false;
                return new Decision("Tunnel connected (client tested)", Operation.None, false);
            }
            stableSince = -1;
            if (unhealthySince < 0) unhealthySince = now;
            bool persistent = now - unhealthySince >= 300;
            if (!s.ServiceRunning) return new Decision("Windscribe service needs attention", Operation.None, Notice(now));
            if (s.AppRunning && (!s.Valid || !s.LoggedIn || s.ActionRequired))
            {
                string status = !s.Valid ? "Status unavailable or unsupported" : !s.LoggedIn ? "Login required in Windscribe" : "Account or location needs attention";
                return new Decision(status, Operation.None, (s.Valid || persistent) && Notice(now));
            }
            if (s.AppRunning && (s.Tunnel == Tunnel.Connecting || s.Tunnel == Tunnel.Disconnecting || s.Tunnel == Tunnel.TestPending || s.Tunnel == Tunnel.Interference))
            {
                requested = false; // An explicit request still must not interrupt an active attempt.
                return new Decision(s.Tunnel == Tunnel.Interference ? "Tunnel reports network interference" : "Windscribe connection in progress", Operation.None, persistent && Notice(now));
            }
            if (s.AppRunning && !s.Internet)
            {
                wasOffline = true;
                return new Decision("Waiting for network", Operation.None, persistent && Notice(now));
            }
            if (wasOffline) { nextAction = now; wasOffline = false; }
            if (now < cooldownUntil)
                return new Decision("Retry budget exhausted; cooling down", Operation.None, persistent && Notice(now));
            if (cooldownUntil > 0) { cooldownUntil = 0; actions.Clear(); failures = 0; ConnectAttempts = 0; }
            while (actions.Count > 0 && now - actions.Peek() >= 900) actions.Dequeue();
            if (actions.Count >= 6)
                return new Decision("Retry budget exhausted; cooling down", Operation.None, persistent && Notice(now));
            if (now < nextAction) return new Decision("Waiting before retry", Operation.None, persistent && Notice(now));
            requested = false;
            return new Decision(s.AppRunning ? "Requesting last-location connection" : "Starting Windscribe", s.AppRunning ? Operation.Connect : Operation.StartApp, persistent && Notice(now));
        }
        // Charge every issued action, even a failed launch, against the same rolling budget.
        public void Issued(double now, Operation op)
        {
            actions.Enqueue(now);
            if (actions.Count >= 6) cooldownUntil = now + 900;
            if (op == Operation.Connect) ConnectAttempts = Math.Min(6, ConnectAttempts + 1);
            failures = Math.Min(6, failures + 1);
            double backoff = Math.Min(300, 10 * Math.Pow(2, failures - 1));
            nextAction = now + Math.Max(op == Operation.Connect ? 90 : 30, backoff);
        }
    }
}

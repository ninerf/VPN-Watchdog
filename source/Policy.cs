using System;
using System.Collections.Generic;

namespace VpnWatchdog
{
    // Pure policy. All calls run on the coordinator/UI thread; time is monotonic seconds.
    public sealed class Policy
    {
        readonly Queue<double> actions = new Queue<double>();
        double nextAction, cooldownUntil, unhealthySince = -1, stableSince = -1, lastNotice = -3600;
        double unprotectedSince = -1;
        double lastNodeSampleAt = -1;
        int failures;
        bool wasOffline, requested;

        public double PausedUntil { get; private set; }
        public int ConnectAttempts { get; private set; }
        public int HiddifyGuiStartAttempts { get; private set; }
        public int ConsecutiveNodeFails { get; private set; }
        public int ConsecutiveSubFails { get; private set; }
        public string PinnedNode { get; private set; }
        public double PinnedSince { get; private set; }
        public double NodeEwmaMs { get; private set; }
        public double ActiveSubSince { get; private set; }
        public double LastBackendSwitchAt { get; private set; }

        public Policy()
        {
            PinnedNode = "";
            LastBackendSwitchAt = -10000;
        }

        public void Pause(double now, int minutes) { PausedUntil = now + minutes * 60; }
        public void RestorePause(double now, double seconds) { PausedUntil = now + Math.Max(0, Math.Min(3600, seconds)); }
        public void Resume(double now) { PausedUntil = 0; nextAction = now; }

        public void Request(double now)
        {
            Resume(now);
            actions.Clear();
            failures = 0;
            cooldownUntil = 0;
            ConnectAttempts = 0;
            HiddifyGuiStartAttempts = 0;
            ConsecutiveNodeFails = 0;
            ConsecutiveSubFails = 0;
            requested = true;
        }

        public void Unissued(double now, bool explicitReconnect, int deferSeconds = 10)
        {
            nextAction = now + Math.Max(1, deferSeconds);
            requested = explicitReconnect;
        }

        public void MarkBackendSwitched(double now)
        {
            LastBackendSwitchAt = now;
            actions.Clear();
            failures = 0;
            cooldownUntil = 0;
            ConnectAttempts = 0;
            HiddifyGuiStartAttempts = 0;
            ConsecutiveNodeFails = 0;
            ConsecutiveSubFails = 0;
            unhealthySince = -1;
            stableSince = -1;
            nextAction = now;
        }

        bool Notice(double now)
        {
            if (now - lastNotice < 3600) return false;
            lastNotice = now;
            return true;
        }

        public static bool ShouldSwitchHealthyNode(double currentEwmaMs, int candidateDelayMs, double pinnedSince, double now, WatchdogConfig cfg)
        {
            if (cfg == null) return false;
            if (candidateDelayMs <= 0 || candidateDelayMs > cfg.MaxHealthyDelayMs) return false;
            if (now - pinnedSince < cfg.MinNodeDwellSec) return false;
            if (currentEwmaMs <= 1500.0) return false;
            double delta = currentEwmaMs - candidateDelayMs;
            if (delta < cfg.BetterNodeMinDeltaMs) return false;
            double pct = (delta / currentEwmaMs) * 100.0;
            return pct >= cfg.BetterNodeMinImprovementPct;
        }

        bool CanFailover(double now, WatchdogConfig cfg, bool secondaryInstalled)
        {
            if (cfg == null || cfg.ActiveVpn != VpnSelection.Auto || !cfg.FailoverEnabled || !secondaryInstalled) return false;
            return (now - LastBackendSwitchAt) >= cfg.MinSubDwellSec;
        }

        public Decision Evaluate(Snapshot s, double now)
        {
            return Evaluate(s, now, new WatchdogConfig(), false);
        }

        public Decision Evaluate(Snapshot s, double now, WatchdogConfig cfg, bool secondaryInstalled = false)
        {
            if (cfg == null) cfg = new WatchdogConfig();
            if (now < PausedUntil) return new Decision("Paused", Operation.None, false);

            if (s.Backend == VpnBackendKind.Hiddify)
                return EvaluateHiddify(s, now, cfg, secondaryInstalled);
            return EvaluateWindscribe(s, now, cfg, secondaryInstalled);
        }

        Decision EvaluateWindscribe(Snapshot s, double now, WatchdogConfig cfg, bool secondaryInstalled)
        {
            if (s.Valid && s.Tunnel == Tunnel.Connected && s.LoggedIn)
            {
                if (requested)
                {
                    requested = false;
                    return new Decision("Reconnecting at your request", Operation.WindscribeConnect, false);
                }
                unhealthySince = -1;
                if (stableSince < 0) stableSince = now;
                if (now - stableSince >= 30)
                {
                    failures = 0;
                    ConnectAttempts = 0;
                    actions.Clear();
                    cooldownUntil = 0;
                    nextAction = now;
                }
                wasOffline = false;
                return new Decision("Tunnel connected (client tested)", Operation.None, false);
            }

            stableSince = -1;
            if (unhealthySince < 0) unhealthySince = now;
            bool persistent = now - unhealthySince >= 300;

            if (!s.Installed)
            {
                if (CanFailover(now, cfg, secondaryInstalled))
                    return new Decision("Windscribe not installed; switching to Hiddify", Operation.FailoverBackend, Notice(now), VpnBackendKind.Hiddify);
                return new Decision("Windscribe is not installed", Operation.None, Notice(now));
            }

            if (!s.ServiceRunning)
            {
                if (CanFailover(now, cfg, secondaryInstalled))
                    return new Decision("Windscribe service down; switching to Hiddify", Operation.FailoverBackend, Notice(now), VpnBackendKind.Hiddify);
                return new Decision("Windscribe service needs attention", Operation.None, Notice(now));
            }

            if (s.AppRunning && s.Probe == ProbeOutcome.CliBusy)
            {
                nextAction = Math.Max(nextAction, now + 5);
                return new Decision("Windscribe CLI busy; deferring", Operation.None, persistent && Notice(now));
            }

            if (s.AppRunning && s.Probe == ProbeOutcome.TransientError)
            {
                if (now < nextAction) return new Decision("Waiting before retry", Operation.None, persistent && Notice(now));
                return new Decision("Windscribe status temporarily unavailable", Operation.None, persistent && Notice(now));
            }

            if (s.AppRunning && s.Valid && s.Login == LoginState.LoggingIn)
            {
                return new Decision("Windscribe signing in", Operation.None, persistent && Notice(now));
            }

            if (s.AppRunning && (!s.Valid || !s.LoggedIn || s.ActionRequired))
            {
                string status = !s.Valid
                    ? "Status unavailable or unsupported"
                    : !s.LoggedIn ? "Login required in Windscribe" : "Account or location needs attention";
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
            {
                if (CanFailover(now, cfg, secondaryInstalled))
                    return new Decision("Windscribe cooling down; switching to Hiddify", Operation.FailoverBackend, Notice(now), VpnBackendKind.Hiddify);
                return new Decision("Retry budget exhausted; cooling down", Operation.None, persistent && Notice(now));
            }
            if (cooldownUntil > 0) { cooldownUntil = 0; actions.Clear(); failures = 0; ConnectAttempts = 0; }

            while (actions.Count > 0 && now - actions.Peek() >= 900) actions.Dequeue();
            if (actions.Count >= 6)
            {
                if (CanFailover(now, cfg, secondaryInstalled))
                    return new Decision("Windscribe budget exhausted; switching to Hiddify", Operation.FailoverBackend, Notice(now), VpnBackendKind.Hiddify);
                return new Decision("Retry budget exhausted; cooling down", Operation.None, persistent && Notice(now));
            }

            if (now < nextAction) return new Decision("Waiting before retry", Operation.None, persistent && Notice(now));
            requested = false;
            return new Decision(
                s.AppRunning ? "Requesting last-location connection" : "Starting Windscribe",
                s.AppRunning ? Operation.WindscribeConnect : Operation.WindscribeStartApp,
                persistent && Notice(now));
        }

        Decision EvaluateHiddify(Snapshot s, double now, WatchdogConfig cfg, bool secondaryInstalled)
        {
            if (!s.Installed)
            {
                if (CanFailover(now, cfg, secondaryInstalled))
                    return new Decision("Hiddify not installed; switching to Windscribe", Operation.FailoverBackend, Notice(now), VpnBackendKind.Windscribe);
                return new Decision("Hiddify is not installed", Operation.None, Notice(now));
            }

            if (s.Valid && s.Tunnel == Tunnel.Connected && s.ProxyWired && s.ActiveDelayMs > 0)
            {
                if (requested)
                {
                    requested = false;
                    return new Decision("Reconnecting Hiddify at your request", Operation.HiddifySwitchNode, false);
                }

                unhealthySince = -1;
                if (stableSince < 0) stableSince = now;
                if (now - stableSince >= 30)
                {
                    failures = 0;
                    ConnectAttempts = 0;
                    HiddifyGuiStartAttempts = 0;
                    ConsecutiveNodeFails = 0;
                    ConsecutiveSubFails = 0;
                    actions.Clear();
                    cooldownUntil = 0;
                    nextAction = now;
                }
                wasOffline = false;

                if (s.RotatingGroupActive && cfg.PinSingleNode && now >= nextAction)
                {
                    return new Decision("Pinning single Hiddify node", Operation.HiddifyPinNode, false);
                }

                if (!string.IsNullOrEmpty(s.PinnedNode) && !string.Equals(PinnedNode, s.PinnedNode, StringComparison.Ordinal))
                {
                    PinnedNode = s.PinnedNode;
                    PinnedSince = now;
                    NodeEwmaMs = s.ActiveDelayMs;
                }
                else if (NodeEwmaMs <= 0)
                {
                    NodeEwmaMs = s.ActiveDelayMs;
                }
                else
                {
                    NodeEwmaMs = 0.7 * NodeEwmaMs + 0.3 * s.ActiveDelayMs;
                }

                return new Decision("Hiddify connected (proxy verified)", Operation.None, false);
            }

            stableSince = -1;
            if (unhealthySince < 0) unhealthySince = now;
            bool persistent = now - unhealthySince >= 300;

            if (!s.Internet)
            {
                wasOffline = true;
                return new Decision("Waiting for network", Operation.None, persistent && Notice(now));
            }

            if (wasOffline) { nextAction = now; wasOffline = false; }

            if (s.Tunnel == Tunnel.Connecting)
            {
                requested = false;
                return new Decision("Hiddify connection in progress", Operation.None, persistent && Notice(now));
            }

            if (now < cooldownUntil)
            {
                if (CanFailover(now, cfg, secondaryInstalled))
                    return new Decision("Hiddify cooling down; switching to Windscribe", Operation.FailoverBackend, Notice(now), VpnBackendKind.Windscribe);
                return new Decision("Retry budget exhausted; cooling down", Operation.None, persistent && Notice(now));
            }
            if (cooldownUntil > 0) { cooldownUntil = 0; actions.Clear(); failures = 0; ConnectAttempts = 0; ConsecutiveNodeFails = 0; ConsecutiveSubFails = 0; }

            while (actions.Count > 0 && now - actions.Peek() >= 900) actions.Dequeue();
            if (actions.Count >= 6)
            {
                if (CanFailover(now, cfg, secondaryInstalled))
                    return new Decision("Hiddify budget exhausted; switching to Windscribe", Operation.FailoverBackend, Notice(now), VpnBackendKind.Windscribe);
                return new Decision("Retry budget exhausted; cooling down", Operation.None, persistent && Notice(now));
            }

            if (now < nextAction) return new Decision("Waiting before retry", Operation.None, persistent && Notice(now));
            requested = false;

            if (!s.ServiceRunning)
            {
                if (cfg.HiddifyControl == HiddifyControlMode.Managed)
                    return new Decision("Starting managed Hiddify core", Operation.HiddifySwitchSub, persistent && Notice(now));
                if (!s.AppRunning && HiddifyGuiStartAttempts == 0)
                    return new Decision("Starting Hiddify", Operation.HiddifyStartApp, persistent && Notice(now));
                if (cfg.HiddifyControl == HiddifyControlMode.Auto)
                    return new Decision("Starting managed Hiddify core", Operation.HiddifySwitchSub, persistent && Notice(now));
                return new Decision("Hiddify engine not running", Operation.HiddifyStartApp, persistent && Notice(now));
            }

            if (lastNodeSampleAt < 0 || now > lastNodeSampleAt)
            {
                lastNodeSampleAt = now;
                ConsecutiveNodeFails++;
            }

            if (!s.ProxyWired || s.Tunnel == Tunnel.Disconnected)
            {
                if (cfg.HiddifyControl == HiddifyControlMode.Gui)
                {
                    if (!s.AppRunning && HiddifyGuiStartAttempts == 0)
                        return new Decision("Starting Hiddify", Operation.HiddifyStartApp, persistent && Notice(now));
                    return new Decision("Hiddify GUI disconnected", Operation.None, persistent && Notice(now));
                }
                int needed = s.AppRunning ? cfg.DisconnectConfirmChecks : 2;
                if (ConsecutiveNodeFails < needed)
                {
                    nextAction = now + cfg.ConfirmDelaySec;
                    return new Decision("Confirming Hiddify disconnected", Operation.None, persistent && Notice(now));
                }
                return new Decision("Starting managed Hiddify core", Operation.HiddifySwitchSub, persistent && Notice(now));
            }

            if (ConsecutiveNodeFails < cfg.NodeFailThreshold)
            {
                nextAction = now + cfg.ConfirmDelaySec;
                return new Decision("Confirming Hiddify node health", Operation.None, persistent && Notice(now));
            }

            if (ConsecutiveSubFails >= cfg.SubFailThreshold)
                return new Decision("Switching to best Hiddify subscription/settings", Operation.HiddifySwitchSub, persistent && Notice(now));

            return new Decision("Switching to best healthy Hiddify node", Operation.HiddifySwitchNode, persistent && Notice(now));
        }

        // Charge every issued action against the rolling budget.
        public void Issued(double now, Operation op)
        {
            if (op == Operation.None) return;
            actions.Enqueue(now);
            if (actions.Count >= 6) cooldownUntil = now + 900;

            if (op == Operation.WindscribeConnect) ConnectAttempts = Math.Min(6, ConnectAttempts + 1);
            if (op == Operation.HiddifyStartApp) HiddifyGuiStartAttempts = Math.Min(6, HiddifyGuiStartAttempts + 1);
            if (op == Operation.HiddifySwitchNode)
            {
                ConsecutiveNodeFails = 0;
                ConsecutiveSubFails++;
            }
            if (op == Operation.HiddifySwitchSub)
            {
                ConsecutiveNodeFails = 0;
                ConsecutiveSubFails = 0;
                ActiveSubSince = now;
            }

            failures = Math.Min(6, failures + 1);
            double grace;
            if (op == Operation.WindscribeConnect) grace = 90;
            else if (op == Operation.WindscribeStartApp || op == Operation.HiddifyStartApp) grace = 30;
            else if (op == Operation.HiddifyPinNode) grace = 5;
            else if (op == Operation.HiddifySwitchNode) grace = 10;
            else grace = 20;

            double backoff = (op == Operation.HiddifyPinNode || op == Operation.HiddifySwitchNode)
                ? grace
                : Math.Min(300, 10 * Math.Pow(2, failures - 1));
            nextAction = now + Math.Max(grace, backoff);
        }

        public ClaudeGuardDecision EvaluateClaudeGuard(bool vpnProtected, bool hardDown, double now, WatchdogConfig cfg, bool paused)
        {
            ClaudeGuardDecision d = new ClaudeGuardDecision();
            if (cfg == null || !cfg.ClaudeGuardEnabled)
            {
                unprotectedSince = -1;
                d.Reason = "Claude Guard disabled";
                return d;
            }
            if (paused && !cfg.GuardWhenPaused)
            {
                unprotectedSince = -1;
                d.Reason = "Watchdog paused";
                return d;
            }
            if (vpnProtected)
            {
                unprotectedSince = -1;
                d.Reason = "VPN verified active";
                return d;
            }

            if (unprotectedSince < 0) unprotectedSince = now;

            if (hardDown && cfg.KillImmediatelyOnHardDown)
            {
                d.ShouldTerminate = true;
                d.Reason = "VPN is down; ending Claude immediately";
                return d;
            }

            if (now - unprotectedSince >= cfg.ClaudeGraceSec)
            {
                d.ShouldTerminate = true;
                d.Reason = "VPN unverified past grace window; ending Claude";
                return d;
            }

            d.FastRecheck = true;
            d.Reason = "VPN unverified; waiting grace window";
            return d;
        }
    }
}

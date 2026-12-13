using System;
using System.Collections.Generic;

namespace VpnWatchdog
{
    public enum VpnSelection { Hiddify, Windscribe, Auto }
    public enum VpnBackendKind { None, Hiddify, Windscribe }
    public enum HiddifyControlMode { Auto, Gui, Managed }
    public enum HiddifyServiceMode { SystemProxy, Tun }
    public enum Tunnel { Unknown, Disconnected, Connecting, Disconnecting, TestPending, Connected, Interference }
    public enum LoginState { Unknown, LoggedIn, LoggingIn, LoggedOut, Error }
    public enum ProbeOutcome { Ok, CliBusy, TransientError, UnsupportedFormat }
    public enum Operation
    {
        None,
        WindscribeStartApp,
        WindscribeConnect,
        HiddifyStartApp,
        HiddifyPinNode,
        HiddifySwitchNode,
        HiddifySwitchSub,
        FailoverBackend
    }
    public enum ClaudeScope { All, Cli, Desktop }
    public enum ClaudeKillMethod { Terminate, GracefulThenTerminate }

    public sealed class Snapshot
    {
        public VpnBackendKind Backend = VpnBackendKind.None;
        public bool Installed;
        public bool AppRunning;
        public bool ServiceRunning;
        public bool Valid;
        public bool LoggedIn;
        public bool Internet;
        public bool ActionRequired;
        public bool ProxyWired;
        public bool RotatingGroupActive;
        public bool ManagedCoreActive;
        public LoginState Login = LoginState.Unknown;
        public ProbeOutcome Probe = ProbeOutcome.Ok;
        public Tunnel Tunnel = Tunnel.Unknown;
        public string City = "";          // Location only, kept in memory.
        public string PinnedNode = "";    // Current concrete proxy node tag.
        public string ActiveSubId = "";   // Current Hiddify profile ID.
        public string ActivePreset = "";  // Current Hiddify anti-DPI preset name.
        public int ActiveDelayMs = -1;    // Active verified delay in ms, or -1 if unverified.
        public int ActiveMixedPort;
        public int WorkingNodeCount;

        public bool IsProtected
        {
            get
            {
                if (!Installed || !Valid || Tunnel != Tunnel.Connected) return false;
                if (Backend == VpnBackendKind.Windscribe)
                    return AppRunning && ServiceRunning && LoggedIn;
                if (Backend == VpnBackendKind.Hiddify)
                    return ServiceRunning && ProxyWired && Internet && ActiveDelayMs > 0;
                return false;
            }
        }

        public bool IsHardDown
        {
            get
            {
                if (!Installed) return true;
                if (Backend == VpnBackendKind.Windscribe)
                    return !ServiceRunning || !AppRunning || Login == LoginState.LoggedOut || ActionRequired || Tunnel == Tunnel.Disconnected;
                if (Backend == VpnBackendKind.Hiddify)
                    return !ServiceRunning || !ProxyWired || Tunnel == Tunnel.Disconnected;
                return true;
            }
        }
    }

    public sealed class Decision
    {
        public Operation Operation;
        public VpnBackendKind TargetBackend;
        public string Status;
        public bool Notify;

        public Decision(string status, Operation op, bool notify, VpnBackendKind target = VpnBackendKind.None)
        {
            Status = status;
            Operation = op;
            Notify = notify;
            TargetBackend = target;
        }
    }

    public sealed class ClaudeGuardDecision
    {
        public bool ShouldTerminate;
        public bool FastRecheck;
        public string Reason = "";
    }

    public sealed class HiddifyConfigInfo
    {
        public bool Ok;
        public string ClashHost = "127.0.0.1";
        public int ClashPort;
        public string ClashSecret = "";
        public int MixedPort;
        public bool HasTun;
    }

    public sealed class ClashNodeInfo
    {
        public string Name = "";
        public string Type = "";
        public int LastDelayMs = -1;
        public bool Alive;
    }

    public sealed class ClashProxiesState
    {
        public bool Ok;
        public string SelectNow = "";
        public string RotatingGroupCurrentNode = "";
        public bool RotatingGroupActive;
        public readonly List<ClashNodeInfo> Nodes = new List<ClashNodeInfo>();
    }

    public sealed class HiddifyProfileInfo
    {
        public string Id = "";
        public string Name = "";
        public string ConfigPath = "";
        public string Url = ""; // Kept in memory only; never persisted or logged.
        public bool Active;
        public bool Pinned;
        public bool OverQuota;
    }

    public sealed class HiddifyPreset
    {
        public string Name = "";
        public string Args = "";
        public int Penalty;
        public HiddifyPreset(string name, string args, int penalty)
        {
            Name = name;
            Args = args;
            Penalty = penalty;
        }
    }

    public sealed class HiddifyCandidateResult
    {
        public string ProfileId = "";
        public string ProfileName = "";
        public string ConfigPath = "";
        public string PresetName = "";
        public string BestNode = "";
        public int DelayMs = -1;
        public int WorkingNodes;
        public bool OverQuota;
        public int Score = int.MaxValue;
        public string UpdatedUtc = "";
    }
}

namespace PortSentinel.Models;

[Flags]
internal enum FirewallProfiles { Domain = 1, Private = 2, Public = 4, All = 7 }
internal enum FirewallDirection { Inbound = 1, Outbound = 2 }
internal enum FirewallAction { Block = 0, Allow = 1 }

internal sealed record FirewallProfileStatus(FirewallProfiles Profile, bool Active, bool Enabled,
    bool BlockAllInbound, FirewallAction DefaultInbound, FirewallAction DefaultOutbound);

internal sealed record FirewallRule(
    string Name, string Group, string Description, string Application, string Service,
    int Protocol, FirewallDirection Direction, FirewallAction Action, FirewallProfiles Profiles, bool Enabled,
    string LocalPorts, string RemotePorts, string LocalAddresses, string RemoteAddresses,
    string InterfaceTypes = "All", string Interfaces = "", bool EdgeTraversal = false, string Additional = "")
{
    public string ProtocolLabel => Protocol switch { 6 => "TCP", 17 => "UDP", 256 => "Any", _ => Protocol.ToString() };
}

internal sealed record FirewallSnapshot(DateTimeOffset CapturedAt, FirewallProfiles ActiveProfiles,
    IReadOnlyList<FirewallProfileStatus> Profiles, IReadOnlyList<FirewallRule> Rules,
    bool Elevated, int? ModifyState, IReadOnlyList<string> Warnings)
{
    public bool Complete => Warnings.Count == 0;
    public bool CanModify => Elevated && Complete && ModifyState == 0;
    public bool CanCreate => CanModify && ActiveProfiles != 0 && Profiles.Count == 3;
}

internal sealed record FirewallCandidate(FirewallRule Rule, string Evidence, string Limitations);

internal enum ManagedRuleState { PendingCreate, Applied, PendingRemove, Removed, Conflict }
internal sealed record FirewallAuditEvent(DateTimeOffset At, string Operation, string Message);

internal sealed record ManagedFirewallRecord(Guid Id, FirewallRule Rule, DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt, Guid InstanceId, ManagedRuleState State, bool Verified, IReadOnlyList<FirewallAuditEvent> History);

internal sealed record FirewallPlan(Guid Id, FirewallRule Rule, DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt, Guid InstanceId)
{
    public string Confirmation => $"CREATE {Id:N}";
}

internal sealed record FirewallRollbackPlan(Guid Id, FirewallRule Rule, ManagedRuleState State,
    Guid InstanceId, Guid Token, string Revision, DateTimeOffset ValidUntil)
{
    public string Confirmation => $"REMOVE {Token:N}";
}

internal sealed record FirewallOperationResult(bool Success, string Message, ManagedFirewallRecord? Record = null);

internal enum FirewallObservedState { Exact, Missing, Changed, Duplicate, Unknown, Unregistered, Reappeared }
internal sealed record FirewallRuleHealth(Guid? Id, string Name, ManagedRuleState? JournalState,
    FirewallObservedState Observed, bool Expired, string Detail);
internal sealed record FirewallJournalScan(IReadOnlyList<ManagedFirewallRecord> Records,
    IReadOnlyList<string> Errors, IReadOnlyList<string> TemporaryFiles)
{
    public bool Complete => Errors.Count == 0;
}
internal sealed record FirewallHealthReport(DateTimeOffset CapturedAt, FirewallSnapshot Snapshot,
    FirewallJournalScan Journal, IReadOnlyList<FirewallRuleHealth> Rules, string Policy, string Maintenance)
{
    public bool Complete => Snapshot.Complete && Journal.Complete;
}
internal sealed record FirewallRecoveryResult(int Updated, int Deferred, IReadOnlyList<string> Messages);

using PortSentinel.Models;
using PortSentinel.Services;
using Xunit;
using Xunit.Abstractions;

namespace PortSentinel.Tests;

public sealed class FirewallTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PortSentinel-firewall-tests-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _output;
    private readonly FakeBackend _backend = new();
    private readonly FakeClock _clock = new();
    private readonly FirewallJournal _journal;
    private readonly ManagedFirewallService _service;

    public FirewallTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
        File.WriteAllText(Application, "fixture, not executed");
        _journal = new FirewallJournal(Path.Combine(_root, "journal"));
        _service = new ManagedFirewallService(_backend, _journal, _clock);
    }

    private string Application => Path.Combine(_root, "fixture.exe");
    public void Dispose() => Directory.Delete(_root, true);

    private FirewallPlan Plan(TimeSpan? lifetime = null) => _service.PlanCreate(Application,
        FirewallDirection.Outbound, FirewallAction.Block, FirewallProfiles.Private, 6, "*", "443", lifetime);

    [Fact]
    public void DryRunAndConfirmationAreBoundToUnmodifiedPlan()
    {
        var plan = Plan();
        Assert.Empty(_backend.Rules);
        Assert.Empty(_service.Journal());
        Assert.False(_service.Apply(plan, "no").Success);
        Assert.False(_service.Apply(plan with { Rule = plan.Rule with { Action = FirewallAction.Allow } }, plan.Confirmation).Success);
        Assert.Empty(_backend.Rules);
        Assert.Empty(_service.Journal());
        _backend.BeforeCreate = _ =>
        {
            Assert.Equal(ManagedRuleState.PendingCreate, Assert.Single(_journal.Read()).State);
        };
        Assert.True(_service.Apply(plan, plan.Confirmation).Success);
        Assert.Equal(ManagedRuleState.Applied, Assert.Single(_service.Journal()).State);
        Assert.False(_service.Apply(plan, plan.Confirmation).Success);
        Assert.Single(_backend.Rules);
    }

    [Fact]
    public void RollbackRemovesOnlyConfirmedOwnedRule()
    {
        var plan = Plan();
        var foreign = plan.Rule with { Name = "third-party", Description = "unrelated", Group = "Other" };
        _backend.Rules.Add(foreign);
        Assert.True(_service.Apply(plan, plan.Confirmation).Success);
        var rollback = _service.PlanRollback(plan.Id);
        Assert.False(_service.Rollback(rollback, "no").Success);
        Assert.Equal(2, _backend.Rules.Count);
        _backend.BeforeRemove = _ => Assert.Equal(ManagedRuleState.PendingRemove, Assert.Single(_journal.Read()).State);
        Assert.True(_service.Rollback(rollback, rollback.Confirmation).Success);
        Assert.Equal(foreign, Assert.Single(_backend.Rules));
        Assert.Equal(ManagedRuleState.Removed, Assert.Single(_service.Journal()).State);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("action")]
    [InlineData("owner")]
    [InlineData("advanced")]
    [InlineData("port")]
    public void DriftOrDuplicateNameNeverGetsRemoved(string drift)
    {
        var plan = Plan();
        Assert.True(_service.Apply(plan, plan.Confirmation).Success);
        if (drift == "duplicate") _backend.Rules.Add(plan.Rule);
        else _backend.Rules[0] = drift switch
        {
            "action" => plan.Rule with { Action = FirewallAction.Allow },
            "owner" => plan.Rule with { Group = "Other" },
            "advanced" => plan.Rule with { Additional = "changed" },
            _ => plan.Rule with { RemotePorts = "80" }
        };
        var rollback = _service.PlanRollback(plan.Id);
        Assert.False(_service.Rollback(rollback, rollback.Confirmation).Success);
        Assert.Equal(0, _backend.RemoveCalls);
        Assert.Equal(ManagedRuleState.Conflict, Assert.Single(_service.Journal()).State);
    }

    [Fact]
    public void PrefixAndMarkerAloneDoNotAuthorizeRemoval()
    {
        var plan = Plan();
        _backend.Rules.Add(plan.Rule);
        Assert.Throws<InvalidOperationException>(() => _service.PlanRollback(plan.Id));
        Assert.False(_service.Apply(plan, plan.Confirmation).Success);
        Assert.Equal(0, _backend.CreateCalls);
        Assert.Equal(0, _backend.RemoveCalls);
    }

    [Fact]
    public void RecoverAfterInterruptedCreateWithoutRepeatingAdd()
    {
        var plan = Plan();
        _backend.ThrowAfterCreate = true;
        Assert.False(_service.Apply(plan, plan.Confirmation).Success);
        Assert.Equal(ManagedRuleState.PendingCreate, Assert.Single(_service.Journal()).State);
        Assert.Single(_backend.Rules);
        var restarted = new ManagedFirewallService(_backend, _journal, _clock);
        var rollback = restarted.PlanRollback(plan.Id);
        Assert.True(restarted.Rollback(rollback, rollback.Confirmation).Success);
        Assert.Empty(_backend.Rules);
        Assert.Equal(1, _backend.CreateCalls);
    }

    [Fact]
    public void InterruptedRemoveIsReconciledAsAbsent()
    {
        var plan = Plan();
        Assert.True(_service.Apply(plan, plan.Confirmation).Success);
        _backend.ThrowAfterRemove = true;
        var rollback = _service.PlanRollback(plan.Id);
        Assert.False(_service.Rollback(rollback, rollback.Confirmation).Success);
        Assert.Empty(_backend.Rules);
        var next = _service.PlanRollback(plan.Id);
        Assert.True(_service.Rollback(next, next.Confirmation).Success);
        Assert.Equal(1, _backend.RemoveCalls);
    }

    [Fact]
    public void ExpirationAndGracefulExitOnlyRemoveTemporaryRules()
    {
        var permanent = Plan();
        Assert.True(_service.Apply(permanent, permanent.Confirmation).Success);
        var temporary = Plan(TimeSpan.FromMinutes(5));
        Assert.True(_service.Apply(temporary, temporary.Confirmation).Success);
        var otherInstance = new ManagedFirewallService(_backend, _journal, _clock);
        Assert.Equal(0, otherInstance.SweepExpired(exiting: true));
        _clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(1, otherInstance.SweepExpired());
        Assert.Equal(permanent.Rule, Assert.Single(_backend.Rules));
        var untilExit = Plan(TimeSpan.FromHours(1));
        Assert.True(_service.Apply(untilExit, untilExit.Confirmation).Success);
        Assert.Equal(1, _service.SweepExpired(exiting: true));
        Assert.Equal(permanent.Rule, Assert.Single(_backend.Rules));
    }

    [Fact]
    public void ExpiredPlanAndPolicyChangeFailBeforeMutation()
    {
        var plan = Plan(TimeSpan.FromMinutes(1));
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(_service.Apply(plan, plan.Confirmation).Success);
        var second = Plan();
        _backend.ModifyState = 1;
        Assert.Throws<InvalidOperationException>(() => _service.Apply(second, second.Confirmation));
        Assert.Empty(_backend.Rules);
        Assert.Empty(_service.Journal());
    }

    [Fact]
    public void IncompleteInventoryAndNonAdminNeverMutate()
    {
        _backend.Elevated = false;
        Assert.Throws<InvalidOperationException>(() => Plan());
        _backend.Elevated = true;
        var plan = Plan();
        Assert.True(_service.Apply(plan, plan.Confirmation).Success);
        _backend.Incomplete = true;
        var rollback = _service.PlanRollback(plan.Id);
        Assert.False(_service.Rollback(rollback, rollback.Confirmation).Success);
        _backend.Incomplete = false;
        _backend.Elevated = false;
        Assert.False(_service.Rollback(rollback, rollback.Confirmation).Success);
        Assert.Equal(0, _backend.RemoveCalls);
        Assert.Single(_backend.Rules);
    }

    [Fact]
    public void CorruptedJournalFailsClosedBeforeMutation()
    {
        var plan = Plan();
        string directory = Path.Combine(_root, "journal");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "broken.json"), "{ invalid");
        Assert.ThrowsAny<Exception>(() => _service.Apply(plan, plan.Confirmation));
        Assert.Empty(_backend.Rules);
        Assert.Equal(0, _backend.CreateCalls);
    }

    [Fact]
    public void WriterLockPreventsConcurrentJournalMutation()
    {
        var plan = Plan();
        using var locked = _journal.Lock();
        Assert.ThrowsAny<IOException>(() => _service.Apply(plan, plan.Confirmation));
        Assert.Empty(_backend.Rules);
    }

    [Theory]
    [InlineData("")]
    [InlineData("*.exe")]
    [InlineData("malware.txt")]
    [InlineData(@"\\server\share\app.exe")]
    public void InvalidApplicationRejected(string path)
    {
        Assert.Throws<ArgumentException>(() => _service.PlanCreate(path,
            FirewallDirection.Outbound, FirewallAction.Block, FirewallProfiles.Private, 6, "*", "*", null));
    }

    [Fact]
    public void AnyProtocolRejectsPortFilters()
    {
        Assert.Throws<ArgumentException>(() => _service.PlanCreate(Application,
            FirewallDirection.Outbound, FirewallAction.Block, FirewallProfiles.Private, 256, "*", "443", null));
    }

    [Fact]
    public void CorrelationExcludesKnownMismatchesAndKeepsUncertainty()
    {
        var rule = Plan().Rule;
        var entry = new NetworkEntry("TCP", "127.0.0.1", 55555, "192.0.2.1", 443, "ESTABLISHED",
            42, "fixture", Application, false, true);
        _backend.Rules.AddRange([rule, rule with { Name = "wrong-port", RemotePorts = "80" },
            rule with { Name = "wrong-profile", Profiles = FirewallProfiles.Public },
            rule with { Name = "wrong-protocol", Protocol = 17 },
            rule with { Name = "disabled", Enabled = false },
            rule with { Name = "wrong-app", Application = Path.Combine(_root, "unknown.exe") },
            rule with { Name = "unknown-address", RemoteAddresses = "LocalSubnet", Service = "svc" },
            rule with { Name = "range", RemotePorts = "400-500" }]);
        var matches = FirewallCorrelationService.Correlate(entry, _backend.Read());
        Assert.Equal(3, matches.Count);
        Assert.Contains(matches, c => c.Rule.Name == "unknown-address" && c.Limitations.Contains("динамические"));
        Assert.All(matches, c => Assert.Contains("не установлено", c.Limitations));
        Assert.Empty(FirewallCorrelationService.Correlate(entry with { IsListener = true }, _backend.Read()));
    }

    [Fact]
    public void PermanentPlanExpiresAndRollbackIsSingleUseAndInstanceBound()
    {
        var expired = Plan();
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(_service.Apply(expired, expired.Confirmation).Success);
        var plan = Plan();
        Assert.True(_service.Apply(plan, plan.Confirmation).Success);
        var rollback = _service.PlanRollback(plan.Id);
        var other = new ManagedFirewallService(_backend, _journal, _clock);
        Assert.False(other.Rollback(rollback, rollback.Confirmation).Success);
        var altered = rollback with { ValidUntil = rollback.ValidUntil.AddMinutes(10) };
        Assert.False(_service.Rollback(altered, altered.Confirmation).Success);
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(_service.Rollback(rollback, rollback.Confirmation).Success);
        var fresh = _service.PlanRollback(plan.Id);
        Assert.True(_service.Rollback(fresh, fresh.Confirmation).Success);
        Assert.False(_service.Rollback(fresh, fresh.Confirmation).Success);
        Assert.Equal(1, _backend.RemoveCalls);
    }

    [Fact]
    public void RollbackRevisionRejectsChangedHistoryAcrossInstances()
    {
        var plan = Plan();
        Assert.True(_service.Apply(plan, plan.Confirmation).Success);
        var stale = _service.PlanRollback(plan.Id);
        var other = new ManagedFirewallService(_backend, _journal, _clock);
        _backend.ModifyState = 1;
        var fresh = other.PlanRollback(plan.Id);
        Assert.False(other.Rollback(fresh, fresh.Confirmation).Success);
        _backend.ModifyState = 0;
        Assert.False(_service.Rollback(stale, stale.Confirmation).Success);
        Assert.Equal(0, _backend.RemoveCalls);
        Assert.Single(_backend.Rules);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(99)]
    public void PolicyChangeDefersRollbackAndExpiry(int state)
    {
        var plan = Plan(TimeSpan.FromMinutes(1));
        Assert.True(_service.Apply(plan, plan.Confirmation).Success);
        _backend.ModifyState = state;
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(0, _service.SweepExpired());
        var rollback = _service.PlanRollback(plan.Id);
        Assert.False(_service.Rollback(rollback, rollback.Confirmation).Success);
        Assert.Equal(0, _backend.RemoveCalls);
        Assert.NotEmpty(_service.Diagnose().Policy);
        _backend.ModifyState = 0;
        Assert.Equal(1, _service.SweepExpired());
        Assert.Empty(_backend.Rules);
    }

    [Fact]
    public void HealthDistinguishesKnownDriftAndUnregisteredRules()
    {
        var plan = Plan();
        Assert.True(_service.Apply(plan, plan.Confirmation).Success);
        var foreign = Plan().Rule;
        _backend.Rules.Add(foreign);
        var health = _service.Diagnose();
        Assert.Contains(health.Rules, r => r.Id == plan.Id && r.Observed == FirewallObservedState.Exact);
        Assert.Contains(health.Rules, r => r.Id == null && r.Observed == FirewallObservedState.Unregistered);
        _backend.Rules[0] = plan.Rule with { RemotePorts = "80" };
        Assert.Contains(_service.Diagnose().Rules, r => r.Id == plan.Id && r.Observed == FirewallObservedState.Changed);
        _backend.Rules.Add(plan.Rule);
        Assert.Contains(_service.Diagnose().Rules, r => r.Id == plan.Id && r.Observed == FirewallObservedState.Duplicate);
        _backend.Rules.RemoveAll(r => r.Name == plan.Rule.Name);
        Assert.Contains(_service.Diagnose().Rules, r => r.Id == plan.Id && r.Observed == FirewallObservedState.Missing);
        _backend.Incomplete = true;
        Assert.Contains(_service.Diagnose().Rules, r => r.Id == plan.Id && r.Observed == FirewallObservedState.Unknown);
        Assert.Equal(0, _backend.RemoveCalls);
    }

    [Fact]
    public void ReappearedRuleNeverBecomesManagedAgain()
    {
        var plan = Plan(TimeSpan.FromMinutes(1));
        Assert.True(_service.Apply(plan, plan.Confirmation).Success);
        var rollback = _service.PlanRollback(plan.Id);
        Assert.True(_service.Rollback(rollback, rollback.Confirmation).Success);
        _backend.Rules.Add(plan.Rule);
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Contains(_service.Diagnose().Rules, r => r.Observed == FirewallObservedState.Reappeared);
        Assert.Equal(0, _service.SweepExpired());
        Assert.Throws<InvalidOperationException>(() => _service.PlanRollback(plan.Id));
        Assert.Equal(1, _backend.RemoveCalls);
    }

    [Fact]
    public void RecoveryUpdatesOnlyPendingMetadataAndNeverReplaysSystemCalls()
    {
        var plan = Plan();
        _backend.ThrowAfterCreate = true;
        Assert.False(_service.Apply(plan, plan.Confirmation).Success);
        var restarted = new ManagedFirewallService(_backend, _journal, _clock);
        Assert.Equal(1, restarted.ReconcilePending().Updated);
        Assert.Equal(ManagedRuleState.Applied, Assert.Single(restarted.Journal()).State);
        Assert.Equal(1, _backend.CreateCalls);
        Assert.Equal(0, _backend.RemoveCalls);
        Assert.Equal(0, restarted.ReconcilePending().Updated);

        _backend.ThrowAfterRemove = true;
        var rollback = restarted.PlanRollback(plan.Id);
        Assert.False(restarted.Rollback(rollback, rollback.Confirmation).Success);
        Assert.Equal(1, restarted.ReconcilePending().Updated);
        Assert.Equal(ManagedRuleState.Removed, Assert.Single(restarted.Journal()).State);
        Assert.Equal(1, _backend.RemoveCalls);
        Assert.Equal(0, restarted.ReconcilePending().Updated);
    }

    [Fact]
    public void RecoveryDefersConflictsAndIncompleteSnapshots()
    {
        var plan = Plan();
        _backend.ThrowAfterCreate = true;
        Assert.False(_service.Apply(plan, plan.Confirmation).Success);
        _backend.Incomplete = true;
        Assert.Equal(1, _service.ReconcilePending().Deferred);
        _backend.Incomplete = false;
        _backend.Rules[0] = plan.Rule with { Action = FirewallAction.Allow };
        Assert.Equal(1, _service.ReconcilePending().Deferred);
        Assert.Equal(ManagedRuleState.PendingCreate, Assert.Single(_service.Journal()).State);
        Assert.Equal(0, _backend.RemoveCalls);
    }

    [Fact]
    public void DiagnosticShowsDamagedJournalWhilePreservingValidRecordsAndTempFiles()
    {
        var plan = Plan();
        Assert.True(_service.Apply(plan, plan.Confirmation).Success);
        string directory = Path.Combine(_root, "journal");
        string broken = Path.Combine(directory, "broken.json");
        string partial = Path.Combine(directory, "partial.json.tmp");
        File.WriteAllText(broken, "{ invalid");
        File.WriteAllText(partial, "interrupted");
        var health = _service.Diagnose();
        Assert.False(health.Complete);
        Assert.Single(health.Journal.Records);
        Assert.Single(health.Journal.Errors);
        Assert.Single(health.Journal.TemporaryFiles);
        Assert.Throws<InvalidDataException>(() => _service.ReconcilePending());
        Assert.True(File.Exists(partial));
        Assert.Equal(1, _backend.CreateCalls);
        Assert.Equal(0, _backend.RemoveCalls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("unverified")]
    [InlineData("invalid-port")]
    public void MalformedJournalRecordsFailClosed(string damage)
    {
        var plan = Plan();
        Assert.True(_service.Apply(plan, plan.Confirmation).Success);
        string file = Path.Combine(_root, "journal", plan.Id.ToString("N") + ".json");
        string json = File.ReadAllText(file);
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        switch (damage)
        {
            case "missing": node.Remove("Verified"); break;
            case "unverified": node["Verified"] = false; break;
            case "invalid-port": node["Rule"]!["RemotePorts"] = "bad"; break;
        }
        string changed = damage == "duplicate" ? json.Insert(1, "\"Verified\":true,") : node.ToJsonString();
        File.WriteAllText(file, changed);
        Assert.False(_service.Diagnose().Journal.Complete);
        Assert.Throws<InvalidDataException>(() => _service.PlanRollback(plan.Id));
        Assert.Equal(0, _backend.RemoveCalls);
    }

    [Fact]
    public void BusyJournalHealthReportsUnknownWithoutMutation()
    {
        var plan = Plan();
        Assert.True(_service.Apply(plan, plan.Confirmation).Success);
        using var held = _journal.Lock();
        var other = new ManagedFirewallService(_backend, _journal, _clock);
        var health = other.Diagnose();
        Assert.False(health.Complete);
        Assert.Contains(health.Rules, r => r.Observed == FirewallObservedState.Unknown);
        Assert.Equal(0, _backend.RemoveCalls);
    }

    [Fact]
    public async Task ConcurrentConfirmedCreationIsAppliedAtMostOnce()
    {
        var plan = Plan();
        var attempts = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => _service.Apply(plan, plan.Confirmation))));
        Assert.Single(attempts.Where(r => r.Success));
        Assert.Equal(1, _backend.CreateCalls);
        Assert.Single(_service.Journal());
    }

    [Fact]
    public async Task ConcurrentExpiryAndRollbackNeverRemoveTwice()
    {
        var plan = Plan(TimeSpan.FromMinutes(1));
        Assert.True(_service.Apply(plan, plan.Confirmation).Success);
        var rollback = _service.PlanRollback(plan.Id);
        _clock.Advance(TimeSpan.FromMinutes(2));
        await Task.WhenAll(Task.Run(() => _service.SweepExpired()), Task.Run(() => _service.Rollback(rollback, rollback.Confirmation)));
        Assert.Equal(1, _backend.RemoveCalls);
        Assert.Equal(ManagedRuleState.Removed, Assert.Single(_service.Journal()).State);
    }

    [Fact]
    public void ReadOnlyInventoryAndScopedRoundTripInWindowsCi()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("PORTSENTINEL_FIREWALL_SMOKE") != "1")
        {
            _output.WriteLine("Реальный COM smoke не запрошен.");
            return;
        }
        var backend = new WindowsFirewallBackend();
        var snapshot = backend.Read();
        _output.WriteLine($"Read profiles={snapshot.Profiles.Count}, rules={snapshot.Rules.Count}, elevated={snapshot.Elevated}, state={snapshot.ModifyState}, active={snapshot.ActiveProfiles}");
        Assert.True(snapshot.Complete, string.Join("; ", snapshot.Warnings));
        Assert.Equal(3, snapshot.Profiles.Count);
        var selected = snapshot.Profiles.FirstOrDefault(p => p.Active && p.Enabled);
        if (!snapshot.CanCreate || selected is null)
        {
            _output.WriteLine("Среда запрещает изменение локальных правил; live test ограничен чтением.");
            return;
        }

        // Только уникальный временный путь fixture.exe, который никогда не запускается.
        var clock = new FakeClock();
        var service = new ManagedFirewallService(backend, _journal, clock);
        foreach (var (protocol, direction) in new[] { (6, FirewallDirection.Outbound), (17, FirewallDirection.Inbound), (256, FirewallDirection.Outbound) })
        {
            var plan = service.PlanCreate(Application, direction, FirewallAction.Block,
                selected.Profile, protocol, "*", protocol == 256 ? "*" : "443", TimeSpan.FromMinutes(5));
            try
            {
                var result = service.Apply(plan, plan.Confirmation);
                Assert.True(result.Success, result.Message);
                Assert.Contains(service.Diagnose().Rules, r => r.Id == plan.Id && r.Observed == FirewallObservedState.Exact);
                _output.WriteLine($"Managed COM create/readback confirmed: {protocol}/{direction}.");
                // Проверяем реальное удаление по истечении, не ожидая 5 минут.
                clock.Advance(TimeSpan.FromMinutes(6));
                Assert.Equal(1, service.SweepExpired());
                _output.WriteLine($"Managed COM expiry confirmed: {protocol}/{direction}.");
            }
            finally
            {
                var pending = service.Journal().SingleOrDefault(r => r.Id == plan.Id && r.State != ManagedRuleState.Removed);
                if (pending is not null)
                {
                    var rollback = service.PlanRollback(plan.Id);
                    var result = service.Rollback(rollback, rollback.Confirmation);
                    Assert.True(result.Success, result.Message);
                }
            }
            Assert.DoesNotContain(backend.Read().Rules, r => r.Name == plan.Rule.Name);
        }
    }

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now += amount;
    }

    private sealed class FakeBackend : IFirewallBackend
    {
        public readonly List<FirewallRule> Rules = [];
        public bool Elevated = true, Incomplete, ThrowAfterCreate, ThrowAfterRemove;
        public int ModifyState, CreateCalls, RemoveCalls;
        public Action<FirewallRule>? BeforeCreate, BeforeRemove;

        public FirewallSnapshot Read() => new(DateTimeOffset.UtcNow, FirewallProfiles.Private,
            [new(FirewallProfiles.Domain, false, true, false, FirewallAction.Block, FirewallAction.Allow),
             new(FirewallProfiles.Private, true, true, false, FirewallAction.Block, FirewallAction.Allow),
             new(FirewallProfiles.Public, false, true, false, FirewallAction.Block, FirewallAction.Allow)],
            Rules.ToArray(), Elevated, ModifyState, Incomplete ? ["incomplete"] : []);

        public void Create(FirewallRule rule)
        {
            BeforeCreate?.Invoke(rule);
            CreateCalls++;
            Rules.Add(rule);
            if (ThrowAfterCreate) throw new IOException("interrupted");
        }

        public bool RemoveExact(FirewallRule expected)
        {
            BeforeRemove?.Invoke(expected);
            RemoveCalls++;
            var matches = Rules.Where(r => r.Name.Equals(expected.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1 || !ManagedFirewallService.SameRule(expected, matches[0])) return false;
            Rules.Remove(matches[0]);
            if (ThrowAfterRemove) throw new IOException("interrupted");
            return true;
        }
    }
}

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
        var service = new ManagedFirewallService(backend, _journal);
        var plan = service.PlanCreate(Application, FirewallDirection.Outbound, FirewallAction.Block,
            selected.Profile, 6, "*", "443", TimeSpan.FromMinutes(5));
        try
        {
            var result = service.Apply(plan, plan.Confirmation);
            Assert.True(result.Success, result.Message);
            _output.WriteLine("Managed COM create/readback confirmed.");
        }
        finally
        {
            var pending = service.Journal().SingleOrDefault(r => r.Id == plan.Id && r.State != ManagedRuleState.Removed);
            if (pending is not null)
            {
                var rollback = service.PlanRollback(plan.Id);
                var result = service.Rollback(rollback, rollback.Confirmation);
                Assert.True(result.Success, result.Message);
                _output.WriteLine("Managed COM rollback confirmed.");
            }
        }
        Assert.DoesNotContain(backend.Read().Rules, r => r.Name == plan.Rule.Name);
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

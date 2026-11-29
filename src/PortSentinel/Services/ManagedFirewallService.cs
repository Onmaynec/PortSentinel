using PortSentinel.Models;

namespace PortSentinel.Services;

internal sealed class ManagedFirewallService(IFirewallBackend backend, FirewallJournal journal, TimeProvider? clock = null)
{
    internal const string Group = "PortSentinel Managed";
    private const string Prefix = "PortSentinel-";
    private readonly Guid _instance = Guid.NewGuid();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private FirewallPlan? _planned;
    private FirewallRollbackPlan? _rollback;
    private static readonly TimeSpan PlanValidity = TimeSpan.FromMinutes(5);
    private volatile string _maintenance = "Проверка временных правил ещё не выполнялась.";

    public string MaintenanceStatus => _maintenance;
    public FirewallSnapshot Inspect() => backend.Read();

    public IReadOnlyList<ManagedFirewallRecord> Journal()
    {
        lock (_gate)
        {
            using var operation = journal.Lock();
            return journal.Read();
        }
    }

    public FirewallPlan PlanCreate(string application, FirewallDirection direction, FirewallAction action,
        FirewallProfiles profiles, int protocol, string localPort, string remotePort, TimeSpan? lifetime)
    {
        if (string.IsNullOrWhiteSpace(application) || !Path.IsPathFullyQualified(application) ||
            application.StartsWith(@"\\", StringComparison.Ordinal) || application.Any(c => char.IsControl(c) || c is '*' or '?' or '"' or '%'))
            throw new ArgumentException("Укажите полный локальный путь к EXE.");
        string full = Path.GetFullPath(application);
        if (!string.Equals(Path.GetExtension(full), ".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            throw new ArgumentException("Нужен существующий локальный EXE.");
        if (!Enum.IsDefined(direction) || !Enum.IsDefined(action) || (int)profiles is < 1 or > 7 ||
            protocol is not (6 or 17 or 256))
            throw new ArgumentException("Недопустимые параметры правила.");
        string local = ValidatePort(localPort), remote = ValidatePort(remotePort);
        if (protocol == 256 && (local != "*" || remote != "*"))
            throw new ArgumentException("Для Any нельзя задать порты.");
        if (lifetime.HasValue && (lifetime.Value < TimeSpan.FromMinutes(1) || lifetime.Value > TimeSpan.FromHours(24)))
            throw new ArgumentException("Временное правило: от 1 минуты до 24 часов.");

        FirewallSnapshot snapshot = backend.Read();
        EnsureCreateAllowed(snapshot, profiles);
        Guid id = Guid.NewGuid();
        DateTimeOffset now = _clock.GetUtcNow();
        var rule = new FirewallRule(Name(id), Group, Marker(id), full, "", protocol, direction, action,
            profiles, true, local, remote, "*", "*");
        var plan = new FirewallPlan(id, rule, now, lifetime.HasValue ? now + lifetime.Value : null, _instance);
        lock (_gate) _planned = plan;
        return plan;
    }

    public FirewallOperationResult Apply(FirewallPlan plan, string confirmation)
    {
        // Неверное подтверждение/чужой plan не создаёт даже журнал.
        if (plan.InstanceId != _instance || confirmation != plan.Confirmation ||
            !IsManagedIdentity(plan.Rule, plan.Id) || !IsSafePlan(plan.Rule) ||
            !IsCurrent(plan.CreatedAt, plan.ExpiresAt))
            return new(false, "План не подтверждён, просрочен или недопустим.");

        lock (_gate)
        {
            if (_planned != plan || !IsCurrent(plan.CreatedAt, plan.ExpiresAt)) return new(false, "План изменён, просрочен или уже использован.");
            _planned = null;
            using var operation = journal.Lock();
            if (journal.Read().Any(r => r.Id == plan.Id))
                return new(false, "План уже использован. Повторное создание запрещено.");
            FirewallSnapshot before = backend.Read();
            EnsureCreateAllowed(before, plan.Rule.Profiles);
            if (Named(before, plan.Rule.Name).Length != 0)
                return new(false, "Имя правила уже используется. Никаких изменений.");

            var pending = new ManagedFirewallRecord(plan.Id, plan.Rule, plan.CreatedAt, plan.ExpiresAt,
                plan.InstanceId, ManagedRuleState.PendingCreate, false,
                [new(_clock.GetUtcNow(), "create-intent", "Подтверждённый план записан до Add.")]);
            journal.Write(pending);
            try
            {
                backend.Create(plan.Rule);
                FirewallSnapshot after = backend.Read();
                FirewallRule[] matches = Named(after, plan.Rule.Name);
                if (!after.Complete)
                    return Save(pending, ManagedRuleState.PendingCreate, "create-unverified",
                        "Снимок неполный; ожидается повторная диагностика. Add не повторяется.", false);
                if (matches.Length != 1 || !MatchesNewRule(plan.Rule, matches[0]))
                    return Save(pending, ManagedRuleState.Conflict, "create-conflict",
                        "Итог не подтверждён. Совпавшие или изменённые правила не удаляются автоматически.", false);

                var applied = pending with { Rule = matches[0], Verified = true };
                return Save(applied, ManagedRuleState.Applied, "create-verified", "Правило создано и прочитано обратно.", true);
            }
            catch (Exception ex)
            {
                // Create мог успеть сработать до исключения. Сохраняем intent, не повторяем Add.
                return Save(pending, ManagedRuleState.PendingCreate, "create-interrupted",
                    $"Создание не подтверждено: {ex.Message}. Проверьте журнал и выполните откат.", false);
            }
        }
    }

    public FirewallRollbackPlan PlanRollback(Guid id)
    {
        lock (_gate)
        {
            using var operation = journal.Lock();
            var record = journal.Read().SingleOrDefault(r => r.Id == id)
                ?? throw new InvalidOperationException("В журнале нет такого правила.");
            if (record.State == ManagedRuleState.Removed)
                throw new InvalidOperationException("Правило уже отмечено удалённым.");
            return _rollback = new FirewallRollbackPlan(record.Id, record.Rule, record.State,
                _instance, Guid.NewGuid(), FirewallJournal.Revision(record), _clock.GetUtcNow() + PlanValidity);
        }
    }

    public FirewallOperationResult Rollback(FirewallRollbackPlan plan, string confirmation)
    {
        if (confirmation != plan.Confirmation || plan.InstanceId != _instance || !IsManagedIdentity(plan.Rule, plan.Id))
            return new(false, "Откат не подтверждён.");
        lock (_gate)
        {
            if (_rollback != plan || _clock.GetUtcNow() >= plan.ValidUntil || _clock.GetUtcNow() < plan.ValidUntil - PlanValidity)
                return new(false, "План отката изменён, просрочен или уже использован.");
            _rollback = null;
            using var operation = journal.Lock();
            var record = journal.Read().SingleOrDefault(r => r.Id == plan.Id);
            if (record is null || FirewallJournal.Revision(record) != plan.Revision)
                return new(false, "Журнал изменился после предварительного просмотра. Создайте новый план.");
            return Remove(record, "rollback");
        }
    }

    private FirewallOperationResult Remove(ManagedFirewallRecord record, string reason)
    {
        if (record.State == ManagedRuleState.Removed) return new(true, "Уже удалено.", record);
        FirewallSnapshot snapshot = backend.Read();
        if (!snapshot.Complete)
            return Save(record, record.State, reason + "-deferred", "Инвентаризация неполная. Правила не изменены.", false);
        var matches = Named(snapshot, record.Rule.Name);
        if (matches.Length == 0)
            return Save(record, ManagedRuleState.Removed, reason + "-absent", "Правило отсутствует; системных изменений нет.", true);
        if (!snapshot.CanModify)
            return Save(record, record.State, reason + "-deferred", PolicyStatus(snapshot), false);
        if (matches.Length != 1 || !(record.Verified
                ? SameRule(record.Rule, matches[0])
                : MatchesNewRule(record.Rule, matches[0])))
            return Save(record, ManagedRuleState.Conflict, reason + "-conflict",
                "Принадлежность или неизменность не подтверждена. Правило оставлено без изменений.", false);

        // Запись фактической полной конфигурации и intent перед вызовом Remove.
        var verified = record with { Rule = matches[0], Verified = true };
        var pending = Save(verified, ManagedRuleState.PendingRemove, reason + "-intent",
            "Проверка принадлежности пройдена; перед удалением backend повторит проверку.", false).Record!;
        try
        {
            if (!backend.RemoveExact(pending.Rule))
                return Save(pending, ManagedRuleState.Conflict, reason + "-conflict", "Удаление не подтверждено; повторите проверку.", false);
            var after = backend.Read();
            if (!after.Complete || Named(after, pending.Rule.Name).Length != 0)
                return Save(pending, ManagedRuleState.PendingRemove, reason + "-unverified", "Отсутствие правила не подтверждено.", false);
            return Save(pending, ManagedRuleState.Removed, reason + "-verified", "Удаление подтверждено; исходные политики не менялись.", true);
        }
        catch (Exception ex)
        {
            return Save(pending, ManagedRuleState.PendingRemove, reason + "-interrupted", ex.Message, false);
        }
    }

    private bool IsCurrent(DateTimeOffset created, DateTimeOffset? expires)
    {
        var now = _clock.GetUtcNow();
        return created <= now && now - created < PlanValidity && (!expires.HasValue || expires > now);
    }

    internal static string PolicyStatus(FirewallSnapshot snapshot) =>
        !snapshot.Complete ? "Неполная инвентаризация; запись запрещена." :
        !snapshot.Elevated ? "Требуются права администратора." :
        snapshot.ModifyState switch
        {
            0 => "Локальные изменения разрешены; проверяются профили и принадлежность правил.",
            1 => "Групповая политика переопределяет локальные правила; запись запрещена.",
            2 => "Входящий трафик ограничен политикой; изменения консервативно запрещены.",
            _ => "Состояние локальной политики неизвестно; запись запрещена."
        };

    public FirewallHealthReport Diagnose()
    {
        lock (_gate)
        {
            FirewallSnapshot snapshot;
            FirewallJournalScan scan;
            try
            {
                using var operation = journal.Lock();
                scan = journal.Scan();
                snapshot = backend.Read();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                scan = new([], [$"Журнал занят или недоступен: {ex.Message}"], []);
                snapshot = backend.Read();
            }
            var now = _clock.GetUtcNow();
            var rows = scan.Records.Select(r => Observe(r, snapshot, now)).ToList();
            var known = scan.Records.Select(r => r.Rule.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var rule in snapshot.Rules.Where(r => IsManagedIdentity(r) && !known.Contains(r.Name)))
                rows.Add(new(null, rule.Name, null, scan.Complete ? FirewallObservedState.Unregistered : FirewallObservedState.Unknown,
                    false, "Нет подтверждённой записи в журнале; управление запрещено."));
            return new(now, snapshot, scan, rows, PolicyStatus(snapshot), MaintenanceStatus);
        }
    }

    private static FirewallRuleHealth Observe(ManagedFirewallRecord record, FirewallSnapshot snapshot, DateTimeOffset now)
    {
        var matches = Named(snapshot, record.Rule.Name);
        var status = !snapshot.Complete ? FirewallObservedState.Unknown :
            matches.Length == 0 ? FirewallObservedState.Missing :
            matches.Length > 1 ? FirewallObservedState.Duplicate :
            record.State == ManagedRuleState.Removed ? FirewallObservedState.Reappeared :
            (record.Verified ? SameRule(record.Rule, matches[0]) : MatchesNewRule(record.Rule, matches[0]))
                ? FirewallObservedState.Exact : FirewallObservedState.Changed;
        string detail = status switch
        {
            FirewallObservedState.Exact => "Наблюдаемые параметры совпадают.",
            FirewallObservedState.Missing => "Правило отсутствует в полном снимке.",
            FirewallObservedState.Duplicate => "Несколько правил с одинаковым именем; управление запрещено.",
            FirewallObservedState.Changed => "Параметры отличаются; управление запрещено.",
            FirewallObservedState.Reappeared => "Имя появилось после удаления; управление запрещено.",
            _ => "Неполный снимок; вывод невозможен."
        };
        return new(record.Id, record.Rule.Name, record.State, status,
            record.State != ManagedRuleState.Removed && record.ExpiresAt <= now, detail);
    }

    /// <summary>Восстановление только метаданных незавершённых операций. Никогда не вызывает Add/Remove.</summary>
    public FirewallRecoveryResult ReconcilePending()
    {
        lock (_gate)
        {
            using var operation = journal.Lock();
            var records = journal.Read();
            var snapshot = backend.Read();
            var now = _clock.GetUtcNow();
            int updated = 0, deferred = 0;
            var messages = new List<string>();
            foreach (var record in records.Where(r => r.State is ManagedRuleState.PendingCreate or ManagedRuleState.PendingRemove))
            {
                var health = Observe(record, snapshot, now);
                if (health.Observed == FirewallObservedState.Missing)
                {
                    Save(record, ManagedRuleState.Removed, "recover-absent", "Полный снимок подтверждает отсутствие; Add/Remove не вызваны.", true);
                    updated++;
                }
                else if (health.Observed == FirewallObservedState.Exact && record.State == ManagedRuleState.PendingCreate)
                {
                    var actual = Named(snapshot, record.Rule.Name).Single();
                    Save(record with { Rule = actual, Verified = true }, ManagedRuleState.Applied, "recover-present",
                        "Подтверждённый intent совпал с наблюдаемым правилом; Add не повторён.", true);
                    updated++;
                }
                else
                {
                    deferred++;
                    messages.Add($"{record.Id:N}: {health.Detail} Требуется проверка.");
                }
            }
            return new(updated, deferred, messages);
        }
    }

    /// <summary>Досрочное удаление временного правила своего экземпляра при штатном выходе.</summary>
    public int SweepExpired(bool exiting = false)
    {
        lock (_gate)
        {
            using var operation = journal.Lock();
            DateTimeOffset now = _clock.GetUtcNow();
            int removed = 0, deferred = 0;
            foreach (var record in journal.Read().Where(r => r.ExpiresAt.HasValue &&
                         r.State != ManagedRuleState.Removed &&
                         (r.ExpiresAt <= now || (exiting && r.InstanceId == _instance))))
            {
                if (record.State == ManagedRuleState.Conflict) { deferred++; continue; }
                if (Remove(record, exiting ? "exit-expiry" : "expiry").Success) removed++;
                else deferred++;
            }
            _maintenance = $"Проверка: {now.ToLocalTime():HH:mm:ss}; удалено {removed}, отложено/конфликтов {deferred}.";
            return removed;
        }
    }

    public void TrySweep(bool exiting = false)
    {
        try { SweepExpired(exiting); }
        catch (Exception ex) { _maintenance = $"Очистка временных правил отложена: {ex.Message}"; }
    }

    public async Task RunExpiryAsync(CancellationToken token)
    {
        TrySweep();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try { while (await timer.WaitForNextTickAsync(token)) TrySweep(); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private FirewallOperationResult Save(ManagedFirewallRecord record, ManagedRuleState state, string operation, string message, bool success)
    {
        var last = record.History.LastOrDefault();
        var history = last?.Operation == operation && last.Message == message && record.State == state
            ? record.History : record.History.Append(new FirewallAuditEvent(_clock.GetUtcNow(), operation, message)).ToArray();
        var updated = record with { State = state, History = history };
        journal.Write(updated);
        return new(success, message, updated);
    }

    private static void EnsureCreateAllowed(FirewallSnapshot snapshot, FirewallProfiles profiles)
    {
        if (!snapshot.CanCreate ||
            snapshot.Profiles.Any(p => profiles.HasFlag(p.Profile) && !p.Enabled))
            throw new InvalidOperationException("Для создания нужны права администратора, полная инвентаризация, разрешение локальной политики и включённые выбранные профили.");
    }

    private static bool IsSafePlan(FirewallRule r) => IsStoredRule(r) && File.Exists(r.Application) && r.Additional == "";

    // Проверка формы записи, не требует существования EXE для отката удалённой программы.
    internal static bool IsStoredRule(FirewallRule r) =>
        !string.IsNullOrWhiteSpace(r.Application) && Path.IsPathFullyQualified(r.Application) &&
        !r.Application.StartsWith(@"\\", StringComparison.Ordinal) &&
        !r.Application.Any(c => char.IsControl(c) || c is '*' or '?' or '"' or '%') &&
        string.Equals(Path.GetExtension(r.Application), ".exe", StringComparison.OrdinalIgnoreCase) &&
        Enum.IsDefined(r.Direction) && Enum.IsDefined(r.Action) && (int)r.Profiles is >= 1 and <= 7 &&
        r.Protocol is 6 or 17 or 256 && ValidPort(r.LocalPorts) && ValidPort(r.RemotePorts) &&
        (r.Protocol != 256 || (r.LocalPorts == "*" && r.RemotePorts == "*")) &&
        r.Enabled && r.Service == "" && r.LocalAddresses == "*" && r.RemoteAddresses == "*" &&
        string.Equals(r.InterfaceTypes, "All", StringComparison.OrdinalIgnoreCase) &&
        r.Interfaces == "" && !r.EdgeTraversal && r.Additional is not null;

    private static string ValidatePort(string value)
    {
        value = value.Trim();
        if (value.Length == 0 || value == "*") return "*";
        if (!int.TryParse(value, out int port) || port is < 1 or > 65535) throw new ArgumentException("Порт должен быть 1–65535 или *.");
        return port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
    private static bool ValidPort(string value) => value == "*" ||
        (int.TryParse(value, out int number) && number is >= 1 and <= 65535 && value == number.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static string Name(Guid id) => Prefix + id.ToString("N");
    private static string Marker(Guid id) => "PortSentinel:managed:v1:" + id.ToString("N");

    internal static bool IsManagedIdentity(FirewallRule rule, Guid? expected = null) =>
        rule.Name is not null && rule.Name.StartsWith(Prefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(rule.Name[Prefix.Length..], "N", out Guid id) && id != Guid.Empty &&
        (expected is null || expected.Value == id) && rule.Name == Name(id) &&
        rule.Group == Group && rule.Description == Marker(id);

    private static FirewallRule[] Named(FirewallSnapshot snapshot, string name) =>
        snapshot.Rules.Where(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();

    internal static bool SameRule(FirewallRule expected, FirewallRule actual) =>
        SameCore(expected, actual) && expected.Additional == actual.Additional;

    private static bool SameCore(FirewallRule a, FirewallRule b) =>
        a.Name == b.Name && a.Group == b.Group && a.Description == b.Description &&
        string.Equals(a.Application, b.Application, StringComparison.OrdinalIgnoreCase) &&
        a.Service == b.Service && a.Protocol == b.Protocol && a.Direction == b.Direction &&
        a.Action == b.Action && a.Profiles == b.Profiles && a.Enabled == b.Enabled &&
        a.LocalPorts == b.LocalPorts && a.RemotePorts == b.RemotePorts &&
        a.LocalAddresses == b.LocalAddresses && a.RemoteAddresses == b.RemoteAddresses &&
        string.Equals(a.InterfaceTypes, b.InterfaceTypes, StringComparison.OrdinalIgnoreCase) &&
        a.Interfaces == b.Interfaces && a.EdgeTraversal == b.EdgeTraversal;

    // Новый объект имеет только базовые ограничения. Дополнительные известные поля должны быть пустыми/default
    // (за исключением LocalUserOwner, задаваемого платформой). Невозможность прочитать поле фиксируем в readback.
    internal static bool MatchesNewRule(FirewallRule expected, FirewallRule actual)
    {
        if (!SameCore(expected, actual)) return false;
        if (actual.Additional == "") return true; // тестовый backend / новое правило без расширенного набора.
        string[] fields = actual.Additional.Split('|');
        return fields.Length == 8 && fields[0] is "" or "?" &&
            fields[2] is "" or "?" && fields[3] is "" or "?" && fields[4] is "" or "?" &&
            fields[5] is "" or "0" or "?" && fields[6] is "" or "0" or "?" && fields[7] == "";
    }
}

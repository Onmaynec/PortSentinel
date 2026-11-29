using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using PortSentinel.Models;

namespace PortSentinel.Services;

internal interface IFirewallBackend
{
    FirewallSnapshot Read();
    void Create(FirewallRule rule);
    bool RemoveExact(FirewallRule expected);
}

/// <summary>Windows Defender Firewall COM. Не вызывает shell, не изменяет глобальные политики.</summary>
internal sealed class WindowsFirewallBackend : IFirewallBackend
{
    private readonly object _gate = new();

    public FirewallSnapshot Read()
    {
        lock (_gate)
        {
            var profiles = new List<FirewallProfileStatus>();
            var rules = new List<FirewallRule>();
            var warnings = new List<string>();
            FirewallProfiles active = 0;
            int? modifyState = null;
            object? policyObject = null, rulesObject = null;
            try
            {
                policyObject = CreateCom("HNetCfg.FwPolicy2");
                dynamic policy = policyObject;
                active = (FirewallProfiles)(Convert.ToInt32(policy.CurrentProfileTypes) & 7);
                modifyState = Convert.ToInt32(policy.LocalPolicyModifyState);
                foreach (FirewallProfiles profile in new[] { FirewallProfiles.Domain, FirewallProfiles.Private, FirewallProfiles.Public })
                {
                    try
                    {
                        int value = (int)profile;
                        profiles.Add(new FirewallProfileStatus(profile, active.HasFlag(profile),
                            Convert.ToBoolean(policy.FirewallEnabled[value]),
                            Convert.ToBoolean(policy.BlockAllInboundTraffic[value]),
                            (FirewallAction)Convert.ToInt32(policy.DefaultInboundAction[value]),
                            (FirewallAction)Convert.ToInt32(policy.DefaultOutboundAction[value])));
                    }
                    catch (Exception ex) { warnings.Add($"Профиль {profile}: {ex.Message}"); }
                }

                rulesObject = policy.Rules;
                dynamic collection = rulesObject;
                int countBefore = Convert.ToInt32(collection.Count);
                int unreadable = 0;
                foreach (object item in (System.Collections.IEnumerable)rulesObject)
                {
                    try { rules.Add(ReadRule(item)); }
                    catch (Exception) { unreadable++; }
                    finally { Release(item); }
                }
                int countAfter = Convert.ToInt32(collection.Count);
                if (countBefore != countAfter || rules.Count + unreadable != countAfter)
                    warnings.Add($"Инвентаризация изменилась во время чтения ({countBefore} → {countAfter}); повторите снимок.");
                if (unreadable > 0) warnings.Add($"Не удалось прочитать правил: {unreadable}.");
            }
            catch (Exception ex) { warnings.Add($"Windows Firewall: {ex.Message}"); }
            finally { Release(rulesObject); Release(policyObject); }

            return new FirewallSnapshot(DateTimeOffset.UtcNow, active, profiles,
                rules.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
                IsElevated(), modifyState, warnings);
        }
    }

    public void Create(FirewallRule rule)
    {
        lock (_gate)
        {
            if (!ManagedFirewallService.IsManagedIdentity(rule))
                throw new InvalidOperationException("Не подтверждён идентификатор правила PortSentinel.");
            FirewallSnapshot before = Read();
            if (!before.CanCreate || before.Rules.Any(r => SameName(r.Name, rule.Name)) ||
                before.Profiles.Any(p => rule.Profiles.HasFlag(p.Profile) && !p.Enabled))
                throw new InvalidOperationException("Создание запрещено политикой, состоянием профиля или совпадением имени.");

            object? policyObject = null, rulesObject = null, ruleObject = null;
            try
            {
                policyObject = CreateCom("HNetCfg.FwPolicy2");
                dynamic policy = policyObject;
                rulesObject = policy.Rules;
                if (Convert.ToInt32(policy.LocalPolicyModifyState) != 0)
                    throw new InvalidOperationException("Локальная политика изменилась перед Add.");
                // Проверка непосредственно перед Add: API может заменить правило с тем же именем.
                if (FindNamed(rulesObject, rule.Name).Count != 0)
                    throw new InvalidOperationException("Имя уже используется. Правило не изменено.");
                ruleObject = CreateCom("HNetCfg.FWRule");
                dynamic value = ruleObject;
                value.Name = rule.Name;
                value.Grouping = rule.Group;
                value.Description = rule.Description;
                value.ApplicationName = rule.Application;
                value.Protocol = rule.Protocol;
                if (rule.Protocol is 6 or 17)
                {
                    value.LocalPorts = rule.LocalPorts;
                    value.RemotePorts = rule.RemotePorts;
                }
                value.LocalAddresses = rule.LocalAddresses;
                value.RemoteAddresses = rule.RemoteAddresses;
                value.Direction = (int)rule.Direction;
                value.Action = (int)rule.Action;
                value.Profiles = (int)rule.Profiles;
                value.InterfaceTypes = "All";
                value.EdgeTraversal = false;
                value.Enabled = true;
                // Сначала проверяем ещё не добавленный COM-объект.
                if (!ManagedFirewallService.MatchesNewRule(rule, ReadRule(ruleObject)))
                    throw new InvalidOperationException("Windows не подтвердила параметры нового правила до добавления.");
                // Настройки задаются на новом объекте, а не на существующем правиле.
                if (Convert.ToInt32(policy.LocalPolicyModifyState) != 0)
                    throw new InvalidOperationException("Локальная политика изменилась перед Add.");
                foreach (FirewallProfiles profile in new[] { FirewallProfiles.Domain, FirewallProfiles.Private, FirewallProfiles.Public })
                    if (rule.Profiles.HasFlag(profile) && !Convert.ToBoolean(policy.FirewallEnabled[(int)profile]))
                        throw new InvalidOperationException("Выбранный профиль отключён перед Add.");
                if (FindNamed(rulesObject, rule.Name).Count != 0)
                    throw new InvalidOperationException("Имя уже используется перед Add.");
                dynamic rules = rulesObject;
                rules.Add(value);
            }
            finally { Release(ruleObject); Release(rulesObject); Release(policyObject); }
        }
    }

    public bool RemoveExact(FirewallRule expected)
    {
        lock (_gate)
        {
            if (!IsElevated() || !ManagedFirewallService.IsManagedIdentity(expected)) return false;
            object? policyObject = null, rulesObject = null;
            try
            {
                policyObject = CreateCom("HNetCfg.FwPolicy2");
                dynamic policy = policyObject;
                rulesObject = policy.Rules;
                List<FirewallRule> matches = FindNamed(rulesObject, expected.Name);
                if (matches.Count != 1 || !ManagedFirewallService.SameRule(expected, matches[0]))
                    return false;
                if (Convert.ToInt32(policy.LocalPolicyModifyState) != 0) return false;
                dynamic rules = rulesObject;
                rules.Remove(expected.Name);
                return FindNamed(rulesObject, expected.Name).Count == 0;
            }
            finally { Release(rulesObject); Release(policyObject); }
        }
    }

    private static List<FirewallRule> FindNamed(object rules, string name)
    {
        var matches = new List<FirewallRule>();
        foreach (object item in (System.Collections.IEnumerable)rules)
        {
            try
            {
                dynamic value = item;
                if (SameName(Convert.ToString(value.Name) ?? "", name)) matches.Add(ReadRule(item));
            }
            finally { Release(item); }
        }
        return matches;
    }

    private static FirewallRule ReadRule(object item)
    {
        dynamic r = item;
        int protocol = Convert.ToInt32(r.Protocol);
        // Ports/ICMP setters/getters имеют разные ограничения для разных протоколов.
        string localPorts = protocol is 6 or 17 ? Scope((string?)r.LocalPorts) : "*";
        string remotePorts = protocol is 6 or 17 ? Scope((string?)r.RemotePorts) : "*";
        string interfaces = ReadInterfaces(r.Interfaces);
        string advanced = string.Join("|", new[]
        {
            Optional(() => (string?)r.LocalAppPackageId),
            Optional(() => (string?)r.LocalUserOwner),
            Optional(() => (string?)r.LocalUserAuthorizedList),
            Optional(() => (string?)r.RemoteUserAuthorizedList),
            Optional(() => (string?)r.RemoteMachineAuthorizedList),
            Optional(() => Convert.ToString((int)r.SecureFlags, CultureInfo.InvariantCulture)),
            Optional(() => Convert.ToString((int)r.EdgeTraversalOptions, CultureInfo.InvariantCulture)),
            protocol is 1 or 58 ? Optional(() => (string?)r.IcmpTypesAndCodes) : ""
        });
        // Не смешиваем отсутствующий или недоступный дополнительный атрибут с обычным wildcard.
        return new FirewallRule((string?)r.Name ?? "", (string?)r.Grouping ?? "", (string?)r.Description ?? "",
            (string?)r.ApplicationName ?? "", (string?)r.ServiceName ?? "", protocol,
            (FirewallDirection)Convert.ToInt32(r.Direction), (FirewallAction)Convert.ToInt32(r.Action),
            (FirewallProfiles)(Convert.ToInt32(r.Profiles) & 7), Convert.ToBoolean(r.Enabled), localPorts, remotePorts,
            Scope((string?)r.LocalAddresses), Scope((string?)r.RemoteAddresses),
            (string?)r.InterfaceTypes ?? "", interfaces, Convert.ToBoolean(r.EdgeTraversal), advanced);
    }

    private static string ReadInterfaces(object? value) => value is Array array
        ? string.Join(",", array.Cast<object>().Select(v => Convert.ToString(v)).OrderBy(v => v, StringComparer.OrdinalIgnoreCase))
        : Convert.ToString(value) ?? "";

    private static string Optional(Func<string?> read)
    {
        try { return read() ?? ""; }
        catch (Exception) { return "?"; }
    }

    private static string Scope(string? value) => string.IsNullOrWhiteSpace(value) ? "*" : value.Trim();
    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static object CreateCom(string progId)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows Firewall доступен только в Windows.");
        Type type = Type.GetTypeFromProgID(progId, throwOnError: true)!;
        return Activator.CreateInstance(type) ?? throw new InvalidOperationException("COM-объект недоступен.");
    }
    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }
    private static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }
}

using System.Net;
using PortSentinel.Models;

namespace PortSentinel.Services;

/// <summary>Сопоставление метаданных, не симуляция или итоговая оценка WFP.</summary>
internal static class FirewallCorrelationService
{
    public static IReadOnlyList<FirewallCandidate> Correlate(NetworkEntry entry, FirewallSnapshot snapshot)
    {
        var result = new List<FirewallCandidate>();
        int protocol = entry.Protocol.StartsWith("TCP", StringComparison.OrdinalIgnoreCase) ? 6 :
            entry.Protocol.StartsWith("UDP", StringComparison.OrdinalIgnoreCase) ? 17 : 0;
        foreach (FirewallRule rule in snapshot.Rules)
        {
            if (!rule.Enabled || (rule.Profiles & snapshot.ActiveProfiles) == 0 ||
                (rule.Protocol != 256 && rule.Protocol != protocol) ||
                (entry.IsListener && rule.Direction != FirewallDirection.Inbound)) continue;
            var limitations = new List<string> { "Фактическое действие WFP не установлено; политика, приоритет и stateful-фильтрация не моделируются." };
            if (!string.IsNullOrWhiteSpace(rule.Application) && rule.Application != "*")
            {
                if (string.IsNullOrWhiteSpace(entry.ExecutablePath))
                    limitations.Add("Путь процесса неизвестен.");
                else if (!SameApplication(rule.Application, entry.ExecutablePath)) continue;
            }
            if (!MatchPorts(rule.LocalPorts, entry.LocalPort, limitations) ||
                !MatchPorts(rule.RemotePorts, entry.RemotePort, limitations) ||
                !MatchAddresses(rule.LocalAddresses, entry.LocalAddress, limitations) ||
                !MatchAddresses(rule.RemoteAddresses, entry.RemoteAddress, limitations)) continue;
            if (!string.IsNullOrWhiteSpace(rule.Service))
                limitations.Add("Сопоставление службы не выполняется.");
            if (!entry.IsListener)
                limitations.Add("Направление установленного соединения не определено.");
            if (rule.InterfaceTypes != "All" || rule.Interfaces.Length != 0)
                limitations.Add("Интерфейсные ограничения не проверены.");
            if (rule.Additional.Length != 0 || rule.EdgeTraversal)
                limitations.Add("Дополнительные условия правила не оценены.");
            if (!snapshot.Complete) limitations.Add("Инвентаризация неполная.");
            if (snapshot.Profiles.Any(p => p.Active && rule.Profiles.HasFlag(p.Profile) && !p.Enabled))
                limitations.Add("Для подходящего активного профиля firewall отключён.");
            result.Add(new FirewallCandidate(rule,
                "Совместимые протокол, профиль, доступные адреса/порты и приложение.",
                string.Join(" ", limitations)));
        }
        return result.OrderByDescending(x => x.Rule.Action == FirewallAction.Block)
            .ThenBy(x => x.Rule.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static bool SameApplication(string a, string b) =>
        string.Equals(Environment.ExpandEnvironmentVariables(a).Trim('"'),
            Environment.ExpandEnvironmentVariables(b).Trim('"'), StringComparison.OrdinalIgnoreCase);

    private static bool MatchPorts(string scope, int port, List<string> limitations)
    {
        if (scope == "*") return true;
        if (port <= 0) { limitations.Add("Порт неизвестен."); return true; }
        bool unknown = false;
        foreach (string term in scope.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(term, out int single)) { if (single == port) return true; continue; }
            string[] bounds = term.Split('-');
            if (bounds.Length == 2 && int.TryParse(bounds[0], out int from) && int.TryParse(bounds[1], out int to))
            { if (port >= from && port <= to) return true; continue; }
            unknown = true;
        }
        if (unknown) limitations.Add("Специальные значения портов не оценены.");
        return unknown;
    }

    private static bool MatchAddresses(string scope, string address, List<string> limitations)
    {
        if (scope == "*") return true;
        if (!IPAddress.TryParse(address, out IPAddress? ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        { limitations.Add("Адрес неизвестен или wildcard listener."); return true; }
        bool unknown = false;
        foreach (string term in scope.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (IPAddress.TryParse(term, out IPAddress? exact)) { if (ip.Equals(exact)) return true; continue; }
            // CIDR/ranges/LocalSubnet/динамические токены остаются неопределёнными.
            unknown = true;
        }
        if (unknown) limitations.Add("Подсети, диапазоны и динамические адреса не оценены.");
        return unknown;
    }
}

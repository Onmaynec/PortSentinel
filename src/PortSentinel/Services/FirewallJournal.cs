using System.Text.Json;
using System.Security.Cryptography;
using PortSentinel.Models;

namespace PortSentinel.Services;

/// <summary>Журнал намерения до системной операции. Один файл на правило; atomic replace и межпроцессная блокировка.</summary>
internal sealed class FirewallJournal(string directory)
{
    private readonly string _directory = Path.GetFullPath(directory);
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public IDisposable Lock()
    {
        Directory.CreateDirectory(_directory);
        return new FileStream(Path.Combine(_directory, "journal.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }

    // Диагностика сохраняет доступ к корректным записям, но любая ошибка блокирует запись.
    public FirewallJournalScan Scan()
    {
        var records = new List<ManagedFirewallRecord>();
        var errors = new List<string>();
        var temporary = new List<string>();
        if (!Directory.Exists(_directory)) return new(records, errors, temporary);
        try
        {
            foreach (string path in Directory.EnumerateFiles(_directory))
            {
                string name = Path.GetFileName(path);
                if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) { temporary.Add(name); continue; }
                if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    var root = document.RootElement;
                    Require(root, "Id", "Rule", "CreatedAt", "ExpiresAt", "InstanceId", "State", "Verified", "History");
                    Require(root.GetProperty("Rule"), "Name", "Group", "Description", "Application", "Service",
                        "Protocol", "Direction", "Action", "Profiles", "Enabled", "LocalPorts", "RemotePorts",
                        "LocalAddresses", "RemoteAddresses", "InterfaceTypes", "Interfaces", "EdgeTraversal", "Additional");
                    foreach (var entry in root.GetProperty("History").EnumerateArray())
                        Require(entry, "At", "Operation", "Message");
                    var record = root.Deserialize<ManagedFirewallRecord>(Options)
                        ?? throw new InvalidDataException("Пустая запись.");
                    Validate(record);
                    if (name != record.Id.ToString("N") + ".json")
                        throw new InvalidDataException("Имя файла не соответствует ID.");
                    records.Add(record);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
                    or InvalidOperationException or ArgumentException or KeyNotFoundException)
                { errors.Add($"{name}: {ex.Message}"); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { errors.Add($"Журнал недоступен: {ex.Message}"); }
        return new(records.OrderByDescending(r => r.CreatedAt).ToArray(), errors.ToArray(), temporary.ToArray());
    }

    private static void Require(JsonElement element, params string[] properties)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Ожидался объект JSON.");
        var names = element.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
            properties.Any(p => !element.TryGetProperty(p, out _)))
            throw new InvalidDataException("Отсутствуют обязательные поля или есть дубликаты.");
    }

    private static void Validate(ManagedFirewallRecord record)
    {
        var r = record.Rule;
        if (r is null || r.Name is null || !ManagedFirewallService.IsManagedIdentity(r, record.Id) ||
            record.InstanceId == Guid.Empty || record.CreatedAt == default ||
            (record.ExpiresAt.HasValue && (record.ExpiresAt <= record.CreatedAt ||
                record.ExpiresAt - record.CreatedAt > TimeSpan.FromHours(24))) ||
            !Enum.IsDefined(record.State) ||
            ((record.State is ManagedRuleState.Applied or ManagedRuleState.PendingRemove) && !record.Verified) ||
            record.History is null || record.History.Count == 0 ||
            record.History.Any(e => e is null || e.At == default || string.IsNullOrWhiteSpace(e.Operation) || e.Message is null) ||
            !ManagedFirewallService.IsStoredRule(r))
            throw new InvalidDataException("Некорректные поля записи; изменения запрещены.");
    }

    public IReadOnlyList<ManagedFirewallRecord> Read()
    {
        var scan = Scan();
        if (!scan.Complete) throw new InvalidDataException(string.Join("; ", scan.Errors));
        return scan.Records;
    }

    public static string Revision(ManagedFirewallRecord record) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(record, Options)));

    public void Write(ManagedFirewallRecord record)
    {
        Validate(record);
        Directory.CreateDirectory(_directory);
        string path = Path.Combine(_directory, record.Id.ToString("N") + ".json");
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, record, Options);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }
}

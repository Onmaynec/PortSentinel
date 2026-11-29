using System.Text.Json;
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

    public IReadOnlyList<ManagedFirewallRecord> Read()
    {
        if (!Directory.Exists(_directory)) return [];
        return Directory.EnumerateFiles(_directory, "*.json")
            .Select(path =>
            {
                var record = JsonSerializer.Deserialize<ManagedFirewallRecord>(File.ReadAllText(path), Options)
                    ?? throw new InvalidDataException("Пустая запись журнала.");
                if (Path.GetFileName(path) != record.Id.ToString("N") + ".json" ||
                    record.Rule is null || record.History is null ||
                    !ManagedFirewallService.IsManagedIdentity(record.Rule, record.Id) ||
                    !Enum.IsDefined(record.State))
                    throw new InvalidDataException($"Некорректная запись {Path.GetFileName(path)}. Изменения запрещены.");
                return record;
            }).OrderByDescending(r => r.CreatedAt).ToArray();
    }

    public void Write(ManagedFirewallRecord record)
    {
        if (!ManagedFirewallService.IsManagedIdentity(record.Rule, record.Id))
            throw new InvalidDataException("Запись не соответствует идентификатору PortSentinel.");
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

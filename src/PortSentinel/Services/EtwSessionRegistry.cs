using System.Diagnostics;
using System.Text.Json;

namespace PortSentinel.Services;

/// <summary>Локальное подтверждение создания сессии. Одного префикса недостаточно.</summary>
internal sealed class EtwSessionRegistry(string dataDirectory)
{
    private readonly string _directory = Path.Combine(dataDirectory, "etw-sessions");
    internal sealed record Owner(string Name, int Pid, long StartTicks, Guid InstanceId);
    private static readonly Guid InstanceId = Guid.NewGuid();

    public static Owner CreateOwner()
    {
        using var process = Process.GetCurrentProcess();
        long ticks = process.StartTime.ToUniversalTime().Ticks;
        return new Owner($"PortSentinel-{process.Id}-{ticks}-{InstanceId:N}-{Guid.NewGuid():N}",
            process.Id, ticks, InstanceId);
    }

    public void Register(Owner owner)
    {
        Directory.CreateDirectory(_directory);
        string path = GetPath(owner.Name) ?? throw new InvalidDataException("Некорректное имя ETW-сессии.");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, owner);
        stream.Flush(flushToDisk: true);
    }

    public Owner? Read(string name)
    {
        try
        {
            string? path = GetPath(name);
            if (path is null) return null;
            var owner = JsonSerializer.Deserialize<Owner>(File.ReadAllText(path));
            if (owner is null || !string.Equals(owner.Name, name, StringComparison.Ordinal) ||
                !name.StartsWith($"PortSentinel-{owner.Pid}-{owner.StartTicks}-{owner.InstanceId:N}-", StringComparison.Ordinal))
                return null;
            return owner;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public bool IsOrphan(string name) => Read(name) is { } owner && IsOwnerGone(owner);

    internal static bool IsOwnerGone(Owner owner)
    {
        try
        {
            using var process = Process.GetProcessById(owner.Pid);
            // PID мог быть повторно использован; неопределённость трактуется как активный владелец.
            return process.HasExited || process.StartTime.ToUniversalTime().Ticks != owner.StartTicks;
        }
        catch (ArgumentException) { return true; }
        catch (Exception) { return false; }
    }

    public void Forget(string name)
    {
        try
        {
            string? path = GetPath(name);
            if (path is not null) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private string? GetPath(string name)
    {
        string[] parts = name.Split('-');
        if (parts.Length != 5 || parts[0] != "PortSentinel" ||
            !int.TryParse(parts[1], out int pid) || pid <= 0 ||
            !long.TryParse(parts[2], out long ticks) || ticks <= 0 ||
            !Guid.TryParseExact(parts[3], "N", out _) || !Guid.TryParseExact(parts[4], "N", out _))
            return null;
        // Канонические числа/Guid исключают неоднозначные имена и пути.
        if (parts[1] != pid.ToString() || parts[2] != ticks.ToString()) return null;
        return Path.Combine(_directory, name + ".json");
    }
}

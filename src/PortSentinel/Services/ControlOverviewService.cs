using PortSentinel.Models;

namespace PortSentinel.Services;

internal sealed record OverviewPart(string Name, string Summary, string? Error = null);
internal sealed record ControlOverview(DateTimeOffset CapturedAt, IReadOnlyList<OverviewPart> Parts)
{
    public bool Complete => Parts.All(p => p.Error is null);
}

// Каждая часть читается независимо. Никаких захватов ETW, правил, экспорта или удаления.
internal sealed class ControlOverviewService(
    Func<CancellationToken, Task<IReadOnlyList<NetworkEntry>>> network,
    Func<EtwSessionInventory> etw,
    Func<FirewallHealthReport> firewall,
    Func<CancellationToken, Task<IReadOnlyList<SessionSummary>>> sessions,
    Func<CancellationToken, Task<IReadOnlyList<TelemetryCaptureSummary>>> captures)
{
    public async Task<ControlOverview> ReadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var parts = await Task.WhenAll(
            Read("Сеть", async () =>
            {
                var list = await network(token);
                return new OverviewPart("Сеть", $"Записей {list.Count} | слушателей {list.Count(e => e.IsListener)} | внешних {list.Count(e => e.IsExternal)} | PID {list.Select(e => e.ProcessId).Distinct().Count()}");
            }, token),
            Read("ETW", () =>
            {
                var inventory = etw();
                return Task.FromResult(inventory.Success
                    ? new OverviewPart("ETW", $"Активных {inventory.ActiveCount} | своих {inventory.PortSentinelCount} | чужих {inventory.ForeignCount}")
                    : new OverviewPart("ETW", "Инвентаризация недоступна", inventory.Error ?? "Неизвестная ошибка"));
            }, token),
            Read("Firewall", () =>
            {
                var health = firewall();
                var snapshot = health.Snapshot;
                string summary = $"Профили {snapshot.ActiveProfiles} | правил {snapshot.Rules.Count} | журнал {health.Journal.Records.Count} | истекло {health.Rules.Count(r => r.Expired)}";
                return Task.FromResult(new OverviewPart("Firewall", summary,
                    !health.Complete ? string.Join("; ", health.Journal.Errors.Concat(snapshot.Warnings)) :
                    !snapshot.CanModify ? health.Policy : null));
            }, token),
            Read("Сессии", async () =>
            {
                var list = await sessions(token);
                var item = list.FirstOrDefault();
                return new OverviewPart("Сессии", item is null ? "Архив пуст" :
                    $"#{item.Id} · {item.Name} · {item.EntryCount} записей · {item.EndedAt.ToLocalTime():g}");
            }, token),
            Read("Телеметрия", async () =>
            {
                var list = await captures(token);
                var item = list.FirstOrDefault();
                return new OverviewPart("Телеметрия", item is null ? "Архив пуст" :
                    $"#{item.Id} · {item.Mode} · {item.EventCount} событий · {item.EndedAt.ToLocalTime():g}");
            }, token));
        token.ThrowIfCancellationRequested();
        return new ControlOverview(DateTimeOffset.Now, parts);
    }

    private static Task<OverviewPart> Read(string name, Func<Task<OverviewPart>> read, CancellationToken token) =>
        Task.Run(async () =>
        {
            try { return await read(); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { return new OverviewPart(name, "Недоступно", ex.Message); }
        }, token);
}

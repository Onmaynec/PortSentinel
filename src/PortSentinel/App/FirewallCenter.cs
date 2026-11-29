using System.Text.Json;
using PortSentinel.Models;
using PortSentinel.Services;
using PortSentinel.UI;

namespace PortSentinel.App;

internal sealed class FirewallCenter(Terminal terminal, ManagedFirewallService firewall,
    NetworkSnapshotService network, string reportsDirectory)
{
    private const string Limits = "Совпадения — кандидаты, а не итоговое решение WFP. GPO/IPsec, порядок правил, интерфейсы и состояние соединения могут влиять на результат.";

    public async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            terminal.Clear();
            terminal.Rule("FIREWALL CENTER");
            terminal.WriteLine("  Просмотр политик Windows и управление собственными правилами", ConsoleColor.White);
            terminal.WriteLine("  " + Safe(firewall.MaintenanceStatus), ConsoleColor.DarkGray);
            terminal.WriteLine("  [1] Профили и правила Windows");
            terminal.WriteLine("  [2] Сопоставление с сетевыми соединениями");
            terminal.WriteLine("  [3] Создать правило для приложения (предварительный план)");
            terminal.WriteLine("  [4] Журнал, статус и откат своих правил");
            terminal.WriteLine("  [5] Экспорт инвентаризации JSON");
            terminal.WriteLine("  [6] Диагностика и восстановление журнала");
            terminal.WriteLine("  Q / Esc — назад");
            var key = Console.ReadKey(true).Key;
            try
            {
                switch (key)
                {
                    case ConsoleKey.D1: case ConsoleKey.NumPad1:
                        await ShowInventoryAsync(token); break;
                    case ConsoleKey.D2: case ConsoleKey.NumPad2:
                        await ShowCorrelationAsync(token); break;
                    case ConsoleKey.D3: case ConsoleKey.NumPad3:
                        await CreateAsync(token); break;
                    case ConsoleKey.D4: case ConsoleKey.NumPad4:
                        await ShowJournalAsync(token); break;
                    case ConsoleKey.D5: case ConsoleKey.NumPad5:
                        await ExportAsync(token); break;
                    case ConsoleKey.D6: case ConsoleKey.NumPad6:
                        await ShowHealthAsync(token); break;
                    case ConsoleKey.Q: case ConsoleKey.Escape: return;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) { Message("Операция не выполнена", ex.Message, ConsoleColor.Yellow); }
        }
    }

    private Task<FirewallSnapshot> SnapshotAsync(CancellationToken token) =>
        terminal.RunWithSpinnerAsync("Чтение Windows Firewall", Task.Run(firewall.Inspect, token));

    internal async Task ShowInventoryAsync(CancellationToken token)
    {
        var snapshot = await SnapshotAsync(token);
        terminal.Clear();
        terminal.Rule("ПРОФИЛИ");
        foreach (var profile in snapshot.Profiles)
        {
            terminal.WriteLine($"  {profile.Profile}: {(profile.Active ? "активен" : "не активен")}; firewall={(profile.Enabled ? "включён" : "выключен")}");
            terminal.WriteLine($"    Входящие по умолчанию: {profile.DefaultInbound}; исходящие: {profile.DefaultOutbound}; блок всех входящих: {profile.BlockAllInbound}");
        }
        terminal.WriteLine($"  Правил: {snapshot.Rules.Count}; администратор: {snapshot.Elevated}; состояние локальной политики: {snapshot.ModifyState?.ToString() ?? "неизвестно"}");
        terminal.WriteLine("  " + ManagedFirewallService.PolicyStatus(snapshot));
        foreach (string warning in snapshot.Warnings) terminal.WriteLine("  Внимание: " + Safe(warning), ConsoleColor.Yellow);
        terminal.WriteLine("  Поиск по имени, приложению, группе (пусто — все правила):");
        string filter = Console.ReadLine() ?? "";
        var rules = snapshot.Rules.Where(r => r.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            r.Application.Contains(filter, StringComparison.OrdinalIgnoreCase) || r.Group.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        while (!token.IsCancellationRequested)
        {
            var selected = Choose("ПРАВИЛА WINDOWS (только чтение)", rules, r =>
                $"[{(r.Enabled ? "+" : "-")}] {r.Direction}/{r.Action} {r.ProtocolLabel} {r.Name}");
            if (selected is null) return;
            terminal.Clear();
            terminal.Rule("СВОЙСТВА ПРАВИЛА");
            ShowRule(selected);
            Back();
        }
    }

    internal async Task ShowCorrelationAsync(CancellationToken token)
    {
        var snapshot = await SnapshotAsync(token);
        var entries = await terminal.RunWithSpinnerAsync("Снимок сетевых соединений", network.CaptureAsync(token));
        var selected = Choose("СОЕДИНЕНИЯ (выберите строку)", entries, e =>
            $"{e.Protocol}  {e.ProcessName} ({e.ProcessId})  {e.LocalEndpoint} → {e.RemoteEndpoint}");
        if (selected is null) return;
        var candidates = FirewallCorrelationService.Correlate(selected, snapshot);
        terminal.Clear();
        terminal.Rule("СОПОСТАВЛЕНИЕ");
        terminal.WriteLine($"  {Safe(selected.ProcessName)} • {Safe(selected.LocalEndpoint)} → {Safe(selected.RemoteEndpoint)}");
        terminal.WriteLine($"  Кандидатов: {candidates.Count}");
        terminal.WriteLine("  " + Limits, ConsoleColor.Yellow);
        Back();
        while (!token.IsCancellationRequested)
        {
            var candidate = Choose("КАНДИДАТЫ (не вердикт)", candidates,
                c => $"{c.Rule.Action}/{c.Rule.Direction}: {c.Rule.Name}");
            if (candidate is null) return;
            terminal.Clear();
            ShowRule(candidate.Rule);
            terminal.WriteLine("  " + candidate.Evidence);
            terminal.WriteLine("  " + candidate.Limitations, ConsoleColor.Yellow);
            Back();
        }
    }

    internal async Task CreateAsync(CancellationToken token)
    {
        terminal.Clear();
        terminal.Rule("НОВОЕ УПРАВЛЯЕМОЕ ПРАВИЛО");
        terminal.WriteLine("  Для отмены оставьте путь пустым.");
        terminal.WriteLine("  Полный локальный путь EXE:");
        string app = (Console.ReadLine() ?? "").Trim().Trim('"');
        if (app.Length == 0) return;
        var direction = Prompt("Направление: [I] входящее, [O] исходящее", "I", "O");
        if (direction is null) return;
        var action = Prompt("Действие: [B] блокировать, [A] разрешить", "B", "A");
        if (action is null) return;
        terminal.WriteLine("  Профили — маска 1=Domain, 2=Private, 4=Public; сумма (1–7):");
        if (!int.TryParse(Console.ReadLine(), out int profiles) || profiles is < 1 or > 7) return;
        var protocol = Prompt("Протокол: [T] TCP, [U] UDP, [A] Any", "T", "U", "A");
        if (protocol is null) return;
        string local = "*", remote = "*";
        if (protocol != "A")
        {
            terminal.WriteLine("  Локальный порт (1–65535 или *):"); local = Console.ReadLine() ?? "";
            terminal.WriteLine("  Удалённый порт (1–65535 или *):"); remote = Console.ReadLine() ?? "";
        }
        terminal.WriteLine("  Срок в минутах (0 — постоянное; 1–1440 — временное):");
        if (!int.TryParse(Console.ReadLine(), out int minutes) || minutes is < 0 or > 1440) return;

        var plan = await terminal.RunWithSpinnerAsync("Подготовка плана (без изменений)", Task.Run(() => firewall.PlanCreate(app,
            direction == "I" ? FirewallDirection.Inbound : FirewallDirection.Outbound,
            action == "B" ? FirewallAction.Block : FirewallAction.Allow, (FirewallProfiles)profiles,
            protocol == "T" ? 6 : protocol == "U" ? 17 : 256,
            local, remote, minutes == 0 ? null : TimeSpan.FromMinutes(minutes)), token));
        terminal.Clear();
        terminal.Rule("DRY RUN — НОВОЕ ПРАВИЛО");
        ShowRule(plan.Rule);
        terminal.WriteLine($"  Срок: {plan.ExpiresAt?.ToLocalTime().ToString("O") ?? "постоянное"}");
        terminal.WriteLine("  Будет добавлено только это правило. Существующие правила и политики не меняются.");
        terminal.WriteLine("  Allow может открыть сетевой доступ; Block может нарушить работу приложения.", ConsoleColor.Yellow);
        if (minutes > 0) terminal.WriteLine("  Удаление по сроку работает при запущенном PortSentinel; при штатном выходе — досрочно; после сбоя — проверка при следующем запуске. До очистки правило остаётся в Windows.", ConsoleColor.Yellow);
        terminal.WriteLine("  План действителен не более 5 минут. Введите Y для выполнения; остальное — отмена.", ConsoleColor.Yellow);
        if (!string.Equals(Console.ReadLine()?.Trim(), "Y", StringComparison.OrdinalIgnoreCase)) return;
        token.ThrowIfCancellationRequested();
        var result = await terminal.RunWithSpinnerAsync("Применение подтверждённого плана",
            Task.Run(() => firewall.Apply(plan, plan.Confirmation), token));
        Message("Результат", result.Message, result.Success ? ConsoleColor.Green : ConsoleColor.Yellow);
    }

    internal async Task ShowJournalAsync(CancellationToken token)
    {
        var records = await terminal.RunWithSpinnerAsync("Чтение журнала", Task.Run(firewall.Journal, token));
        var selected = Choose("ЖУРНАЛ УПРАВЛЯЕМЫХ ПРАВИЛ", records,
            r => $"{r.State} {r.Rule.Action}/{r.Rule.Direction} {Path.GetFileName(r.Rule.Application)} {r.Id:N}");
        if (selected is null) return;
        terminal.Clear();
        terminal.Rule("ЗАПИСЬ ЖУРНАЛА");
        ShowRule(selected.Rule);
        terminal.WriteLine($"  Состояние: {selected.State}; создано: {selected.CreatedAt.ToLocalTime():O}; истечение: {selected.ExpiresAt?.ToLocalTime().ToString("O") ?? "нет"}");
        foreach (var audit in selected.History.TakeLast(12))
            terminal.WriteLine($"  {audit.At.ToLocalTime():O} {Safe(audit.Operation)} — {Safe(audit.Message)}");
        if (selected.State == ManagedRuleState.Removed) { Back(); return; }
        terminal.WriteLine("  R — предварительный просмотр отката, любая другая клавиша — назад");
        if (Console.ReadKey(true).Key != ConsoleKey.R) return;
        var plan = firewall.PlanRollback(selected.Id);
        terminal.Clear();
        terminal.Rule("DRY RUN — ОТКАТ");
        ShowRule(plan.Rule);
        terminal.WriteLine("  Удаляется только неизменённое правило из локального журнала; при конфликте ничего не меняется.");
        terminal.WriteLine("  План действителен 5 минут в этом экземпляре. Введите Y для подтверждения:");
        if (!string.Equals(Console.ReadLine()?.Trim(), "Y", StringComparison.OrdinalIgnoreCase)) return;
        token.ThrowIfCancellationRequested();
        var result = await terminal.RunWithSpinnerAsync("Проверка и откат", Task.Run(() => firewall.Rollback(plan, plan.Confirmation), token));
        Message("Результат", result.Message, result.Success ? ConsoleColor.Green : ConsoleColor.Yellow);
    }

    internal async Task ShowHealthAsync(CancellationToken token)
    {
        var health = await terminal.RunWithSpinnerAsync("Диагностика правил и журнала", Task.Run(firewall.Diagnose, token));
        terminal.Clear();
        terminal.Rule("СОСТОЯНИЕ БРАНДМАУЭРА");
        terminal.WriteLine("  " + Safe(health.Policy));
        terminal.WriteLine($"  Снимок: {health.CapturedAt.ToLocalTime():O}; полный: {health.Complete}");
        terminal.WriteLine($"  Записи: {health.Journal.Records.Count}; ошибки: {health.Journal.Errors.Count}; незавершённые файлы: {health.Journal.TemporaryFiles.Count}");
        foreach (var group in health.Rules.GroupBy(r => r.Observed))
            terminal.WriteLine($"  {group.Key}: {group.Count()}, истёкших: {group.Count(r => r.Expired)}");
        foreach (var error in health.Journal.Errors.Take(6).Concat(health.Snapshot.Warnings.Take(6)))
            terminal.WriteLine("  " + Safe(error), ConsoleColor.Yellow);
        terminal.WriteLine("  [1] Подробности правил   [2] Экспорт диагностики JSON");
        terminal.WriteLine("  [3] Восстановить состояния незавершённых операций (только журнал)");
        terminal.WriteLine("  Любая другая клавиша — назад");
        switch (Console.ReadKey(true).Key)
        {
            case ConsoleKey.D1: case ConsoleKey.NumPad1:
                var selected = Choose("СОСТОЯНИЕ ПРАВИЛ", health.Rules,
                    r => $"{r.Observed}/{r.JournalState} {(r.Expired ? "ИСТЁК" : "")} {r.Name}");
                if (selected is not null) Message("Диагностика", selected.Name + ": " + selected.Detail, ConsoleColor.White);
                break;
            case ConsoleKey.D2: case ConsoleKey.NumPad2:
                string file = Path.Combine(reportsDirectory, $"firewall-health-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
                await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { schemaVersion = 1, health },
                    new JsonSerializerOptions { WriteIndented = true }), token);
                Message("Экспорт", file, ConsoleColor.Green);
                break;
            case ConsoleKey.D3: case ConsoleKey.NumPad3:
                terminal.WriteLine("  Повторная проверка обновит только подтверждаемые записи журнала. Правила Windows не меняются. Введите Y:");
                if (!string.Equals(Console.ReadLine()?.Trim(), "Y", StringComparison.OrdinalIgnoreCase)) return;
                var result = await terminal.RunWithSpinnerAsync("Сверка журнала", Task.Run(firewall.ReconcilePending, token));
                terminal.Clear(); terminal.Rule("ВОССТАНОВЛЕНИЕ");
                terminal.WriteLine($"  Уточнено: {result.Updated}; отложено: {result.Deferred}");
                foreach (var message in result.Messages.Take(10)) terminal.WriteLine("  " + Safe(message), ConsoleColor.Yellow);
                Back();
                break;
        }
    }

    internal async Task ExportAsync(CancellationToken token)
    {
        var snapshot = await SnapshotAsync(token);
        string file = Path.Combine(reportsDirectory, $"firewall-inventory-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { schemaVersion = 1, snapshot, limitations = Limits },
            new JsonSerializerOptions { WriteIndented = true }), token);
        Message("Экспорт", file, ConsoleColor.Green);
    }

    private T? Choose<T>(string title, IReadOnlyList<T> items, Func<T, string> format) where T : class
    {
        if (items.Count == 0) { Message(title, "Нет данных.", ConsoleColor.Yellow); return null; }
        int page = 0, size = Math.Clamp(terminal.Height - 10, 5, 18);
        while (true)
        {
            terminal.Clear();
            terminal.Rule(title);
            int pages = (items.Count + size - 1) / size;
            terminal.WriteLine($"  Всего: {items.Count}; страница {page + 1}/{pages}");
            var rows = items.Skip(page * size).Take(size).ToArray();
            for (int i = 0; i < rows.Length; i++)
                terminal.WriteLine($"  {i + 1,2}. " + Terminal.PadOrTrim(Safe(format(rows[i])), terminal.Width - 8));
            terminal.WriteLine("  Номер — выбрать, N/P — следующая/предыдущая, Q — назад");
            string command = (Console.ReadLine() ?? "Q").Trim().ToUpperInvariant();
            if (command == "Q" || command.Length == 0) return null;
            if (command == "N") page = Math.Min(page + 1, pages - 1);
            else if (command == "P") page = Math.Max(0, page - 1);
            else if (int.TryParse(command, out int index) && index >= 1 && index <= rows.Length) return rows[index - 1];
        }
    }

    private void ShowRule(FirewallRule r)
    {
        foreach (string line in new[]
        {
            $"Имя: {r.Name}", $"Группа: {r.Group}", $"Описание: {r.Description}",
            $"Приложение: {r.Application}", $"Служба: {r.Service}",
            $"Действие: {r.Action}; направление: {r.Direction}; профиль: {r.Profiles}; включено: {r.Enabled}",
            $"Протокол: {r.ProtocolLabel}; локальный порт: {r.LocalPorts}; удалённый порт: {r.RemotePorts}",
            $"Локальный адрес: {r.LocalAddresses}; удалённый адрес: {r.RemoteAddresses}",
            $"Интерфейсы: {r.InterfaceTypes} / {r.Interfaces}; EdgeTraversal: {r.EdgeTraversal}",
            $"Дополнительные поля (снимок): {r.Additional}"
        }) terminal.WriteLine("  " + Safe(line));
    }

    private string? Prompt(string label, params string[] accepted)
    {
        terminal.WriteLine("  " + label + " (пусто — отмена):");
        string input = (Console.ReadLine() ?? "").Trim().ToUpperInvariant();
        return accepted.Contains(input) ? input : null;
    }

    private void Message(string title, string message, ConsoleColor color)
    {
        terminal.Clear(); terminal.Rule(title); terminal.WriteLine("  " + Safe(message), color); Back();
    }
    private void Back() { terminal.WriteLine("  Нажмите Enter для возврата.", ConsoleColor.DarkGray); Console.ReadLine(); }
    private static string Safe(string value) => new(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
}

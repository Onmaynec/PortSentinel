using System.Text;
using PortSentinel.Models;
using PortSentinel.Services;
using PortSentinel.UI;

namespace PortSentinel.App;

internal enum NetworkScope { All, Listeners, Connections }
internal enum NetworkProtocol { All, Tcp, Udp, Tcp6, Udp6 }
internal enum NetworkSort { Process, LocalPort, RemotePort, Protocol }

internal static class NetworkView
{
    public static IReadOnlyList<NetworkEntry> Filter(IReadOnlyList<NetworkEntry> snapshot, NetworkScope scope,
        NetworkProtocol protocol, bool externalOnly, string query, NetworkSort sort)
    {
        string proto = protocol.ToString().ToUpperInvariant();
        string[] terms = query.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var list = snapshot.Where(e =>
            (scope == NetworkScope.All || (scope == NetworkScope.Listeners) == e.IsListener) &&
            (protocol == NetworkProtocol.All || string.Equals(e.Protocol, proto, StringComparison.OrdinalIgnoreCase)) &&
            (!externalOnly || e.IsExternal) &&
            terms.All(t => $"{e.Protocol} {e.ProcessName} {e.ProcessId} {e.LocalEndpoint} {e.RemoteEndpoint} {e.State} {e.ExecutablePath}"
                .Contains(t, StringComparison.OrdinalIgnoreCase)));
        var ordered = sort switch
        {
            NetworkSort.LocalPort => list.OrderBy(e => e.LocalPort),
            NetworkSort.RemotePort => list.OrderBy(e => e.RemotePort),
            NetworkSort.Protocol => list.OrderBy(e => e.Protocol, StringComparer.OrdinalIgnoreCase),
            _ => list.OrderBy(e => e.ProcessName, StringComparer.OrdinalIgnoreCase)
        };
        return ordered.ThenBy(e => e.Identity, StringComparer.Ordinal).ToArray();
    }

    private static string FormatRow(int width, string marker, string protocol, string pid, string process,
        string local, string remote, string state)
    {
        if (width >= 92)
        {
            int endpoint = Math.Max(18, (width - 47) / 2);
            return marker + WorkspaceText.Fit(protocol, 5, true) + " " +
                WorkspaceText.Fit(pid, 7, true) + " " +
                WorkspaceText.Fit(process, 16, true) + " " +
                WorkspaceText.Fit(local, endpoint, true) + " " +
                WorkspaceText.Fit(remote, endpoint, true) + " " + WorkspaceText.Fit(state, 12);
        }
        return marker + WorkspaceText.Fit(protocol, 4, true) + " " + WorkspaceText.Fit(pid, 6, true) + " " +
            WorkspaceText.Fit(process, Math.Max(5, width - 36), true) + " " + local;
    }

    public static string Row(NetworkEntry entry, int width, bool selected) =>
        FormatRow(width, selected ? "▶ " : "  ", entry.Protocol, entry.ProcessId.ToString(), entry.ProcessName,
            width >= 52 ? entry.LocalEndpoint : $":{entry.LocalPort}", entry.RemoteEndpoint, entry.State);

    public static string Header(int width) => FormatRow(width, "  ", "PROTO", "PID", "ПРОЦЕСС",
        width >= 52 ? "ЛОКАЛЬНЫЙ" : "ПОРТ", "УДАЛЁННЫЙ", "СОСТОЯНИЕ");

    public static (WorkspaceFrame Frame, int PageSize) Layout(int width, int height, NetworkScope scope,
        NetworkProtocol protocol, bool external, NetworkSort sort, string query, bool editing,
        int count, WorkspaceSelection<NetworkEntry> selection, string status)
    {
        int usable = Math.Max(1, width - 1), rows = Math.Max(1, height - 1);
        if (width < 30 || height < 12)
            return (WorkspaceFrame.Create(width, height, ["СЕТЬ", "Увеличьте окно до 30×12", "Q / Esc — назад"]), 1);
        var lines = new List<string>
        {
            $"СЕТЬ / {scope switch { NetworkScope.All => "Все соединения", NetworkScope.Listeners => "Слушатели", _ => "Активные" }}",
            status,
            $"Протокол {protocol} · внешние {(external ? "да" : "все")} · сортировка {sort}",
            $"Поиск: {query}{(editing ? "_" : "")}   {selection.Items.Count}/{count}",
            new string('─', usable),
            Header(usable)
        };
        int size = Math.Max(1, rows - lines.Count - 3), start = selection.Start(size);
        foreach (var (entry, index) in selection.Items.Skip(start).Take(size).Select((e, i) => (e, start + i)))
            lines.Add(Row(entry, usable, index == selection.Index));
        if (selection.Items.Count == 0) lines.Add("  Нет записей по текущему фильтру");
        while (lines.Count < rows - 3) lines.Add("");
        lines.Add($"Стр. {start / size + 1}/{selection.Pages(size)} · ↑/↓ · PgUp/PgDn · Enter");
        lines.Add(editing ? "Введите фильтр · Enter применить · Esc отмена" : "F поиск · P протокол · E внешние · S сортировка");
        lines.Add(editing ? "Backspace/Delete" : "R снимок · Q/Esc назад");
        return (WorkspaceFrame.Create(width, height, lines), size);
    }
}

internal sealed class NetworkWorkspace(Terminal terminal, NetworkSnapshotService network)
{
    public async Task RunAsync(NetworkScope scope, CancellationToken token)
    {
        var display = new WorkspaceDisplay(terminal);
        var selection = new WorkspaceSelection<NetworkEntry>(e => e.Identity);
        IReadOnlyList<NetworkEntry> snapshot = [];
        NetworkProtocol protocol = NetworkProtocol.All;
        NetworkSort sort = NetworkSort.Process;
        bool external = false, editing = false;
        string query = "", oldQuery = "", status = "Загрузка…";
        void Filter(bool preserve = true) =>
            selection.Replace(NetworkView.Filter(snapshot, scope, protocol, external, query, sort), preserve);

        async Task RefreshAsync()
        {
            display.Draw(NetworkView.Layout(terminal.ViewportWidth, terminal.ViewportHeight, scope, protocol,
                external, sort, query, editing, snapshot.Count, selection, "Чтение сетевого снимка…").Frame);
            try
            {
                snapshot = await network.CaptureAsync(token);
                status = $"Снимок {DateTimeOffset.Now:HH:mm:ss} · получено {snapshot.Count}";
                Filter();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { status = "Снимок не обновлён: " + ex.Message + " · показан предыдущий"; }
        }

        await RefreshAsync();
        while (!token.IsCancellationRequested)
        {
            var (frame, size) = NetworkView.Layout(terminal.ViewportWidth, terminal.ViewportHeight,
                scope, protocol, external, sort, query, editing, snapshot.Count, selection, status);
            display.Draw(frame);
            var input = await display.ReadAsync(token);
            if (input is null) continue;
            var key = input.Value;
            if (editing)
            {
                if (key.Key == ConsoleKey.Escape) { query = oldQuery; editing = false; Filter(); }
                else if (key.Key == ConsoleKey.Enter) editing = false;
                else if (WorkspaceDialog.Edit(query, key) is { } edited) { query = edited; Filter(false); }
                continue;
            }
            if ((terminal.ViewportWidth < 30 || terminal.ViewportHeight < 12) &&
                key.Key is not (ConsoleKey.Q or ConsoleKey.Escape)) continue;
            switch (key.Key)
            {
                case ConsoleKey.Q: case ConsoleKey.Escape: return;
                case ConsoleKey.R: await RefreshAsync(); break;
                case ConsoleKey.F: oldQuery = query; editing = true; break;
                case ConsoleKey.P: protocol = (NetworkProtocol)(((int)protocol + 1) % 5); Filter(); break;
                case ConsoleKey.E: external = !external; Filter(); break;
                case ConsoleKey.S: sort = (NetworkSort)(((int)sort + 1) % 4); Filter(); break;
                case ConsoleKey.UpArrow: selection.Move(-1); break;
                case ConsoleKey.DownArrow: selection.Move(1); break;
                case ConsoleKey.PageUp: selection.Move(-size); break;
                case ConsoleKey.PageDown: selection.Move(size); break;
                case ConsoleKey.Home: selection.Move(-selection.Items.Count); break;
                case ConsoleKey.End: selection.Move(selection.Items.Count); break;
                case ConsoleKey.Enter:
                    if (selection.Current is { } entry) await DetailAsync(entry, display, token);
                    break;
            }
        }
    }

    private async Task DetailAsync(NetworkEntry entry, WorkspaceDisplay display, CancellationToken token)
    {
        string[] values = [$"Процесс: {entry.ProcessName}", $"PID: {entry.ProcessId}", $"Протокол: {entry.Protocol}",
            $"Локальный: {entry.LocalEndpoint}", $"Удалённый: {entry.RemoteEndpoint}", $"Состояние: {entry.State}",
            $"Слушатель: {entry.IsListener}", $"Внешний: {entry.IsExternal}", $"Путь: {entry.ExecutablePath ?? "недоступен"}"];
        int offset = 0;
        while (!token.IsCancellationRequested)
        {
            int width = Math.Max(1, terminal.ViewportWidth - 1), height = Math.Max(1, terminal.ViewportHeight - 1);
            // Перенос длинных путей по текстовым элементам (без разрыва суррогатных пар).
            var wrapped = new List<string>();
            foreach (string value in values)
            {
                var chars = WorkspaceText.Safe(value).EnumerateRunes().ToArray();
                int batch = Math.Max(1, width / 2); // безопасно и для двухколоночных символов
                for (int i = 0; i < chars.Length; i += batch)
                    wrapped.Add(string.Concat(chars.Skip(i).Take(batch).Select(r => r.ToString())));
            }
            int page = Math.Max(1, height - 3);
            offset = Math.Clamp(offset, 0, Math.Max(0, wrapped.Count - page));
            var lines = new List<string> { "СЕТЬ / ПОДРОБНОСТИ" };
            lines.AddRange(wrapped.Skip(offset).Take(page));
            while (lines.Count < height - 1) lines.Add("");
            lines.Add("↑/↓ PgUp/PgDn · Enter/Esc назад");
            display.Draw(WorkspaceFrame.Create(terminal.ViewportWidth, terminal.ViewportHeight, lines));
            var key = await display.ReadAsync(token);
            if (key is null) continue;
            switch (key.Value.Key)
            {
                case ConsoleKey.Q: case ConsoleKey.Enter: case ConsoleKey.Escape: return;
                case ConsoleKey.UpArrow: offset--; break;
                case ConsoleKey.DownArrow: offset++; break;
                case ConsoleKey.PageUp: offset -= page; break;
                case ConsoleKey.PageDown: offset += page; break;
            }
        }
    }
}

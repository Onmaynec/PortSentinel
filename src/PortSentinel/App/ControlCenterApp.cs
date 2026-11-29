using PortSentinel.Services;
using PortSentinel.UI;

namespace PortSentinel.App;

internal static class ControlLayout
{
    public static (WorkspaceFrame Frame, int PageSize) Build(int width, int height, string version,
        ControlSection section, ControlOverview? overview, WorkspaceSelection<ControlRoute> selection,
        string? query = null, string? status = null)
    {
        int usable = Math.Max(1, width - 1), rows = Math.Max(1, height - 1);
        if (width < 30 || height < 12)
            return (WorkspaceFrame.Create(width, height, ["PORTSENTINEL", "Увеличьте окно до 30×12", "Q / Esc — выход"]), 1);
        bool compact = usable < 55;
        var lines = new List<string> { compact ? $"PORTSENTINEL / {version}" : $"PORTSENTINEL  /  {version}  /  CONTROL CENTER" };
        string[] shortLabels = ["Обз", "Сеть", "Сесс", "ETW", "Арх", "Анал", "FW", "Сист"];
        string nav = "";
        foreach (var item in Enum.GetValues<ControlSection>())
        {
            string label = $"{(int)item} {(compact ? shortLabels[(int)item] : ControlCatalog.Label(item))}";
            if (item == section && query is null) label = "[" + label + "]";
            string separator = compact ? " " : " · ";
            if (nav.Length > 0 && (nav.Length + label.Length + separator.Length > usable || compact && (int)item == 4))
            { lines.Add(nav); nav = ""; }
            nav += (nav.Length == 0 ? "" : separator) + label;
        }
        if (nav.Length > 0) lines.Add(nav);
        if (!compact || height >= 16) lines.Add(new string('─', usable));
        if (query is not null)
            lines.Add($"ПОИСК ПО ВСЕМ ДЕЙСТВИЯМ: {query}_");
        else if (section == ControlSection.Overview)
        {
            lines.Add(status ?? (overview is null ? "Обзор ещё не загружен" : $"СНИМОК  {overview.CapturedAt:HH:mm:ss}  {(overview.Complete ? "готов" : "есть ограничения")}"));
            if (overview is not null)
            {
                int slots = Math.Max(0, rows - lines.Count - (compact ? 4 : 5));
                int shown = Math.Min(overview.Parts.Count, slots);
                foreach (var part in overview.Parts.Take(shown))
                    lines.Add(compact
                        ? $"{(part.Error is null ? " " : "!")}{part.Name}: {part.Summary}"
                        : $"{(part.Error is null ? " " : "!")} {part.Name,-11} {part.Summary}{(part.Error is null ? "" : " · " + part.Error)}");
                if (shown < overview.Parts.Count && shown > 1 && !compact)
                    lines[^1] = $"  Ещё {overview.Parts.Count - shown + 1} показателей · увеличьте высоту окна";
            }
            if (!compact && rows - lines.Count > 4) lines.Add("БЫСТРЫЙ ДОСТУП");
        }
        else
            lines.Add($"{ControlCatalog.Label(section).ToUpperInvariant()}  /  {selection.Items.Count} действий");

        int pageSize = Math.Max(1, rows - lines.Count - 3);
        int start = selection.Start(pageSize);
        foreach (var (route, index) in selection.Items.Skip(start).Take(pageSize).Select((r, i) => (r, start + i)))
        {
            string suffix = query is not null ? $"  [{ControlCatalog.Label(route.Section)}]" : "";
            string description = usable >= 78 ? $"  —  {route.Description}" : "";
            lines.Add($"{(index == selection.Index ? "▶" : " ")} {route.Title}{suffix}{description}");
        }
        if (selection.Items.Count == 0) lines.Add("  Нет совпадений");
        while (lines.Count < rows - 3) lines.Add("");
        lines.Add($"  {selection.Index + (selection.Items.Count > 0 ? 1 : 0)}/{selection.Items.Count} · стр. {start / pageSize + 1}/{selection.Pages(pageSize)}");
        lines.Add(query is null
            ? compact ? "←→ 0–7 · ↑↓ · Enter" : "←/→ 0–7 разделы · ↑/↓ выбор · Enter"
            : compact ? "Ввод · ↑↓ · Enter открыть" : "Введите запрос · ↑/↓ выбор · Enter открыть");
        lines.Add(query is null
            ? compact ? "Ctrl+K · R · PgUp/Dn · Q/Esc" : "Ctrl+K поиск · R обзор · PgUp/PgDn · Q/Esc"
            : compact ? "Esc · Backspace/Delete · PgUp" : "Esc отмена · Backspace/Delete · PgUp/PgDn");
        return (WorkspaceFrame.Create(width, height, lines), pageSize);
    }
}

internal sealed class ControlCenterApp(Terminal terminal, ControlCatalog catalog, ControlOverviewService overviewService)
{
    private readonly WorkspaceDisplay _display = new(terminal);
    private readonly WorkspaceSelection<ControlRoute> _selection = new(r => r.Id);
    private ControlSection _section;
    private ControlOverview? _overview;
    private string? _query;
    private bool _stale = true;

    public async Task<WorkspaceFrame> PreviewAsync(int width, int height, CancellationToken token)
    {
        _overview = await overviewService.ReadAsync(token);
        _selection.Replace(catalog.ForSection(ControlSection.Overview), false);
        return ControlLayout.Build(width, height, Program.Version, ControlSection.Overview, _overview, _selection).Frame;
    }

    public async Task RunAsync(CancellationToken token)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            terminal.WriteLine("Интерактивному режиму требуется консоль. Используйте --help или --control-center-preview.");
            return;
        }
        SelectSection(ControlSection.Overview);
        try
        {
            await RefreshAsync(token);
            while (!token.IsCancellationRequested)
            {
                var (frame, pageSize) = ControlLayout.Build(terminal.ViewportWidth, terminal.ViewportHeight,
                    Program.Version, _section, _overview, _selection, _query);
                _display.Draw(frame);
                var input = await _display.ReadAsync(token);
                if (input is null) continue;
                var key = input.Value;
                if (key.Key == ConsoleKey.K && key.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    if (_query is null) { _query = ""; _selection.Replace(catalog.Search(""), false); }
                    else CancelSearch();
                    continue;
                }
                if (key.Key == ConsoleKey.Escape || (_query is null && key.Key == ConsoleKey.Q))
                {
                    if (_query is not null) CancelSearch();
                    else if (_section == ControlSection.Overview) return;
                    else { SelectSection(ControlSection.Overview); if (_stale) await RefreshAsync(token); }
                    continue;
                }
                if (terminal.ViewportWidth < 30 || terminal.ViewportHeight < 12) continue;
                switch (key.Key)
                {
                    case ConsoleKey.UpArrow: _selection.Move(-1); continue;
                    case ConsoleKey.DownArrow: _selection.Move(1); continue;
                    case ConsoleKey.PageUp: _selection.Move(-pageSize); continue;
                    case ConsoleKey.PageDown: _selection.Move(pageSize); continue;
                    case ConsoleKey.Home: _selection.Move(-_selection.Items.Count); continue;
                    case ConsoleKey.End: _selection.Move(_selection.Items.Count); continue;
                    case ConsoleKey.Enter:
                        if (_selection.Current is { } route)
                        {
                            _query = null;
                            SelectSection(route.Section);
                            _selection.Replace(catalog.ForSection(route.Section), false);
                            _selection.Move(_selection.Items.ToList().FindIndex(r => r.Id == route.Id));
                            await OpenAsync(route, token);
                        }
                        continue;
                }
                if (_query is not null)
                {
                    string? edited = WorkspaceDialog.Edit(_query, key);
                    if (edited is not null) { _query = edited; _selection.Replace(catalog.Search(_query), false); }
                    continue;
                }
                if (key.Key == ConsoleKey.R && _section == ControlSection.Overview) { await RefreshAsync(token); continue; }
                int next = key.Key switch
                {
                    ConsoleKey.LeftArrow => ((int)_section + 7) % 8,
                    ConsoleKey.RightArrow => ((int)_section + 1) % 8,
                    _ => key.KeyChar is >= '0' and <= '7' ? key.KeyChar - '0' : -1
                };
                if (next >= 0)
                {
                    SelectSection((ControlSection)next);
                    if (_section == ControlSection.Overview && _stale) await RefreshAsync(token);
                }
            }
        }
        finally { Terminal.ResetConsole(); }
    }

    private void SelectSection(ControlSection section)
    {
        _section = section;
        _selection.Replace(catalog.ForSection(section), false);
    }
    private void CancelSearch() { _query = null; SelectSection(_section); }

    private async Task RefreshAsync(CancellationToken token)
    {
        _display.Draw(ControlLayout.Build(terminal.ViewportWidth, terminal.ViewportHeight, Program.Version,
            _section, _overview, _selection, status: "Чтение сетевых таблиц, ETW, Firewall и архива…").Frame);
        _overview = await overviewService.ReadAsync(token);
        _stale = false;
    }

    private async Task OpenAsync(ControlRoute route, CancellationToken token)
    {
        _display.Invalidate();
        terminal.Clear();
        Console.CursorVisible = true;
        try { await route.Open(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            terminal.Clear();
            terminal.Rule("ОПЕРАЦИЯ НЕ ЗАВЕРШЕНА");
            terminal.WriteLine(WorkspaceText.Safe(ex.Message));
            terminal.WriteLine("Нажмите любую клавишу для возврата.");
            await _display.ReadAsync(token);
        }
        finally { _display.Invalidate(); _stale = true; }
    }
}

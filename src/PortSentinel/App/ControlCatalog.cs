namespace PortSentinel.App;

internal enum ControlSection { Overview, Network, Sessions, Telemetry, Archive, Analysis, Firewall, System }

internal sealed record ControlRoute(string Id, ControlSection Section, string Title, string Description,
    string Keywords, Func<CancellationToken, Task> Open);

internal sealed class ControlCatalog
{
    private readonly ControlRoute[] _routes;
    public IReadOnlyList<ControlRoute> Routes => _routes;
    public ControlCatalog(IEnumerable<ControlRoute> routes)
    {
        _routes = routes.ToArray();
        if (_routes.Any(r => string.IsNullOrWhiteSpace(r.Id) || r.Section == ControlSection.Overview ||
            !Enum.IsDefined(r.Section) || r.Open is null) ||
            _routes.Select(r => r.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != _routes.Length)
            throw new ArgumentException("Некорректный каталог действий.");
    }

    public static string Label(ControlSection section) => section switch
    {
        ControlSection.Overview => "Обзор", ControlSection.Network => "Сеть",
        ControlSection.Sessions => "Сессии", ControlSection.Telemetry => "ETW",
        ControlSection.Archive => "Архив", ControlSection.Analysis => "Анализ",
        ControlSection.Firewall => "Firewall", ControlSection.System => "Система", _ => "?"
    };

    public IReadOnlyList<ControlRoute> ForSection(ControlSection section) => section == ControlSection.Overview
        ? new[] { "network.all", "etw.guarded", "firewall.health", "archive.timeline" }
            .Select(id => _routes.FirstOrDefault(r => r.Id == id)).OfType<ControlRoute>().ToArray()
        : _routes.Where(r => r.Section == section).ToArray();

    public IReadOnlyList<ControlRoute> Search(string query)
    {
        var terms = query.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return _routes.Where(r =>
        {
            string text = $"{r.Id} {Label(r.Section)} {r.Title} {r.Description} {r.Keywords}";
            return terms.All(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));
        }).ToArray();
    }

    // Прямые входы в существующие рабочие процессы; номера старых меню не видны пользователю.
    public static ControlCatalog Create(NetworkWorkspace browser, PortSentinelApp network, PortSentinelV4App sessions,
        PortSentinelV5App telemetry, PortSentinelV51App etw, PortSentinelV52App archive,
        PortSentinelV53App operations, PortSentinelV54App health, PortSentinelV55App coverage,
        PortSentinelV56App timeline, PortSentinelV57App installer, PortSentinelV58App guard, FirewallCenter firewall)
    {
        const ControlSection N = ControlSection.Network, S = ControlSection.Sessions, T = ControlSection.Telemetry,
            A = ControlSection.Archive, X = ControlSection.Analysis, F = ControlSection.Firewall, Y = ControlSection.System;
        return new ControlCatalog([
            new("network.all", N, "Сетевые соединения", "Снимок TCP/UDP, поиск, сортировка и подробности", "connections endpoints", t => browser.RunAsync(NetworkScope.All, t)),
            new("network.listeners", N, "Прослушиваемые порты", "Обзор локальных слушателей и UDP endpoints", "listeners ports", t => browser.RunAsync(NetworkScope.Listeners, t)),
            new("network.active", N, "Активные соединения", "Снимок без слушателей", "active connections", t => browser.RunAsync(NetworkScope.Connections, t)),
            new("network.live", N, "Живой монитор", "Периодический сетевой снимок", "live monitor", t => network.OpenAsync("1", t)),
            new("network.process", N, "Инспектор процессов", "PID, файлы, сетевые endpoints", "process inspector pid", t => network.OpenAsync("4", t)),
            new("network.watch", N, "Наблюдение за приложением", "Циклы подключений и reconnect", "application watch", t => telemetry.OpenAsync("1", t)),
            new("network.dns", N, "DNS-корреляция", "Reverse DNS для внешних адресов", "dns", t => telemetry.OpenAsync("2", t)),
            new("network.tree", N, "Дерево процессов", "Родительские процессы сетевой активности", "process tree", t => telemetry.OpenAsync("3", t)),
            new("network.scan", N, "Быстрая проверка", "Эвристические находки, не антивирус", "quick scan", t => network.OpenAsync("5", t)),
            new("session.record", S, "Запись сетевой сессии", "Снимки с сохранением в SQLite", "recorder", t => sessions.OpenAsync("1", t)),
            new("session.history", S, "История сессий", "Просмотр и экспорт JSON/Markdown", "history", t => sessions.OpenAsync("2", t)),
            new("session.baseline", S, "Эталонное состояние", "Создание и сравнение baseline", "baseline fingerprints", t => sessions.OpenAsync("3", t)),
            new("session.compare", S, "Сравнение сессий", "Различия двух последних снимков", "diff comparison", t => telemetry.OpenAsync("4", t)),
            new("etw.guarded", T, "Защищённый захват ETW", "15 секунд, предварительная проверка, архив", "guarded capture fallback", t => guard.OpenAsync("1", t)),
            new("etw.inventory", T, "Инвентаризация ETW", "Активные и зарегистрированные сессии", "session inventory", t => guard.OpenAsync("2", t)),
            new("etw.cleanup", T, "Очистка своих сессий ETW", "Только осиротевшие с dry run и подтверждением", "owned cleanup", t => guard.OpenAsync("3", t)),
            new("etw.capture", T, "Захват без архива", "ETW или snapshot fallback", "raw capture", t => etw.OpenAsync("1", t)),
            new("etw.capability", T, "Возможности ETW", "Права, backend, границы наблюдения", "capability", t => etw.OpenAsync("2", t)),
            new("etw.archive", T, "Захват и архив", "Сохранение результата в SQLite", "capture archive", t => archive.OpenAsync("1", t)),
            new("etw.profiles", T, "Профили захвата", "5 / 15 / 30 / 60 секунд", "capture profiles", t => operations.OpenAsync("1", t)),
            new("archive.history", A, "История телеметрии", "Сохранённые захваты и экспорт", "telemetry history", t => archive.OpenAsync("2", t)),
            new("archive.compare", A, "Сравнение последних захватов", "Различия lifecycle fingerprints", "capture comparison diff", t => archive.OpenAsync("3", t)),
            new("archive.search", A, "Поиск в архиве", "Процесс, IP, backend и notes", "archive search", t => operations.OpenAsync("2", t)),
            new("archive.pair", A, "Выборочное сравнение", "Выбор произвольной пары захватов", "selective comparison", t => operations.OpenAsync("3", t)),
            new("archive.retention", A, "Хранение и очистка", "Предпросмотр удаления старых захватов", "retention cleanup", t => operations.OpenAsync("4", t)),
            new("archive.timeline", A, "Последняя временная шкала", "Постраничный просмотр событий", "timeline explorer", t => timeline.OpenAsync("1", t)),
            new("archive.browser", A, "Каталог захватов", "Постраничный список всего архива", "capture browser", t => timeline.OpenAsync("2", t)),
            new("archive.quick-search", A, "Поиск в последнем захвате", "Процесс, IP, порт или примечание", "timeline quick search", t => timeline.OpenAsync("3", t)),
            new("analysis.rules", X, "Объяснимые правила", "Evidence, confidence, подписи и SHA-256", "explainable rules", t => sessions.OpenAsync("4", t)),
            new("analysis.health-capture", X, "Захват и здоровье соединений", "15 секунд, fail/reconnect analysis", "connection health capture", t => health.OpenAsync("1", t)),
            new("analysis.health-latest", X, "Здоровье последнего захвата", "Диагностика последней сессии", "latest health", t => health.OpenAsync("2", t)),
            new("analysis.health-archive", X, "Здоровье из архива", "Выбор захвата для диагностики", "archive health", t => health.OpenAsync("3", t)),
            new("analysis.coverage-capture", X, "Захват покрытия сети", "TCP4/TCP6 и UDP4/UDP6", "coverage capture", t => coverage.OpenAsync("1", t)),
            new("analysis.coverage-latest", X, "Покрытие последнего захвата", "Матрица протоколов и endpoints", "latest coverage", t => coverage.OpenAsync("2", t)),
            new("analysis.coverage-archive", X, "Покрытие из архива", "Выбор захвата", "archive coverage", t => coverage.OpenAsync("3", t)),
            new("analysis.installer", X, "Наблюдение за установщиком", "8 сек baseline / 30 сек наблюдения", "installer standard watch", t => installer.OpenAsync("1", t)),
            new("analysis.installer-deep", X, "Глубокое наблюдение за установщиком", "10 сек baseline / 60 сек наблюдения", "installer deep watch", t => installer.OpenAsync("2", t)),
            new("analysis.installer-pair", X, "Сравнение этапов установки", "Два последних захвата", "installer latest pair", t => installer.OpenAsync("3", t)),
            new("firewall.inventory", F, "Профили и правила Windows", "Инвентаризация без изменений", "firewall rules", firewall.ShowInventoryAsync),
            new("firewall.correlation", F, "Сопоставление с соединениями", "Кандидаты, не решение WFP", "correlation", firewall.ShowCorrelationAsync),
            new("firewall.create", F, "Создать управляемое правило", "Для EXE: план и подтверждение", "allow block create", firewall.CreateAsync),
            new("firewall.journal", F, "Журнал и откат", "Только подтверждённые собственные правила", "rollback journal", firewall.ShowJournalAsync),
            new("firewall.export", F, "Экспорт инвентаризации", "Локальный JSON", "export", firewall.ExportAsync),
            new("firewall.health", F, "Диагностика и восстановление", "Сверка журнала, ошибки и срок", "health recovery", firewall.ShowHealthAsync),
            new("system.storage", Y, "Хранилище", "SQLite и каталог отчётов", "storage database", t => sessions.OpenAsync("6", t)),
            new("system.update", Y, "Обновления", "GitHub Releases, SHA-256 и установка", "update", t => network.OpenAsync("6", t)),
            new("system.about", Y, "О программе", "Версия, режим доступа, сведения", "about version", t => network.OpenAsync("7", t))
        ]);
    }
}

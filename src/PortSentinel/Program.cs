using System.Text;
using System.Text.Json;
using PortSentinel.App;
using PortSentinel.Services;
using PortSentinel.UI;

namespace PortSentinel;

internal static class Program
{
    public static readonly string Version = typeof(Program).Assembly.GetName().Version!.ToString(3);

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--apply-prepared-update")
            return await PreparedUpdate.ApplyAsync(args[1]);

        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("PortSentinel поддерживает только Windows 10/11 x64.");
            return 16;
        }

        bool animationsEnabled = !args.Contains("--no-animation", StringComparer.OrdinalIgnoreCase)
            && !Console.IsOutputRedirected;

        if (args.Contains("--version", StringComparer.OrdinalIgnoreCase) ||
            args.Contains("-v", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine($"PortSentinel {Version}");
            return 0;
        }

        if (args.Contains("--firewall-inspect-json", StringComparer.OrdinalIgnoreCase))
        {
            var snapshot = new WindowsFirewallBackend().Read();
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, snapshot }, new JsonSerializerOptions { WriteIndented = true }));
            return snapshot.Complete ? 0 : 1;
        }

        if (args.Contains("--firewall-health-json", StringComparer.OrdinalIgnoreCase))
        {
            var journal = new FirewallJournal(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PortSentinel", "firewall-journal"));
            var health = new ManagedFirewallService(new WindowsFirewallBackend(), journal).Diagnose();
            Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, health }, new JsonSerializerOptions { WriteIndented = true }));
            return health.Complete ? 0 : 1;
        }

        bool legacy = args.Contains("--legacy-menu", StringComparer.OrdinalIgnoreCase);
        var terminal = new Terminal(animationsEnabled, monochrome: !legacy);
        var updater = new GitHubUpdateService("Onmaynec", "PortSentinel", Version);

        if (args.Contains("--check-update", StringComparer.OrdinalIgnoreCase))
        {
            UpdateCheckResult result = await terminal.RunWithSpinnerAsync(
                "Проверка GitHub Releases",
                updater.CheckAsync(CancellationToken.None));
            Console.WriteLine(result.Message);
            return result.Status == UpdateStatus.Failed ? 1 : 0;
        }

        if (args.Contains("--help", StringComparer.OrdinalIgnoreCase) ||
            args.Contains("-h", StringComparer.OrdinalIgnoreCase))
        {
            PrintHelp();
            return 0;
        }

        try
        {
            if (!Console.IsOutputRedirected) Console.Title = $"PortSentinel {Version} — Control Center";
            var network = new NetworkSnapshotService();
            var store = new SessionStore();
            var dns = new DnsCorrelationService();
            var legacyPanel = new PortSentinelApp(
                terminal,
                network,
                new ProcessMetadataService(),
                updater);
            var v4Panel = new PortSentinelV4App(
                terminal,
                network,
                store,
                new BaselineFingerprintService(store),
                new RuleEngine(new ProcessSecurityService()),
                legacyPanel);
            var v5Panel = new PortSentinelV5App(
                terminal,
                network,
                store,
                dns,
                new ProcessTreeService(),
                new SessionComparisonService(store),
                new ApplicationWatchService(store, dns),
                v4Panel);
            var etw = new EtwTelemetryService(network, store.ReportsDirectory);
            var v51Panel = new PortSentinelV51App(
                terminal,
                etw,
                v5Panel);
            var archive = new TelemetryArchiveService(
                store.DatabasePath,
                store.ReportsDirectory);
            var v52Panel = new PortSentinelV52App(
                terminal,
                etw,
                archive,
                v51Panel);
            var v53Panel = new PortSentinelV53App(
                terminal,
                etw,
                archive,
                new TelemetryArchiveOperationsService(store.DatabasePath, archive),
                v52Panel);
            var v54Panel = new PortSentinelV54App(
                terminal,
                etw,
                archive,
                new ConnectionHealthService(store.ReportsDirectory),
                v53Panel);
            var v55Panel = new PortSentinelV55App(
                terminal,
                etw,
                archive,
                new NetworkCoverageService(store.ReportsDirectory),
                v54Panel);
            var v56Panel = new PortSentinelV56App(
                terminal,
                new TimelineExplorerService(store.DatabasePath, store.ReportsDirectory),
                v55Panel);
            var v57Panel = new PortSentinelV57App(
                terminal,
                etw,
                archive,
                new InstallerWatchService(store.ReportsDirectory),
                v56Panel);
            var sessionGuard = new EtwSessionGuardService(store.ReportsDirectory);
            var firewall = new ManagedFirewallService(new WindowsFirewallBackend(),
                new FirewallJournal(Path.Combine(Path.GetDirectoryName(store.DatabasePath)!, "firewall-journal")));
            var firewallPanel = new FirewallCenter(terminal, firewall, network, store.ReportsDirectory);
            var guardPanel = new PortSentinelV58App(
                terminal,
                new GuardedEtwCaptureService(etw, sessionGuard),
                sessionGuard,
                archive,
                v57Panel,
                firewallPanel);
            var catalog = ControlCatalog.Create(new NetworkWorkspace(terminal, network), legacyPanel, v4Panel, v5Panel,
                v51Panel, v52Panel, v53Panel, v54Panel, v55Panel, v56Panel, v57Panel, guardPanel, firewallPanel);
            var overview = new ControlOverviewService(network.CaptureAsync, sessionGuard.Inspect, firewall.Diagnose,
                token => store.ListSessionsAsync(1, token), token => archive.ListCapturesAsync(1, token));
            var app = new ControlCenterApp(terminal, catalog, overview);

            // Неинтерактивные read-only проверки оболочки: не запускают expiry worker или маршруты.
            if (args.Length > 0 && args[0] == "--control-center-preview")
            {
                int width = 100, height = 28;
                if (args.Length != 1 && (args.Length != 3 || !int.TryParse(args[1], out width) ||
                    !int.TryParse(args[2], out height) || width is < 30 or > 240 || height is < 12 or > 80))
                {
                    Console.Error.WriteLine("Использование: --control-center-preview [ширина 30–240 высота 12–80]");
                    return 2;
                }
                var frame = await app.PreviewAsync(width, height, CancellationToken.None);
                foreach (string line in frame.Lines) Console.WriteLine(line);
                return 0;
            }
            if (args.Contains("--control-center-info-json", StringComparer.OrdinalIgnoreCase))
            {
                var snapshot = await overview.ReadAsync(CancellationToken.None);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    schemaVersion = 1, version = Version, overview = snapshot,
                    sections = Enum.GetValues<ControlSection>().Select(s => new { id = (int)s, title = ControlCatalog.Label(s) }),
                    routes = catalog.Routes.Select(r => new { r.Id, section = (int)r.Section, r.Title, r.Description })
                }, new JsonSerializerOptions { WriteIndented = true }));
                return 0; // Частичные ошибки отображаются в overview.Parts, а не превращаются в ложные нули.
            }

            using var cancellation = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
            Task expiry = Task.Run(() => firewall.RunExpiryAsync(cancellation.Token));
            EventHandler exit = (_, _) => firewall.TrySweep(exiting: true);
            AppDomain.CurrentDomain.ProcessExit += exit;
            try { if (legacy) await guardPanel.RunAsync(cancellation.Token); else await app.RunAsync(cancellation.Token); }
            finally
            {
                cancellation.Cancel();
                await expiry;
                firewall.TrySweep(exiting: true);
                AppDomain.CurrentDomain.ProcessExit -= exit;
            }
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 15;
        }
        catch (Exception ex)
        {
            Terminal.ResetConsole();
            Console.Error.WriteLine($"Критическая ошибка: {ex.Message}");
            return 1;
        }
        finally
        {
            Terminal.ResetConsole();
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine("PortSentinel — интерактивный монитор сетевой активности Windows");
        Console.WriteLine();
        Console.WriteLine("v0.7.0: единый Control Center, обзор, поиск и интерактивная таблица сети.");
        Console.WriteLine("Запуск без аргументов открывает полноэкранную панель.");
        Console.WriteLine();
        Console.WriteLine("Параметры:");
        Console.WriteLine("  --version         Показать версию");
        Console.WriteLine("  --check-update    Проверить обновления через GitHub Releases");
        Console.WriteLine("  --firewall-inspect-json  Снимок Windows Firewall (только чтение)");
        Console.WriteLine("  --firewall-health-json   Сверка журнала и Windows Firewall (без изменения правил)");
        Console.WriteLine("  --control-center-preview [ширина высота]  Снимок интерфейса без интерактива");
        Console.WriteLine("  --control-center-info-json  Обзор и каталог действий (JSON)");
        Console.WriteLine("  --legacy-menu     Старые версионные меню");
        Console.WriteLine("  --no-animation    Отключить анимации");
        Console.WriteLine("  --help            Показать справку");
    }
}

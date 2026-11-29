using PortSentinel.App;
using PortSentinel.Models;
using PortSentinel.Services;
using PortSentinel.UI;
using Xunit;

namespace PortSentinel.Tests;

public sealed class ControlCenterTests
{
    private static ControlRoute Route(string id, ControlSection section, string title, string keywords = "") =>
        new(id, section, title, "Описание", keywords, _ => Task.CompletedTask);

    private static NetworkEntry Entry(string protocol, int pid, string name, int port,
        bool listener = false, bool external = false) =>
        new(protocol, "127.0.0.1", port, listener ? "" : "192.0.2.1", listener ? 0 : 443,
            listener ? "LISTEN" : "ESTABLISHED", pid, name, $@"C:\App\{name}.exe", listener, external);

    [Fact]
    public void CatalogSearchMatchesAllTermsAndRespectsSections()
    {
        var catalog = new ControlCatalog([
            Route("network.all", ControlSection.Network, "Сетевые соединения", "TCP UDP"),
            Route("firewall.health", ControlSection.Firewall, "Диагностика", "firewall journal"),
            Route("etw.guarded", ControlSection.Telemetry, "Захват ETW")
        ]);
        Assert.Single(catalog.Search("сетевые TCP"));
        Assert.Single(catalog.Search("JOURNAL диагностика"));
        Assert.Empty(catalog.Search("сеть journal"));
        Assert.Equal(3, catalog.ForSection(ControlSection.Overview).Count);
        Assert.Single(catalog.ForSection(ControlSection.Network));
    }

    [Fact]
    public void CatalogRejectsDuplicateIdsAndInvalidSections()
    {
        Assert.Throws<ArgumentException>(() => new ControlCatalog([
            Route("a", ControlSection.Network, "Первый"), Route("A", ControlSection.System, "Второй")]));
        Assert.Throws<ArgumentException>(() => new ControlCatalog([Route("a", ControlSection.Overview, "Неверный")]));
    }

    [Fact]
    public async Task CatalogDispatchRunsOnlySelectedAction()
    {
        int selected = 0, other = 0;
        var catalog = new ControlCatalog([
            Route("one", ControlSection.Network, "Первый") with { Open = _ => { selected++; return Task.CompletedTask; } },
            Route("two", ControlSection.System, "Другой") with { Open = _ => { other++; return Task.CompletedTask; } }]);
        await Assert.Single(catalog.Search("первый")).Open(CancellationToken.None);
        Assert.Equal(1, selected);
        Assert.Equal(0, other);
    }

    [Fact]
    public void SelectionPreservesIdentityAcrossReorderingAndClampsWhenMissing()
    {
        var selection = new WorkspaceSelection<string>(s => s);
        selection.Replace(["a", "b", "c", "d"]);
        selection.Move(2);
        Assert.Equal("c", selection.Current);
        selection.Replace(["c", "a", "d"]);
        Assert.Equal(0, selection.Index);
        selection.Move(10000);
        Assert.Equal("d", selection.Current);
        selection.Replace(["a"]);
        Assert.Equal("a", selection.Current);
        selection.Replace([]);
        Assert.Null(selection.Current);
        Assert.Equal(0, selection.Index);
    }

    [Fact]
    public void PaginationNeverMovesOutsideList()
    {
        var selection = new WorkspaceSelection<string>(s => s);
        selection.Replace(Enumerable.Range(0, 37).Select(i => i.ToString()).ToArray());
        selection.Move(36);
        Assert.Equal(30, selection.Start(10));
        Assert.Equal(4, selection.Pages(10));
        selection.Move(-100);
        Assert.Equal(0, selection.Start(10));
        Assert.Equal(37, selection.Pages(0));
    }

    [Fact]
    public void FrameChangesOnlyAffectedRowsAndClearsOldContent()
    {
        var first = WorkspaceFrame.Create(40, 8, ["один", "два", "три"]);
        var second = WorkspaceFrame.Create(40, 8, ["один", "другой"]);
        Assert.Equal(new[] { 1, 2 }, second.ChangedRows(first));
        Assert.Empty(second.ChangedRows(second));
        Assert.Equal(7, second.ChangedRows(WorkspaceFrame.Create(41, 8, ["один", "другой"])).Count);
    }

    [Fact]
    public void TextSanitizesEscapesAndHandlesUnicodeWithoutSplittingSurrogates()
    {
        Assert.Equal("a [31m b", WorkspaceText.Safe("a\u001b[31m\nb"));
        Assert.Equal("тес…", WorkspaceText.Fit("тестовое", 4));
        Assert.Equal("ab  ", WorkspaceText.Fit("ab", 4, true));
        Assert.Equal("a…", WorkspaceText.Fit("a😀b", 2));
        Assert.Equal("😀 ", WorkspaceText.Fit("😀", 3, true));
    }

    [Theory]
    [InlineData(30, 12)]
    [InlineData(40, 15)]
    [InlineData(80, 24)]
    [InlineData(120, 30)]
    [InlineData(200, 50)]
    public void ControlLayoutFitsViewportAndKeepsNavigation(int width, int height)
    {
        var selection = new WorkspaceSelection<ControlRoute>(r => r.Id);
        selection.Replace(Enumerable.Range(0, 50).Select(i => Route($"r{i}", ControlSection.Network, $"Действие {i}")).ToArray());
        selection.Move(49);
        var (frame, page) = ControlLayout.Build(width, height, "0.7.0", ControlSection.Network, null, selection);
        Assert.Equal(height - 1, frame.Lines.Count);
        Assert.All(frame.Lines, line => Assert.True(line.Length <= width - 1));
        Assert.Contains(frame.Lines, line => line.Contains("Действие 49"));
        Assert.Contains(frame.Lines, line => line.Contains("Ctrl+K"));
        Assert.True(page > 0);
    }

    [Fact]
    public void CompactOverviewKeepsNetworkAndEtwVisibleAtMinimumSize()
    {
        var selection = new WorkspaceSelection<ControlRoute>(r => r.Id);
        selection.Replace([Route("network.all", ControlSection.Network, "Сетевые соединения")]);
        var overview = new ControlOverview(DateTimeOffset.Now,
            [new("Сеть", "Записей 10"), new("ETW", "Активных 2"), new("Firewall", "Правил 12"),
             new("Сессии", "Архив пуст"), new("Телеметрия", "Архив пуст")]);
        var frame = ControlLayout.Build(30, 12, "0.7.0", ControlSection.Overview, overview, selection).Frame;
        Assert.Contains(frame.Lines, l => l.Contains("Записей 10"));
        Assert.Contains(frame.Lines, l => l.Contains("Активных 2"));
        Assert.Contains(frame.Lines, l => l.Contains("Ctrl+K"));
        Assert.Contains(frame.Lines, l => l.Contains("Сетевые соединения"));
    }

    [Fact]
    public void EmptySearchAndTinyViewportAreSafe()
    {
        var selection = new WorkspaceSelection<ControlRoute>(r => r.Id);
        var empty = ControlLayout.Build(80, 24, "0.7.0", ControlSection.Network, null, selection, "несуществующее");
        Assert.Contains(empty.Frame.Lines, l => l.Contains("Нет совпадений"));
        var tiny = ControlLayout.Build(20, 8, "0.7.0", ControlSection.Overview, null, selection);
        Assert.Equal(7, tiny.Frame.Lines.Count);
        Assert.All(tiny.Frame.Lines, l => Assert.True(l.Length <= 19));
    }

    [Fact]
    public void SearchEditorHandlesTypingDeletionAndIgnoresControlChord()
    {
        Assert.Equal("abc", WorkspaceDialog.Edit("ab", new ConsoleKeyInfo('c', ConsoleKey.C, false, false, false)));
        Assert.Equal("a", WorkspaceDialog.Edit("ab", new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false)));
        Assert.Equal("", WorkspaceDialog.Edit("ab", new ConsoleKeyInfo('\0', ConsoleKey.Delete, false, false, false)));
        Assert.Null(WorkspaceDialog.Edit("ab", new ConsoleKeyInfo('k', ConsoleKey.K, false, false, true)));
    }

    [Fact]
    public void NetworkFilterComposesScopeProtocolSearchExternalAndNumericSort()
    {
        var a = Entry("TCP", 1, "Alpha", 100, external: true);
        var b = Entry("TCP", 2, "Beta", 9, external: true);
        var c = Entry("TCP6", 3, "Gamma", 7);
        var d = Entry("UDP", 4, "Delta", 53, listener: true);
        NetworkEntry[] snapshot = [a, b, c, d];
        Assert.Equal(new[] { b, a }, NetworkView.Filter(snapshot, NetworkScope.Connections, NetworkProtocol.Tcp,
            true, "192.0.2.1 443", NetworkSort.LocalPort));
        Assert.Equal(d, Assert.Single(NetworkView.Filter(snapshot, NetworkScope.Listeners, NetworkProtocol.Udp, false, "Delta 53", NetworkSort.Process)));
        Assert.Equal(c, Assert.Single(NetworkView.Filter(snapshot, NetworkScope.All, NetworkProtocol.Tcp6, false, "", NetworkSort.Protocol)));
        Assert.Empty(NetworkView.Filter(snapshot, NetworkScope.Listeners, NetworkProtocol.All, true, "", NetworkSort.Process));
    }

    [Theory]
    [InlineData(30, 12)]
    [InlineData(40, 15)]
    [InlineData(100, 28)]
    public void NetworkTableFitsViewportAndRetainsSelectedRow(int width, int height)
    {
        var selection = new WorkspaceSelection<NetworkEntry>(e => e.Identity);
        selection.Replace(Enumerable.Range(0, 40).Select(i => Entry("TCP", i, "Очень длинное имя процесса", 100 + i)).ToArray());
        selection.Move(39);
        var (frame, size) = NetworkView.Layout(width, height, NetworkScope.All, NetworkProtocol.All, false,
            NetworkSort.Process, "", false, 40, selection, "Снимок");
        Assert.Equal(height - 1, frame.Lines.Count);
        Assert.All(frame.Lines, line => Assert.True(line.Length <= width - 1));
        Assert.Contains(frame.Lines, l => l.StartsWith("▶"));
        Assert.Contains(frame.Lines, l => l.Contains("R снимок"));
        Assert.True(size > 0);
    }

    [Fact]
    public async Task OverviewKeepsSuccessfulSectionsWhenAnotherReadFails()
    {
        var service = new ControlOverviewService(
            _ => Task.FromResult<IReadOnlyList<NetworkEntry>>([Entry("TCP", 1, "a", 1, external: true)]),
            () => new EtwSessionInventory(DateTimeOffset.Now, false, [], [], "нет доступа"),
            () => throw new IOException("firewall unavailable"),
            _ => Task.FromResult<IReadOnlyList<SessionSummary>>([]),
            _ => Task.FromResult<IReadOnlyList<TelemetryCaptureSummary>>([]));
        var result = await service.ReadAsync(CancellationToken.None);
        Assert.False(result.Complete);
        Assert.Equal(5, result.Parts.Count);
        Assert.Contains(result.Parts, p => p.Name == "Сеть" && p.Error is null && p.Summary.Contains("Записей 1"));
        Assert.Contains(result.Parts, p => p.Name == "ETW" && p.Error == "нет доступа");
        Assert.Contains(result.Parts, p => p.Name == "Firewall" && p.Error == "firewall unavailable");
        Assert.Contains(result.Parts, p => p.Name == "Сессии" && p.Summary == "Архив пуст");
    }

    [Fact]
    public async Task OverviewHonorsCancellationBeforeReading()
    {
        var service = new ControlOverviewService(_ => throw new Exception(), () => throw new Exception(),
            () => throw new Exception(), _ => throw new Exception(), _ => throw new Exception());
        using var token = new CancellationTokenSource();
        token.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ReadAsync(token.Token));
    }
}

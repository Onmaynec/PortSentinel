using System.ComponentModel;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PortSentinel.Models;
using PortSentinel.Services;
using Xunit;

namespace PortSentinel.Tests;

public sealed class StabilityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PortSentinel-tests-" + Guid.NewGuid().ToString("N"));
    private string Reports => Path.Combine(_root, "reports");
    private static DateTimeOffset Stamp => DateTimeOffset.Parse("2026-08-02T13:00:00+00:00");

    public StabilityTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }

    private static EtwNetworkEvent Event(long sequence, string kind = "CONNECT", int pid = 123, int port = 45678) =>
        new(sequence, Stamp, kind, pid, "fixture", "TCP4", "127.0.0.1", port, "127.0.0.1", 443, "fixture");

    [Fact]
    public void BoundedBufferCountsDroppedWithoutConstructingEvents()
    {
        var buffer = new BoundedEventBuffer(10);
        int constructed = 0;
        Parallel.For(0, 1000, _ => buffer.Add(sequence => { constructed++; return Event(sequence); }));
        var (events, received, dropped) = buffer.Snapshot();
        Assert.Equal(10, events.Length);
        Assert.Equal(10, constructed);
        Assert.Equal(1000L, received);
        Assert.Equal(990L, dropped);
        Assert.Equal(Enumerable.Range(1, 10).Select(i => (long)i), events.Select(e => e.Sequence));
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(443, 443)]
    [InlineData(65535, 65535)]
    [InlineData(65536, 0)]
    public void PortsAreNotByteSwapped(int input, int expected) =>
        Assert.Equal(expected, EtwTelemetryService.NormalizePort(input));

    [Fact]
    public void InboundIpv6MapsLocalAndRemoteAndEventTimestamp()
    {
        var e = EtwTelemetryService.MapTcp(7, Stamp.UtcDateTime, "ACCEPT", "TCP6", 10, "fixture",
            IPAddress.Parse("2001:db8::1"), 50001, IPAddress.IPv6Loopback, 443, true);
        Assert.Equal(Stamp, e.Timestamp);
        Assert.Equal("[::1]:443", e.LocalEndpoint);
        Assert.Equal("[2001:db8::1]:50001", e.RemoteEndpoint);
    }

    [Fact]
    public void SnapshotFallbackReportsLimitAndUnknownProviderLoss()
    {
        NetworkEntry entry = new("TCP", "127.0.0.1", 80, "", 0, "LISTEN", 1, "fixture", null, true, false);
        var capture = EtwTelemetryService.CreateSnapshotResult([entry, entry, entry], Stamp, Stamp, 2, false,
            "not elevated", failureKind: EtwSessionFailureKind.NotElevated);
        Assert.Equal(EtwBackendMode.SnapshotFallback, capture.Mode);
        Assert.Equal(3L, capture.ReceivedCount);
        Assert.Equal(1L, capture.DroppedCount);
        Assert.Null(capture.ProviderLostCount);
        Assert.All(capture.Events, e => Assert.Equal("LISTENER", e.Kind));
    }

    [Fact]
    public async Task MissingChecksumIsRejectedBeforeDownload()
    {
        var updater = new GitHubUpdateService("Onmaynec", "PortSentinel", "0.5.8");
        var update = new UpdateCheckResult(UpdateStatus.Available, "fixture", "0.5.9", Package:
            new ReleaseAsset("PortSentinel-0.5.9-win-x64.zip", "https://github.com/Onmaynec/PortSentinel/releases/download/v0.5.9/PortSentinel-0.5.9-win-x64.zip"));
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAndPrepareAsync(update, null, CancellationToken.None));
    }

    [Theory]
    [InlineData(5, (int)EtwSessionFailureKind.AccessDenied)]
    [InlineData(183, (int)EtwSessionFailureKind.NameCollision)]
    [InlineData(1450, (int)EtwSessionFailureKind.ResourceLimit)]
    [InlineData(4201, (int)EtwSessionFailureKind.SessionUnavailable)]
    [InlineData(999, (int)EtwSessionFailureKind.Unknown)]
    public void NativeFailureClassification(int code, int kind)
    {
        var result = EtwSessionGuardService.Classify(new Win32Exception(code));
        Assert.Equal((EtwSessionFailureKind)kind, result.Kind);
        Assert.Equal(code, result.NativeErrorCode);
    }

    [Fact]
    public void NonWin32HresultIsNotMisclassified()
    {
        var result = EtwSessionGuardService.Classify(new COMException("fixture", unchecked((int)0x800400B7)));
        Assert.Equal(EtwSessionFailureKind.Unknown, result.Kind);
        Assert.Null(result.NativeErrorCode);
    }

    [Fact]
    public async Task CleanupRejectsActiveAndUnregisteredSessionsWithoutTouchingEtw()
    {
        var registry = new EtwSessionRegistry(_root);
        var owner = EtwSessionRegistry.CreateOwner();
        registry.Register(owner);
        var guard = new EtwSessionGuardService(Reports);
        Assert.True(guard.IsRegisteredSession(owner.Name));
        Assert.False(guard.IsCleanupCandidate(owner.Name));
        Assert.False(guard.IsCleanupCandidate("PortSentinel-legacy"));
        var result = await guard.CleanupOwnedAsync([owner.Name, "PortSentinel-legacy", "foreign"], CancellationToken.None);
        Assert.Equal(0, result.StoppedCount);
        Assert.Equal(3, result.FailedCount);
    }

    [Fact]
    public async Task CancelledCaptureDoesNotStartEtw()
    {
        var service = new EtwTelemetryService(new NetworkSnapshotService(), Reports);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CaptureAsync(TimeSpan.FromSeconds(5), cancel.Token));
    }

    [Fact]
    public void ChecksumsMustNameThePackageAndContainExactlyOneHash()
    {
        string hash = new('a', 64);
        Assert.Equal(hash, GitHubUpdateService.ParseChecksum(hash + "  package.zip\n", "package.zip"));
        Assert.Throws<InvalidDataException>(() => GitHubUpdateService.ParseChecksum(hash, "package.zip"));
        Assert.Throws<InvalidDataException>(() => GitHubUpdateService.ParseChecksum(hash + " other.zip", "package.zip"));
        Assert.Throws<InvalidDataException>(() => GitHubUpdateService.ParseChecksum("invalid package.zip", "package.zip"));
    }

    [Theory]
    [InlineData("../escape.exe")]
    [InlineData("portsentinel.exe:stream")]
    [InlineData("unknown.dll")]
    public void ArchiveRejectsUnexpectedEntries(string name)
    {
        string zip = Path.Combine(_root, "bad.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry(name).Open())) writer.Write("data");
        Assert.Throws<InvalidDataException>(() => GitHubUpdateService.ExtractSafely(zip, _root));
        Assert.False(File.Exists(Path.Combine(_root, "portsentinel.exe")));
    }

    [Fact]
    public void UpdateRollsBackAllManagedFilesOnVerificationFailure()
    {
        string package = Path.Combine(_root, "package"), app = Path.Combine(_root, "app"), backup = Path.Combine(_root, "backup");
        Directory.CreateDirectory(package);
        Directory.CreateDirectory(app);
        foreach (string name in GitHubUpdateService.PackageFiles)
        {
            File.WriteAllText(Path.Combine(package, name), "new");
            if (name != "LICENSE") File.WriteAllText(Path.Combine(app, name), "old");
        }
        File.WriteAllText(Path.Combine(app, "user.db"), "user data");
        Assert.Throws<InvalidOperationException>(() => PreparedUpdate.ApplyFiles(package, app, backup,
            () => throw new InvalidOperationException("fixture")));
        Assert.False(File.Exists(Path.Combine(app, "LICENSE")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(app, "portsentinel.exe")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(app, "README.md")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(backup, "portsentinel.exe")));
        Assert.Equal("user data", File.ReadAllText(Path.Combine(app, "user.db")));
    }

    [Fact]
    public async Task ExistingArchiveRoundTripAndTimelineExport()
    {
        string db = Path.Combine(_root, "archive.db");
        var archive = new TelemetryArchiveService(db, Reports);
        var events = Enumerable.Range(1, 21).Select(i => Event(i, i == 21 ? "FAIL" : "CONNECT")).ToArray();
        var capture = new EtwCaptureResult(Stamp, Stamp.AddSeconds(5), EtwBackendMode.KernelEtw,
            "received=25; saved=21; dropped=4; providerLost=0", events, 20, 0, 0, 0, true, null, 25, 4, 0);
        long id = await archive.SaveCaptureAsync(capture, CancellationToken.None);
        var loaded = Assert.IsType<TelemetryCapture>(await archive.LoadCaptureAsync(id, CancellationToken.None));
        Assert.Equal(21, loaded.Events.Count);
        Assert.Equal(capture.Status, loaded.Summary.Status);
        var timeline = new TimelineExplorerService(db, Reports);
        var page = await timeline.GetEventsAsync(id, 2, 10, TimelineFilter.Empty, CancellationToken.None);
        Assert.Equal(10, page.Items.Count);
        Assert.Equal(11L, page.Items[0].Sequence);
        var jump = await timeline.FindSequenceAsync(id, 21, 10, TimelineFilter.Empty, CancellationToken.None);
        Assert.Equal(3, jump!.Page);
        string json = await archive.ExportCaptureAsync(loaded, "json", CancellationToken.None);
        using var report = JsonDocument.Parse(File.ReadAllText(json));
        Assert.Equal(1, report.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(21, report.RootElement.GetProperty("events").GetArrayLength());
        string markdown = await archive.ExportCaptureAsync(loaded, "markdown", CancellationToken.None);
        Assert.Contains("dropped=4", File.ReadAllText(markdown));
        var health = new ConnectionHealthService(Reports).Analyze(loaded);
        Assert.Equal(1, health.FailCount);
        Assert.InRange(health.Score, 0, 100);
        var installer = new InstallerWatchService(Reports).Analyze(loaded,
            loaded with { Events = [Event(1, pid: 456, port: 54000)] }, "fixture");
        Assert.Empty(installer.AddedEvents);
    }
}

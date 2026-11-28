using System.Diagnostics;
using System.Net;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using PortSentinel.Models;

namespace PortSentinel.Services;

internal sealed class EtwTelemetryService
{
    private readonly NetworkSnapshotService _network;
    private readonly string _reportsDirectory;
    private readonly EtwSessionRegistry _registry;
    private readonly int _eventLimit;

    public EtwTelemetryService(NetworkSnapshotService network, string reportsDirectory, int? eventLimit = null)
    {
        _network = network;
        _reportsDirectory = reportsDirectory;
        _registry = new EtwSessionRegistry(Path.GetDirectoryName(Path.GetFullPath(reportsDirectory))!);
        _eventLimit = Math.Clamp(eventLimit ?? (int.TryParse(Environment.GetEnvironmentVariable("PORTSENTINEL_EVENT_LIMIT"), out int limit) ? limit : 5000), 1, 100_000);
        Directory.CreateDirectory(_reportsDirectory);
    }

    public EtwCapability Probe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new EtwCapability(false, false, false,
                "ETW доступен только на Windows.");
        }

        bool elevated = IsElevated();
        return new EtwCapability(
            true,
            elevated,
            elevated,
            elevated
                ? "Kernel ETW session доступна. PortSentinel не включает packet capture."
                : "Для управления kernel ETW запустите PortSentinel от администратора; иначе используется snapshot fallback.");
    }

    public async Task<EtwCaptureResult> CaptureAsync(
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        duration = TimeSpan.FromSeconds(Math.Clamp(duration.TotalSeconds, 3, 60));
        EtwCapability capability = Probe();
        if (!capability.CanControlKernelSession)
        {
            return await SnapshotFallbackAsync(
                "Kernel ETW недоступна без повышенных прав.", cancellationToken,
                failureKind: EtwSessionFailureKind.NotElevated);
        }

        var owner = EtwSessionRegistry.CreateOwner();
        try
        {
            return await CaptureKernelAsync(duration, capability, owner, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (kind, native) = EtwSessionGuardService.Classify(ex);
            return await SnapshotFallbackAsync(
                $"ETW capture не завершена: {EtwSessionGuardService.FormatError(ex, native)}", cancellationToken, owner.Name, kind, native);
        }
    }

    public async Task<string> ExportAsync(
        EtwCaptureResult capture,
        string format,
        CancellationToken cancellationToken)
    {
        string extension = format.Equals("json", StringComparison.OrdinalIgnoreCase) ? "json" : "md";
        string stamp = capture.StartedAt.ToString("yyyyMMdd-HHmmss");
        string path = Path.Combine(_reportsDirectory, $"etw-network-{stamp}.{extension}");
        int reconnectCount = capture.Events.Count(item => item.Kind == "RECONNECT");
        int failCount = capture.Events.Count(item => item.Kind == "FAIL");
        int udpSendCount = capture.Events.Count(item => item.Kind == "UDP_SEND");
        int udpReceiveCount = capture.Events.Count(item => item.Kind == "UDP_RECV");
        int ipv6Count = capture.Events.Count(item => IsIpv6(item));
        var protocolCounts = capture.Events
            .GroupBy(item => item.Protocol, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

        if (extension == "json")
        {
            var payload = new
            {
                schemaVersion = 3,
                backend = capture.Mode.ToString(),
                capture.StartedAt,
                capture.EndedAt,
                capture.Status,
                capture.Failure,
                capture.ReceivedCount, capture.DroppedCount, capture.ProviderLostCount, capture.SessionName,
                capture.ConnectCount,
                capture.AcceptCount,
                capture.DisconnectCount,
                capture.RetransmitCount,
                reconnectCount,
                failCount,
                udpSendCount,
                udpReceiveCount,
                ipv6Count,
                protocolCounts,
                privacy = "No packet payload, HTTP body, cookies, tokens or decrypted TLS content is captured.",
                udpLimitation = "Kernel UDP callbacks expose destination-port metadata; source port can be unavailable and is stored as 0.",
                events = capture.Events
            };
            await File.WriteAllTextAsync(path,
                JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }),
                cancellationToken);
            return path;
        }

        var text = new StringBuilder()
            .AppendLine("# PortSentinel ETW Network Capture")
            .AppendLine()
            .AppendLine($"- **Backend:** {capture.Mode}")
            .AppendLine($"- **Started:** {capture.StartedAt:O}")
            .AppendLine($"- **Ended:** {capture.EndedAt:O}")
            .AppendLine($"- **Status:** {Escape(capture.Status)}")
            .AppendLine($"- **Events:** {capture.Events.Count}")
            .AppendLine($"- **Received / dropped / provider lost:** {capture.ReceivedCount} / {capture.DroppedCount} / {capture.ProviderLostCount?.ToString() ?? "unknown"}")
            .AppendLine($"- **TCP connect / accept / disconnect / retransmit / reconnect / fail:** {capture.ConnectCount} / {capture.AcceptCount} / {capture.DisconnectCount} / {capture.RetransmitCount} / {reconnectCount} / {failCount}")
            .AppendLine($"- **UDP send / receive:** {udpSendCount} / {udpReceiveCount}")
            .AppendLine($"- **IPv6 events:** {ipv6Count}")
            .AppendLine()
            .AppendLine("## Protocol coverage")
            .AppendLine();

        foreach ((string protocol, int count) in protocolCounts)
            text.AppendLine($"- **{Escape(protocol)}:** {count}");

        text.AppendLine()
            .AppendLine("> PortSentinel does not capture packet payload, HTTP body, cookies, tokens, or decrypted TLS content.")
            .AppendLine("> UDP source ports may be unavailable in kernel callbacks and are represented as port 0.")
            .AppendLine()
            .AppendLine("| Time | Kind | Process | PID | Protocol | Local | Remote | Note |")
            .AppendLine("|---|---|---|---:|---|---|---|---|");

        foreach (EtwNetworkEvent item in capture.Events)
        {
            text.AppendLine(
                $"| {item.Timestamp:HH:mm:ss.fff} | {Escape(item.Kind)} | {Escape(item.ProcessName)} | {item.ProcessId} | {Escape(item.Protocol)} | {Escape(item.LocalEndpoint)} | {Escape(item.RemoteEndpoint)} | {Escape(item.Note)} |");
        }

        await File.WriteAllTextAsync(path, text.ToString(), cancellationToken);
        return path;
    }

    private async Task<EtwCaptureResult> CaptureKernelAsync(
        TimeSpan duration,
        EtwCapability capability,
        EtwSessionRegistry.Owner owner,
        CancellationToken cancellationToken)
    {
        DateTimeOffset started = DateTimeOffset.Now;
        var events = new BoundedEventBuffer(_eventLimit);
        string sessionName = owner.Name;

        using var session = new TraceEventSession(sessionName, TraceEventSessionOptions.Create | TraceEventSessionOptions.NoRestartOnCreate)
        {
            StopOnDispose = false
        };

        void AddTcp(
            DateTime timestamp,
            string kind,
            string protocol,
            int processId,
            IPAddress sourceAddress,
            int sourcePort,
            IPAddress destinationAddress,
            int destinationPort,
            bool inbound = false)
        {
            events.Add(sequence => MapTcp(sequence, timestamp, kind, protocol, processId,
                ResolveProcessName(processId), sourceAddress, sourcePort, destinationAddress, destinationPort, inbound));
        }

        void AddUdp(
            DateTime timestamp,
            string kind,
            string protocol,
            int processId,
            IPAddress sourceAddress,
            IPAddress destinationAddress,
            int destinationPort,
            int datagramSize,
            bool inbound)
        {
            string source = sourceAddress.ToString();
            string destination = destinationAddress.ToString();
            int port = NormalizePort(destinationPort);
            int size = Math.Max(0, datagramSize);

            events.Add(sequence => new EtwNetworkEvent(
                sequence,
                new DateTimeOffset(timestamp),
                kind,
                processId,
                ResolveProcessName(processId),
                protocol,
                inbound ? destination : source,
                inbound ? port : 0,
                inbound ? source : destination,
                inbound ? 0 : port,
                $"Kernel UDP metadata; datagramSize={size}. Source port может быть недоступен и сохраняется как 0; payload не собирается."));
        }

        void AddFailure(DateTime timestamp, int processId, int protocol, int failureCode)
        {
            events.Add(sequence => new EtwNetworkEvent(
                sequence,
                new DateTimeOffset(timestamp),
                "FAIL",
                processId,
                ResolveProcessName(processId),
                protocol == 6 ? "TCP" : $"IP-PROTO-{protocol}",
                string.Empty,
                0,
                string.Empty,
                0,
                $"Kernel TCP fail event: protocol={protocol}, failureCode={failureCode}. Numeric code сохранён без speculative verdict."));
        }

        session.Source.Kernel.TcpIpConnect += data =>
            AddTcp(data.TimeStamp, "CONNECT", "TCP4", data.ProcessID, data.saddr, data.sport, data.daddr, data.dport);
        session.Source.Kernel.TcpIpAccept += data =>
            AddTcp(data.TimeStamp, "ACCEPT", "TCP4", data.ProcessID, data.saddr, data.sport, data.daddr, data.dport, inbound: true);
        session.Source.Kernel.TcpIpDisconnect += data =>
            AddTcp(data.TimeStamp, "DISCONNECT", "TCP4", data.ProcessID, data.saddr, data.sport, data.daddr, data.dport);
        session.Source.Kernel.TcpIpRetransmit += data =>
            AddTcp(data.TimeStamp, "RETRANSMIT", "TCP4", data.ProcessID, data.saddr, data.sport, data.daddr, data.dport);
        session.Source.Kernel.TcpIpReconnect += data =>
            AddTcp(data.TimeStamp, "RECONNECT", "TCP4", data.ProcessID, data.saddr, data.sport, data.daddr, data.dport);
        session.Source.Kernel.TcpIpFail += data =>
            AddFailure(data.TimeStamp, data.ProcessID, data.Proto, data.FailureCode);

        session.Source.Kernel.TcpIpConnectIPV6 += data =>
            AddTcp(data.TimeStamp, "CONNECT", "TCP6", data.ProcessID, data.saddr, data.sport, data.daddr, data.dport);
        session.Source.Kernel.TcpIpAcceptIPV6 += data =>
            AddTcp(data.TimeStamp, "ACCEPT", "TCP6", data.ProcessID, data.saddr, data.sport, data.daddr, data.dport, inbound: true);
        session.Source.Kernel.TcpIpDisconnectIPV6 += data =>
            AddTcp(data.TimeStamp, "DISCONNECT", "TCP6", data.ProcessID, data.saddr, data.sport, data.daddr, data.dport);
        session.Source.Kernel.TcpIpRetransmitIPV6 += data =>
            AddTcp(data.TimeStamp, "RETRANSMIT", "TCP6", data.ProcessID, data.saddr, data.sport, data.daddr, data.dport);
        session.Source.Kernel.TcpIpReconnectIPV6 += data =>
            AddTcp(data.TimeStamp, "RECONNECT", "TCP6", data.ProcessID, data.saddr, data.sport, data.daddr, data.dport);

        session.Source.Kernel.UdpIpSend += data =>
            AddUdp(data.TimeStamp, "UDP_SEND", "UDP4", data.ProcessID, data.saddr, data.daddr, data.dport, data.dsize, inbound: false);
        session.Source.Kernel.UdpIpRecv += data =>
            AddUdp(data.TimeStamp, "UDP_RECV", "UDP4", data.ProcessID, data.saddr, data.daddr, data.dport, data.dsize, inbound: true);
        session.Source.Kernel.UdpIpSendIPV6 += data =>
            AddUdp(data.TimeStamp, "UDP_SEND", "UDP6", data.ProcessID, data.saddr, data.daddr, data.dport, data.size, inbound: false);
        session.Source.Kernel.UdpIpRecvIPV6 += data =>
            AddUdp(data.TimeStamp, "UDP_RECV", "UDP6", data.ProcessID, data.saddr, data.daddr, data.dport, data.size, inbound: true);

        session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP);
        session.StopOnDispose = true;
        _registry.Register(owner);
        var source = session.Source;
        Task processor = Task.Run(() => source.Process(), CancellationToken.None);
        bool stopped = false;
        try
        {
            Task delay = Task.Delay(duration, cancellationToken);
            Task completed = await Task.WhenAny(processor, delay);
            if (completed == processor)
            {
                await processor; // Ошибки обработчика не маскируются успешным результатом.
                throw new InvalidOperationException("ETW processor завершился раньше установленного времени.");
            }
            await delay;
        }
        finally
        {
            try
            {
                stopped = session.Stop(noThrow: true);
                await processor.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                // Dispose остановит источник; возможное позднее исключение наблюдается.
                _ = processor.ContinueWith(task => { _ = task.Exception; },
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                throw;
            }
            finally
            {
                if (stopped && processor.IsCompleted) _registry.Forget(sessionName);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!stopped) throw new InvalidOperationException("ETW session не подтвердила остановку.");
        var (result, received, dropped) = events.Snapshot();
        long providerLost = Math.Max(0L, source.EventsLost);
        return BuildResult(
            started,
            DateTimeOffset.Now,
            EtwBackendMode.KernelEtw,
            $"Kernel ETW: received={received}; saved={result.Length}; dropped={dropped}; providerLost={providerLost}.",
            result,
            capability.IsElevated,
            null, received, dropped, providerLost, sessionName);
    }

    private async Task<EtwCaptureResult> SnapshotFallbackAsync(
        string reason,
        CancellationToken cancellationToken,
        string? sessionName = null, EtwSessionFailureKind failureKind = EtwSessionFailureKind.Unknown,
        int? nativeCode = null)
    {
        DateTimeOffset started = DateTimeOffset.Now;
        IReadOnlyList<NetworkEntry> snapshot = await _network.CaptureAsync(cancellationToken);
        return CreateSnapshotResult(snapshot, started, DateTimeOffset.Now, _eventLimit, IsElevated(),
            reason, sessionName, failureKind, nativeCode);
    }

    internal static EtwCaptureResult CreateSnapshotResult(
        IReadOnlyList<NetworkEntry> snapshot, DateTimeOffset started, DateTimeOffset ended,
        int limit, bool elevated, string reason, string? sessionName = null,
        EtwSessionFailureKind failureKind = EtwSessionFailureKind.Unknown, int? nativeCode = null)
    {
        EtwNetworkEvent[] events = snapshot.Take(Math.Clamp(limit, 1, 100_000))
            .Select((entry, index) => new EtwNetworkEvent(index + 1, ended,
                entry.IsListener ? "LISTENER" : "SNAPSHOT", entry.ProcessId, entry.ProcessName,
                entry.Protocol, entry.LocalAddress, entry.LocalPort, entry.RemoteAddress, entry.RemotePort, reason))
            .ToArray();
        return BuildResult(started, ended, EtwBackendMode.SnapshotFallback,
            $"Snapshot fallback (не ETW): received={snapshot.Count}; saved={events.Length}; dropped={snapshot.Count - events.Length}; providerLost=unknown.",
            events, elevated, reason, snapshot.Count, snapshot.Count - events.Length, null, sessionName, failureKind, nativeCode);
    }

    internal static EtwNetworkEvent MapTcp(long sequence, DateTime timestamp, string kind, string protocol,
        int processId, string processName, IPAddress source, int sourcePort, IPAddress destination, int destinationPort, bool inbound)
    {
        string note = kind switch
        {
            "RETRANSMIT" => "Повторная передача TCP-сегмента; возможна потеря пакета или congestion.",
            "RECONNECT" => "Kernel TCP reconnect event; повторное установление соединения требует контекста приложения.",
            _ => "Kernel ETW metadata; packet payload не собирается."
        };
        return new EtwNetworkEvent(sequence, new DateTimeOffset(timestamp), kind, processId, processName, protocol,
            (inbound ? destination : source).ToString(), NormalizePort(inbound ? destinationPort : sourcePort),
            (inbound ? source : destination).ToString(), NormalizePort(inbound ? sourcePort : destinationPort), note);
    }

    private static EtwCaptureResult BuildResult(
        DateTimeOffset started,
        DateTimeOffset ended,
        EtwBackendMode mode,
        string status,
        IReadOnlyList<EtwNetworkEvent> events,
        bool elevated,
        string? failure, long received, long dropped, long? providerLost, string? sessionName,
        EtwSessionFailureKind failureKind = EtwSessionFailureKind.None, int? nativeCode = null) =>
        new(
            started,
            ended,
            mode,
            status,
            events,
            events.Count(item => item.Kind == "CONNECT"),
            events.Count(item => item.Kind == "ACCEPT"),
            events.Count(item => item.Kind == "DISCONNECT"),
            events.Count(item => item.Kind == "RETRANSMIT"),
            elevated,
            failure, received, dropped, providerLost, sessionName, failureKind, nativeCode);

    private static bool IsElevated()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity)
                .IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveProcessName(int processId)
    {
        if (processId <= 0)
            return "System";

        try
        {
            using Process process = Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch
        {
            return $"pid-{processId}";
        }
    }

    internal static int NormalizePort(int value) =>
        value is >= 0 and <= 65535 ? value : 0;

    private static bool IsIpv6(EtwNetworkEvent item) =>
        item.Protocol.EndsWith('6') ||
        item.LocalAddress.Contains(':', StringComparison.Ordinal) ||
        item.RemoteAddress.Contains(':', StringComparison.Ordinal);

    private static string Escape(string value) =>
        value.Replace("|", "\\|", StringComparison.Ordinal)
             .Replace("\r", " ", StringComparison.Ordinal)
             .Replace("\n", " ", StringComparison.Ordinal);
}

using PortSentinel.Models;

namespace PortSentinel.Services;

internal sealed class GuardedEtwCaptureService
{
    private readonly EtwTelemetryService _etw;
    private readonly EtwSessionGuardService _guard;

    public GuardedEtwCaptureService(
        EtwTelemetryService etw,
        EtwSessionGuardService guard)
    {
        _etw = etw;
        _guard = guard;
    }

    public async Task<EtwGuardedCaptureResult> CaptureAsync(
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        EtwSessionInventory inventory = _guard.Inspect();
        var attempts = new List<EtwSessionAttempt>();

        EtwCaptureResult first = await RunAttemptAsync(
            1,
            duration,
            attempts,
            cancellationToken);

        EtwCaptureResult final = first;
        EtwSessionFailureKind firstFailure = attempts[0].FailureKind;
        if (first.Mode == EtwBackendMode.SnapshotFallback &&
            firstFailure == EtwSessionFailureKind.NameCollision)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(350), cancellationToken);
            final = await RunAttemptAsync(
                2,
                duration,
                attempts,
                cancellationToken);
        }

        bool fallback = final.Mode == EtwBackendMode.SnapshotFallback;
        string summary = fallback
            ? BuildFallbackSummary(inventory, attempts, final)
            : BuildSuccessSummary(inventory, attempts, final);

        return new EtwGuardedCaptureResult(
            final,
            new EtwSessionDiagnostics(
                inventory,
                attempts,
                fallback,
                summary));
    }

    private async Task<EtwCaptureResult> RunAttemptAsync(
        int number,
        TimeSpan duration,
        ICollection<EtwSessionAttempt> attempts,
        CancellationToken cancellationToken)
    {
        DateTimeOffset started = DateTimeOffset.Now;
        EtwCaptureResult capture = await _etw.CaptureAsync(duration, cancellationToken);
        DateTimeOffset ended = DateTimeOffset.Now;
        bool success = capture.Mode == EtwBackendMode.KernelEtw;
        EtwSessionFailureKind kind = success
            ? EtwSessionFailureKind.None
            : capture.FailureKind;
        int? nativeCode = capture.NativeErrorCode;

        attempts.Add(new EtwSessionAttempt(
            number,
            capture.SessionName ?? "— (ETW не запускалась)",
            started,
            ended,
            success,
            kind,
            nativeCode,
            success
                ? capture.Status
                : capture.Failure ?? capture.Status));
        return capture;
    }

    private static string BuildSuccessSummary(
        EtwSessionInventory inventory,
        IReadOnlyCollection<EtwSessionAttempt> attempts,
        EtwCaptureResult capture) =>
        $"Kernel ETW capture завершена. Attempts={attempts.Count}; active sessions before={inventory.ActiveCount}; " +
        $"owned={inventory.PortSentinelCount}; foreign={inventory.ForeignCount}; events={capture.Events.Count}; dropped={capture.DroppedCount}; providerLost={capture.ProviderLostCount?.ToString() ?? "unknown"}. " +
        "Чужие ETW-сессии не изменялись.";

    private static string BuildFallbackSummary(
        EtwSessionInventory inventory,
        IReadOnlyList<EtwSessionAttempt> attempts,
        EtwCaptureResult capture)
    {
        EtwSessionAttempt last = attempts[^1];
        return $"Использован snapshot fallback. Failure={last.FailureKind}; attempts={attempts.Count}; " +
               $"active sessions before={inventory.ActiveCount}; owned={inventory.PortSentinelCount}; " +
               $"foreign={inventory.ForeignCount}; snapshot events={capture.Events.Count}; dropped={capture.DroppedCount}; providerLost={capture.ProviderLostCount?.ToString() ?? "unknown"}. " +
               "Чужие ETW-сессии не останавливались и не перезапускались.";
    }

}

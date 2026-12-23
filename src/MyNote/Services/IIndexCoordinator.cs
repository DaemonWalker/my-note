namespace MyNote.Services;

public sealed record IndexBarrierResult(IReadOnlyList<string> FailedRelativePaths)
{
    public bool HasFailures => FailedRelativePaths.Count > 0;
}

public interface IIndexCoordinator
{
    long CurrentSequence { get; }
    IndexSnapshot CurrentSnapshot { get; }
    string CurrentStatusText { get; }

    event EventHandler<string>? StatusTextChanged;

    Task<long> StartAsync(CancellationToken cancellationToken = default);

    bool IsBarrierCompleted(long sequence);

    Task<IndexBarrierResult> WaitForBarrierAsync(long sequence, CancellationToken cancellationToken = default);

    Task WaitForIdleAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default);
}

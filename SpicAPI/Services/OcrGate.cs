namespace SpicAPI.Services;

/// <summary>
/// One OCR job at a time per API replica. A scanned page costs several hundred MB while it is rendered,
/// cleaned up and read, and a replica has 2 GiB and one vCPU: two uploads at once were enough to get the
/// container killed (exit 137). Later uploads wait their turn instead of running side by side.
/// </summary>
public static class OcrGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>How long an upload waits for the OCR in front of it before it gives up.</summary>
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(90);

    /// <summary>Largest image, in pixels, handed to the OCR engine. A 300 dpi A4 page is 8.7 million.</summary>
    public const long MaxPixels = 16_000_000;

    /// <summary>
    /// Runs <paramref name="work"/> when no other OCR is running. Throws <see cref="TimeoutException"/> if the
    /// wait is too long; the OCR endpoints are best effort and already answer "nothing read" on any failure.
    /// </summary>
    public static async Task<T> RunAsync<T>(Func<T> work, CancellationToken cancellationToken = default)
    {
        if (!await Gate.WaitAsync(MaxWait, cancellationToken))
            throw new TimeoutException("OCR is busy with other uploads.");
        try
        {
            return work();
        }
        finally
        {
            Gate.Release();
        }
    }
}

using System;
using System.Threading;

namespace AutoCAD.Gateway.Contracts;

/// <summary>
/// Lock-free atomic gate that coalesces redundant wakeup signals (such as Win32 <c>WM_NULL</c> posts)
/// so at most one wakeup is in flight until the consumer drains or the signal attempt fails.
/// </summary>
public sealed class WakeCoalescer
{
    private int _pending;

    /// <summary>Gets a value indicating whether a wakeup signal is currently marked pending.</summary>
    public bool IsPending => Volatile.Read(ref _pending) != 0;

    /// <summary>
    /// Attempts to claim the wakeup slot and invoke <paramref name="signal"/>.
    /// Returns <see langword="false"/> if a wakeup is already pending or if <paramref name="signal"/>
    /// returns <see langword="false"/> (clearing the pending flag so subsequent callers can retry).
    /// </summary>
    /// <param name="signal">Delegate that posts the wakeup and returns <see langword="true"/> on success.</param>
    /// <returns><see langword="true"/> if <paramref name="signal"/> was invoked and succeeded.</returns>
    public bool TrySignal(Func<bool> signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (Interlocked.Exchange(ref _pending, 1) != 0)
        {
            return false;
        }

        bool succeeded = false;
        try
        {
            succeeded = signal();
            return succeeded;
        }
        finally
        {
            if (!succeeded)
            {
                Interlocked.Exchange(ref _pending, 0);
            }
        }
    }

    /// <summary>Clears the pending flag so subsequent callers may post a new wakeup.</summary>
    public void Reset() => Interlocked.Exchange(ref _pending, 0);
}

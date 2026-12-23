using System;
using System.Diagnostics;
using System.Windows.Threading;

namespace Tsuzuki.Local;

/// <summary>How busy the UI thread was during one pass: the blocks the pass sent there, and everything the dispatcher ran.</summary>
internal sealed class UiProbe : IDisposable
{
    private readonly DispatcherHooks hooks;
    private long started, busy, longest, blocks;
    private int depth, operations, blockCount;

    internal UiProbe(Dispatcher dispatcher)
    {
        hooks = dispatcher.Hooks;
        hooks.OperationStarted += Started;
        hooks.OperationCompleted += Completed;
    }

    public void Dispose()
    {
        hooks.OperationStarted -= Started;
        hooks.OperationCompleted -= Completed;
    }

    internal object Totals() => new { busyMs = Ms(busy), longestMs = Ms(longest), operations, blockMs = Ms(blocks), blocks = blockCount };

    /// <summary>Times one block that runs on the dispatcher.</summary>
    internal T Block<T>(Func<T> work)
    {
        long begin = Stopwatch.GetTimestamp();
        try { return work(); }
        finally { blocks += Stopwatch.GetTimestamp() - begin; blockCount++; }
    }

    // An operation that pumps messages contains others; only the outermost counts. The operation that started the pass was
    // already running when the hooks were set, so its end is not matched with a start.
    private void Started(object sender, DispatcherHookEventArgs e) { if (depth++ == 0) started = Stopwatch.GetTimestamp(); }
    private void Completed(object sender, DispatcherHookEventArgs e)
    {
        if (depth == 0 || --depth > 0) return;
        long took = Stopwatch.GetTimestamp() - started;
        busy += took; longest = Math.Max(longest, took); operations++;
    }

    private static double Ms(long ticks) => ticks * 1000d / Stopwatch.Frequency;
}

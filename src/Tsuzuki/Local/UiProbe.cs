using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Tsuzuki.Local;

/// <summary>How long one pass keeps the UI thread busy. It tells the pass's own path, which resumes on the dispatcher after
/// every await, from the blocks its consumers send there, and both from everything the dispatcher ran meanwhile.</summary>
internal sealed class UiProbe : IDisposable
{
    private readonly DispatcherHooks hooks;
    private long started, busy, longest, path, blocks;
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

    internal object Totals() => new { busyMs = Ms(busy), longestMs = Ms(longest), operations, pathMs = Ms(path), blockMs = Ms(blocks), blocks = blockCount };

    /// <summary>Runs the pass so that each continuation of its own path is timed. The order of the work does not change.</summary>
    internal Task<T> Path<T>(Func<Task<T>> pass)
    {
        if (SynchronizationContext.Current is not { } outer) return pass();
        return new Timed(outer, this).Run(pass);
    }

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

    private sealed class Timed(SynchronizationContext outer, UiProbe probe) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback work, object? state) => outer.Post(_ => Run(work, state), null);
        public override void Send(SendOrPostCallback work, object? state) => outer.Send(_ => Run(work, state), null);
        public override SynchronizationContext CreateCopy() => new Timed(outer, probe);

        private void Run(SendOrPostCallback work, object? state)
            => new Timed(outer, probe).Run<object?>(() => { work(state); return null; });

        // The dispatcher gives every operation a context of its own, so a completed await is always posted, never run inside
        // the operation that completed it. A fresh context per callback keeps that.
        internal T Run<T>(Func<T> work)
        {
            var before = Current;
            SetSynchronizationContext(this);
            long begin = Stopwatch.GetTimestamp();
            try { return work(); }
            finally { probe.path += Stopwatch.GetTimestamp() - begin; SetSynchronizationContext(before); }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Translumo.Local;

internal static class ProgressQueueChecks
{
    internal static async Task Run()
    {
        foreach (bool latest in new[] { true, false })
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var produced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var batches = new List<int[]>();
            Channel<int> queue = latest
                ? Channel.CreateBounded<int>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true, SingleWriter = true, AllowSynchronousContinuations = false })
                : Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = true,
                    SingleWriter = false, AllowSynchronousContinuations = false });
            var running = LiveTranslationSession.PumpProgressAsync<int, int>(queue, async (publish, token) => {
                await publish(1);
                await entered.Task.WaitAsync(token);
                await publish(2);
                await publish(3);
                produced.SetResult();
                return 3;
            }, async (reader, token) => {
                while (await reader.WaitToReadAsync(token))
                {
                    var batch = new List<int>();
                    while (reader.TryRead(out int update)) batch.Add(update);
                    batches.Add(batch.ToArray());
                    if (batches.Count == 1)
                    {
                        entered.SetResult();
                        await release.Task.WaitAsync(token);
                    }
                }
            }, CancellationToken.None);
            try
            {
                await produced.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Require(!running.IsCompleted, "The producer must finish while caption preparation remains blocked.");
            }
            finally { release.TrySetResult(); }
            Require(await running.WaitAsync(TimeSpan.FromSeconds(5)) == 3 && batches.Count == 2
                && batches[0].SequenceEqual(new[] { 1 })
                && batches[1].SequenceEqual(latest ? new[] { 3 } : new[] { 2, 3 }),
                "OCR keeps its newest cumulative snapshot; passages arriving during preparation share the next batch.");
        }

        foreach (bool producerFails in new[] { true, false })
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var expected = new InvalidOperationException(producerFails ? "producer failed" : "consumer failed");
            bool producerDrained = false, consumerDrained = false;
            var running = LiveTranslationSession.PumpProgressAsync<int, int>(Channel.CreateUnbounded<int>(),
                async (publish, token) => {
                    try
                    {
                        await entered.Task.WaitAsync(token);
                        if (producerFails) throw expected;
                        await Task.Delay(Timeout.Infinite, token);
                        return 0;
                    }
                    finally { producerDrained = true; }
                }, async (reader, token) => {
                    try
                    {
                        entered.SetResult();
                        if (!producerFails) throw expected;
                        await Task.Delay(Timeout.Infinite, token);
                    }
                    finally { consumerDrained = true; }
                }, CancellationToken.None);
            try { await running.WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("A failed page pump returned success."); }
            catch (InvalidOperationException error) when (ReferenceEquals(error, expected)) { }
            Require(producerDrained && consumerDrained,
                "The original producer/consumer error must propagate after both tasks release their page resources.");
        }

        using (var cancellation = new CancellationTokenSource())
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool producerDrained = false, consumerDrained = false;
            var running = LiveTranslationSession.PumpProgressAsync<int, int>(Channel.CreateUnbounded<int>(),
                async (publish, token) => {
                    try { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); return 0; }
                    finally { producerDrained = true; }
                }, async (reader, token) => {
                    try { while (await reader.WaitToReadAsync(token)) while (reader.TryRead(out _)) { } }
                    finally { consumerDrained = true; }
                }, cancellation.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            try { await running.WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("A canceled page pump returned success."); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            Require(producerDrained && consumerDrained, "Page cancellation must stop and drain both pumps before bitmap/gate disposal.");
        }
        Console.WriteLine("PASS: bounded cumulative OCR queue, passage coalescing, producer/consumer error propagation and cancellation drain.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

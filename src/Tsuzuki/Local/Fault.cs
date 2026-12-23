using System;
using System.IO;

namespace Tsuzuki.Local;

/// <summary>What a failure costs, from least to most (docs/plans/pipeline/run-structure.md, section 4.11). Failures that may pass
/// and lost processes are the worker channel's affair: it tries again and starts anew before anyone here hears of them.</summary>
internal enum Fault
{
    /// <summary>One passage, one patch or one second look goes without a result. The pass goes on.</summary>
    Item,
    /// <summary>The page is given up as it is; what it already shows stays. The page is read again, twice at most.</summary>
    Pass,
    /// <summary>Nothing can go on: the session ends and says why.</summary>
    Fatal
}

/// <summary>One request failed. The code is the worker's word: "output_limit", "invalid" (asking again gives the same answer),
/// "missing" (a file it cannot work without), "protocol", "canceled" or "failed"; or the channel's: "stopped" (the process ended
/// under it, twice) and "lost" (there is no worker any more).</summary>
internal sealed class WorkerException(string code, string message) : InvalidOperationException(message)
{
    internal string Code => code;

    /// <summary>What an error costs whoever can go on without the item it belongs to.</summary>
    internal static Fault Cost(Exception error) => error switch
    {
        WorkerException { Code: "lost" or "missing" } or FileNotFoundException => Fault.Fatal,
        WorkerException => Fault.Item,
        _ => Fault.Pass
    };
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Tsuzuki.Local;

/// <summary>The transport both workers use (WorkerChannel), against a worker that does what each request tells it.</summary>
internal static class ChannelChecks
{
    // {"say":[…]} is sent back as it is; "wait" keeps a request open until {"free":id} names it; "die" ends the process.
    private const string Script = """
import json, msvcrt, os, subprocess, sys, threading
sys.stdin.reconfigure(encoding='utf-8'); sys.stdout.reconfigure(encoding='utf-8')
waiting, deaf = {}, False
def say(value): sys.stdout.write((value if isinstance(value, str) else json.dumps(value)) + '\n'); sys.stdout.flush()
print('a word on stderr', file=sys.stderr, flush=True)
for line in sys.stdin:
    request = json.loads(line)
    if request.get('op') == 'cancel':
        for id in request['ids']:
            if not deaf and waiting.pop(id, None): say({'id': id, 'ev': 'canceled'})
        continue
    id = request['id']
    deaf = deaf or bool(request.get('deaf'))
    if request.get('wait'): waiting[id] = True
    for item in request.get('say', []): say({'id': id, **item} if isinstance(item, dict) else item)
    if 'free' in request: waiting.pop(request['free'], None); say({'id': request['free'], 'ev': 'result', 'by': id})
    if request.get('child'): say({'id': id, 'ev': 'result', 'pid': subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)'],
        stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).pid})
    if request.get('output'): say({'id': id, 'ev': 'result', 'pid': os.getpid(), 'output': msvcrt.get_osfhandle(1)})
    if request.get('die'): os._exit(3)
    if request.get('echo'): say({'id': id, 'ev': 'result', 'pid': os.getpid(), 'gen': request.get('gen'), 'v': request['v']})
""";

    private sealed class Frame : IDisposable { internal volatile bool Gone; public void Dispose() => Gone = true; }

    internal static async Task Run(string python)
    {
        string script = Path.Combine(Path.GetTempPath(), "tsuzuki-channel-" + Guid.NewGuid().ToString("N") + ".py");
        File.WriteAllText(script, Script);
        int lost = 0;
        using var channel = new WorkerChannel("test", "Test worker", () => new ProcessStartInfo(python, $"-u \"{script}\"") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8 }) {
            CancelLimit = TimeSpan.FromSeconds(1), Lost = () => Interlocked.Increment(ref lost) };
        long ids = 0;
        WorkerChannel.Request Send(string body, CancellationToken token = default, IDisposable? owned = null)
            => channel.Send(++ids, JsonNode.Parse(body)!.AsObject(), token, owned);
        static async Task<List<WorkerChannel.Reply>> All(WorkerChannel.Request request)
        {
            var replies = new List<WorkerChannel.Reply>();
            await foreach (var reply in request.Replies) replies.Add(reply);
            return replies;
        }
        static async Task<T> Fails<T>(WorkerChannel.Request request) where T : Exception
        {
            try { await All(request).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (T error) { return error; }
            throw new Exception("A request that had to fail with " + typeof(T).Name + " ended well.");
        }
        async Task<int> Pid() => (await All(Send("""{"echo":true}""")))[^1].Body.GetProperty("pid").GetInt32();
        async Task Until(Func<bool> condition, string what)
        {
            for (int tries = 0; !condition(); tries++) { Require(tries < 1000, "Waited 10 s for: " + what); await Task.Delay(10); }
        }
        try
        {
            // Replies find their request by id, also when the later one ends first and nobody reads the earlier one yet.
            var frame = new Frame();
            var first = Send("""{"wait":true,"say":[{"ev":"progress","n":1},{"ev":"progress","n":2}]}""", owned: frame);
            var second = Send("""{"echo":true}""");
            await second.Sent;
            var echo = (await All(second)).Single();
            int pid = echo.Body.GetProperty("pid").GetInt32();
            Require(echo.Kind == "result" && echo.Body.GetProperty("v").GetInt32() == 2 && !frame.Gone, "A request got no result of its own, or an open one lost its frame.");
            await All(Send($$"""{"free":{{first.Id}},"echo":true}"""));
            var kinds = (await All(first)).Select(reply => reply.Kind).ToArray();
            Require(kinds.SequenceEqual(new[] { "progress", "progress", "result" }) && frame.Gone, "Replies were lost or mixed up: " + string.Join(", ", kinds));

            // An error is its request's own.
            var failed = await Fails<WorkerException>(Send("""{"say":[{"ev":"progress"},{"ev":"error","code":"output_limit","message":"too long"}]}"""));
            Require(failed.Code == "output_limit" && failed.Message.Contains("too long") && await Pid() == pid, "An error lost its code or cost the process.");

            // An answer can overtake the note that the line has left, and an error is an answer.
            var refused = new WorkerChannel.Request(channel, null!, 0, null, default);
            refused.End(failed);
            Require(refused.Sent.IsCompletedSuccessfully, "A request the worker refused counts as never sent.");

            // A cancelled caller leaves at once. Its frame stays until the worker has said its last word, which nobody hears.
            using (var turn = new CancellationTokenSource())
            {
                frame = new Frame();
                var gone = Send("""{"wait":true,"deaf":true}""", turn.Token, frame);
                var other = Send("""{"wait":true}""");
                await other.Sent;
                turn.Cancel();
                var watch = Stopwatch.StartNew();
                await Fails<OperationCanceledException>(gone);
                Require(watch.ElapsedMilliseconds < 500 && !frame.Gone, "A cancelled caller waited for the worker, or its frame went before the worker was done.");
                await All(Send($$"""{"free":{{gone.Id}},"echo":true}"""));
                await Until(() => frame.Gone, "the frame of a cancelled request");
                await All(Send($$"""{"free":{{other.Id}},"echo":true}"""));
                Require((await All(other)).Count == 1 && await Pid() == pid && lost == 0, "A cancel disturbed another request.");
            }

            // A worker that never lets a cancelled request go is ended; what else it had open fails, and the next request gets a new one.
            var stuck = Send("""{"wait":true}""", owned: frame = new Frame());
            var beside = Send("""{"wait":true}""");
            stuck.Dispose();
            var stopped = await Fails<InvalidOperationException>(beside);
            Require(stopped.Message.StartsWith("Test worker stopped.") && frame.Gone && lost == 1, "A hung worker was not ended: " + stopped.Message);
            int next = await Pid();
            Require(next != pid, "No new process was started.");

            // Every line that is not a reply of an open request breaks the process, and only that one.
            foreach (string line in new[] { "\"no JSON at all\"", "{\"ev\":\"result\",\"id\":999}", "{\"ev\":\"news\"}", "{\"ev\":\"result\"},{\"ev\":\"result\"}" })
            {
                pid = next;
                var open = Send("""{"wait":true}""");
                try { await All(Send($$"""{"say":[{{line}}]}""")); } catch (InvalidOperationException) { }
                await Fails<InvalidOperationException>(open);
                next = await Pid();
                Require(next != pid, "The process went on after a line that is no reply: " + line);
            }

            // Its last words are in the message when it ends by itself, and a caller may give it up too.
            Require((await Fails<InvalidOperationException>(Send("""{"die":true}"""))).Message.Contains("a word on stderr"), "The worker's last words were lost.");
            pid = await Pid();
            Send("""{"wait":true}""").Break("The caller could not use it.");
            next = await Pid();
            Require(next != pid, "The process went on after the caller gave it up.");

            // What a process started goes with it, whether it is ended or ends by itself.
            foreach (string end in new[] { """{"wait":true}""", """{"die":true}""" })
            {
                using var child = Process.GetProcessById((await All(Send("""{"child":true}""")))[^1].Body.GetProperty("pid").GetInt32());
                var open = Send(end);
                if (end.Contains("wait")) open.Break("The caller could not use it.");
                await Fails<InvalidOperationException>(open);
                Require(child.WaitForExit(5000), "A worker that is gone left a program behind: " + end);
            }

            // A process that hangs in a driver cannot end and keeps its output open. Nobody waits for that.
            var place = (await All(Send("""{"output":true}""")))[^1].Body;
            using (var worker = Process.GetProcessById(place.GetProperty("pid").GetInt32()))
            {
                Require(DuplicateHandle(worker.Handle, (nint)place.GetProperty("output").GetInt64(), Process.GetCurrentProcess().Handle, out var held, 0, false, 2),
                    "The worker's output could not be held open.");
                using (held)
                {
                    var open = Send("""{"wait":true}""");
                    open.Break("The caller could not use it.");
                    await Fails<InvalidOperationException>(open);
                    Require(await Pid().WaitAsync(TimeSpan.FromSeconds(10)) != worker.Id, "The process that was given up answered.");
                }
            }

            // The page of a request travels with it; the loops that carry it belong to no page.
            Tsuzuki.Local.EventLog.BeginPass(41);
            Require((await All(Send("""{"echo":true}""")))[^1].Body.GetProperty("gen").GetInt32() == 41, "A request does not name its page.");
            using (var early = new CancellationTokenSource())
            {
                early.Cancel(); frame = new Frame();
                try { Send("""{"echo":true}""", early.Token, frame); throw new Exception("A cancelled caller sent a request."); }
                catch (OperationCanceledException) { Require(frame.Gone, "A request that was never sent kept its frame."); }
            }
            Require(channel.Running, "The worker should still be there.");
            await channel.CloseAsync(TimeSpan.FromSeconds(5));
            Require(!channel.Running, "The worker survived the end of its input.");
            try { Send("""{"echo":true}"""); throw new Exception("A closed channel took a request."); } catch (ObjectDisposedException) { }
        }
        finally { channel.Dispose(); File.Delete(script); }
        Console.WriteLine("PASS: requests to a worker end one by one; a cancel, an error or a lost process costs what it must and no more.");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(nint from, nint handle, nint to, out SafeFileHandle copy, uint access, bool inherit, uint options);

    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}

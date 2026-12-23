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
import json, msvcrt, os, subprocess, sys, threading, time
if len(sys.argv) > 1: time.sleep(float(sys.argv[1]))   # loads its models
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
        ProcessStartInfo Launch() => new(python, $"-u \"{script}\"") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8 };
        static TimeSpan[] Times(int count, int ms) => Enumerable.Repeat(TimeSpan.FromMilliseconds(ms), count).ToArray();
        var channel = new WorkerChannel("test", "Test worker", Launch) {
            CancelLimit = TimeSpan.FromSeconds(1), Pauses = Times(99, 20), Lost = _ => Interlocked.Increment(ref lost) };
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
            Frame frame = new(), second;
            var first = Send("""{"wait":true,"say":[{"ev":"progress","n":1},{"ev":"progress","n":2}]}""", owned: frame);
            var quick = Send("""{"echo":true}""");
            await quick.Sent;
            var echo = (await All(quick)).Single();
            int pid = echo.Body.GetProperty("pid").GetInt32();
            Require(echo.Kind == "result" && echo.Body.GetProperty("v").GetInt32() == 2 && !frame.Gone, "A request got no result of its own, or an open one lost its frame.");
            await All(Send($$"""{"free":{{first.Id}},"echo":true}"""));
            var kinds = (await All(first)).Select(reply => reply.Kind).ToArray();
            Require(kinds.SequenceEqual(new[] { "progress", "progress", "result" }), "Replies were lost or mixed up: " + string.Join(", ", kinds));
            await Until(() => frame.Gone, "the frame of a finished request");

            // An error is its request's own.
            var failed = await Fails<WorkerException>(Send("""{"say":[{"ev":"progress"},{"ev":"error","code":"output_limit","message":"too long"}]}"""));
            Require(failed.Code == "output_limit" && failed.Message.Contains("too long") && await Pid() == pid, "An error lost its code or cost the process.");

            // An answer can overtake the note that the line has left, and an error is an answer.
            var refused = new WorkerChannel.Request(channel, 0, "", null, default);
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

            // A worker that never lets a cancelled request go is ended. A new one gets what else it had open, and only that.
            var stuck = Send("""{"wait":true}""", owned: frame = new Frame());
            var beside = Send("""{"wait":true,"say":[{"ev":"progress"}]}""", owned: second = new Frame());
            var heard = new List<string>();
            await foreach (var reply in beside.Replies)
            {
                heard.Add(reply.Kind + reply.Run);
                if (heard[^1] == "progress1") stuck.Dispose();
                if (heard[^1] == "progress2") await All(Send($$"""{"free":{{beside.Id}},"echo":true}"""));   // not before the new process has it
            }
            Require(heard.SequenceEqual(new[] { "progress1", "progress2", "result2" }), "A lost worker's open request was not sent again, or did not say so: " + string.Join(", ", heard));
            await Until(() => frame.Gone && second.Gone, "the frames of a lost worker's requests");
            int next = await Pid();
            Require(next != pid && lost == 1, "No new process was started.");

            // Every line that is not a reply of an open request breaks the process. What was open then goes one at a time, so that only what
            // breaks the next one too is given up.
            foreach (string line in new[] { "\"no JSON at all\"", "{\"ev\":\"result\",\"id\":999}", "{\"ev\":\"news\"}", "{\"ev\":\"result\"},{\"ev\":\"result\"}" })
            {
                pid = next;
                int before = lost;
                var open = Send("""{"wait":true}""");
                var bad = Send($$"""{"say":[{{line}}]}""");
                var later = Send("""{"echo":true}""");
                await Until(() => lost > before, "the end of a process that says what is no reply");
                open.Dispose();
                if (line.Contains("},{")) await All(bad);   // it has ended well before the line too many
                else Require((await Fails<WorkerException>(bad)).Code == "stopped", "A request that was open at two losses was not given up.");
                Require((await All(later).WaitAsync(TimeSpan.FromSeconds(10))).Count == 1, "A request paid for another one that ends the worker.");
                next = await Pid();
                Require(next != pid, "The process went on after a line that is no reply: " + line);
            }

            // A failure that may pass is tried once more in the same process and once in a new one. What else was open is not to blame for
            // it, however often that happens.
            var patient = Send("""{"wait":true}""");
            for (int round = 0; round < 3; round++)
            {
                pid = next;
                var failing = await Fails<WorkerException>(Send("""{"say":[{"ev":"error","code":"failed","message":"no luck"}]}"""));
                next = await Pid();
                Require(failing.Code == "failed" && failing.Message.Contains("no luck") && next != pid, "A failure that lasts did not get its new process, or not its own error.");
            }
            await All(Send($$"""{"free":{{patient.Id}},"echo":true}"""));
            Require((await All(patient)).Count == 1, "Another request paid for one that failed.");

            // What the worker does the slow way is what its last result says.
            await All(Send("""{"say":[{"ev":"result","slow":["reading"]}]}"""));
            Require(channel.Slow.SequenceEqual(new[] { "reading" }), "Nobody heard of the slow way.");
            Require(await Pid() == next && channel.Slow.Length == 0, "The slow way was not over with the next result.");

            // Its last words are in the message when it ends by itself, and a caller may give it up too.
            Require((await Fails<WorkerException>(Send("""{"die":true}"""))).Message.Contains("a word on stderr"), "The worker's last words were lost.");
            pid = await Pid();
            var broken = Send("""{"wait":true}""");
            broken.Break("The caller could not use it.");
            Require((await Fails<WorkerException>(broken)).Message.Contains("could not use it"), "A caller's own word was lost.");
            next = await Pid();
            Require(next != pid, "The process went on after the caller gave it up.");

            // A worker that says nothing about its work is hung.
            using (var silent = new WorkerChannel("test", "Test worker", Launch) { Pauses = Times(3, 20), Silence = TimeSpan.FromSeconds(1) })
            {
                WorkerChannel.Request To(string body) => silent.Send(++ids, JsonNode.Parse(body)!.AsObject(), default);
                await All(To("""{"echo":true}"""));
                Require((await Fails<WorkerException>(To("""{"wait":true,"say":[{"ev":"progress"}]}"""))).Message.Contains("said nothing"), "A silent worker was not ended.");
            }

            // One that still loads cannot answer a cancel, and is not ended for that.
            using (var loading = new WorkerChannel("test", "Test worker", () => { var info = Launch(); info.Arguments += " 2.5"; return info; }) {
                CancelLimit = TimeSpan.FromMilliseconds(500), Lost = _ => Interlocked.Increment(ref lost) })
            {
                int before = lost;
                loading.Send(++ids, JsonNode.Parse("""{"wait":true}""")!.AsObject(), default).Dispose();
                await All(loading.Send(++ids, JsonNode.Parse("""{"echo":true}""")!.AsObject(), default));
                Require(lost == before, "A worker was ended while it loaded.");
            }

            // Between two processes everything waits: a new request too, and a cancel ends at once. After the last pause the worker is given up,
            // and whoever comes later starts a new count.
            using (var dying = new WorkerChannel("test", "Test worker", Launch) { Pauses = new[] { TimeSpan.FromSeconds(1), TimeSpan.Zero, TimeSpan.Zero } })
            {
                WorkerChannel.Request To(string body, CancellationToken token = default, IDisposable? owned = null)
                    => dying.Send(++ids, JsonNode.Parse(body)!.AsObject(), token, owned);
                using var turn = new CancellationTokenSource();
                var last = To("""{"die":true}""");
                await Until(() => !dying.Running, "the end of the worker");
                var watch = Stopwatch.StartNew();
                var late = To("""{"echo":true}""");
                var unsent = To("""{"echo":true}""", turn.Token, frame = new Frame());
                turn.Cancel();
                await Fails<OperationCanceledException>(unsent);
                Require(frame.Gone && watch.ElapsedMilliseconds < 500, "A request that waits for a process was not cancelled at once.");
                Require((await Fails<WorkerException>(last)).Code == "stopped" && (await All(late)).Count == 1 && watch.ElapsedMilliseconds > 700,
                    "A worker was started again without its pause.");
                await Fails<WorkerException>(To("""{"die":true}"""));
                Require((await All(To("""{"echo":true}"""))).Count == 1, "A worker that was given up could not be started anew.");
            }
            using (var none = new WorkerChannel("test", "Test worker", () => new ProcessStartInfo(Path.Combine(Path.GetTempPath(), "no-such-program.exe")) { UseShellExecute = false }))
                try { none.Send(++ids, new JsonObject(), default); throw new Exception("A program that is not there was started."); }
                catch (WorkerException missing) { Require(missing.Code == "lost", "A missing program is not the end: " + missing.Code); }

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

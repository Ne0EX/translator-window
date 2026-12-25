using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Tsuzuki.Local;

internal static class ModelWarmupChecks
{
    private static string FakeInstall()
    {
        string root = Path.Combine(Path.GetTempPath(), "tsuzuki-warmup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, ".venv", "Scripts"));
        Directory.CreateDirectory(Path.Combine(root, "models", "hy-mt2"));
        File.WriteAllText(Path.Combine(root, ".venv", "Scripts", "python.exe"), "");
        File.WriteAllText(Path.Combine(root, "models", "hy-mt2", "test.gguf"), "");
        return root;
    }

    // Holds the real window open over the stand-in workers until it is closed, so tests/window-contract-check.ps1 can drive it.
    internal static async Task Show()
    {
        string root = FakeInstall();
        ScreenCapture.Marker = 6;   // a page with no text, so a session started here idles until it is stopped
        // For screenshots: more installed models, one with a very long name, to see how the list wraps.
        if (Environment.GetEnvironmentVariable("TSUZUKI_SHOW_LONG_TEXT") is { Length: > 0 })
            foreach (var (name, gigabytes) in new[] { ("Hy-MT2-1.8B-Instruct-Q4_K_M", 0.9), ("Community-Merge-Hy-MT2-7B-Instruct-Japanese-Thai-Fine-Tuned-v3-Q5_K_M-imatrix", 1.6) })
            {
                Directory.CreateDirectory(Path.Combine(root, "models", name));
                using var file = File.Create(Path.Combine(root, "models", name, name + ".gguf"));
                file.SetLength((long)(gigabytes * 1073741824));
            }
        var closed = new TaskCompletionSource();
        var window = new LocalWindow(root, restoreSettings: false);
        window.Closed += (_, _) => closed.SetResult();
        window.Show();
        await closed.Task;
        Directory.Delete(root, recursive: true);
    }

    internal static async Task Run()
    {
        string root = FakeInstall();
        var window = new LocalWindow(root, restoreSettings: false) { ShowActivated = false, Width = 490, Height = 580 };
        T Field<T>(string name) => (T)typeof(LocalWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
        Task Prepared() => Field<Task>("preparation");
        try
        {
            await CheckRehearsal(root);
            window.Show();
            await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            await Prepared();
            var fast = Field<SpatialOcr>("preparedOcr");
            Require(SpatialOcr.Warmed.Contains(fast) && !fast.Reading.Inpainting,
                "App load warms the Fast OCR worker before Start.");
            var translator = Field<LocalTranslator>("translator");
            Require(translator.Parallelism == 4, "App load warms the translator before Start.");
            Field<ListBox>("readingMode").SelectedIndex = 1;
            await Prepared();
            var best = Field<SpatialOcr>("preparedOcr");
            Require(fast.Shutdown is not null && translator.Disposed && !ReferenceEquals(fast, best)
                && best.Reading.Inpainting && SpatialOcr.Warmed.Contains(best),
                "Changing to Best releases Fast workers and warms the inpainting configuration.");

            typeof(LocalWindow).GetField("area", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, new Rectangle(0, 0, 640, 480));
            // At the minimum width, where the heading wraps and the lock note has the least room.
            double Cards() { window.UpdateLayout(); return Field<ListBox>("mode").TranslatePoint(default, window).Y; }
            double idle = Cards();
            var started = (Task)typeof(LocalWindow).GetMethod("StartAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null)!;
            await Task.Delay(30);
            Require(Field<SpatialOcr?>("preparedOcr") is null && ReferenceEquals(SpatialOcr.Warmed[^1], best),
                "Start transfers the warmed OCR worker to the session without constructing a cold replacement.");
            Require(Field<System.Collections.Generic.List<UIElement>>("lockNotes")[0].IsVisible && Cards() == idle,
                "While reading, the Read page shows its lock note and the choice cards stay where they were.");
            Field<Button>("stop").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await started;
            Require(best.Shutdown is not null && Field<SpatialOcr?>("preparedOcr") is null,
                "Stop releases the transferred worker without starting a new warmup.");
            Require(Cards() == idle, "After Stop the choice cards are where they were before Start.");

            Require(!window.Fail(new InvalidOperationException("nothing runs")), "Without a translation an uncaught error is not the window's.");
            started = (Task)typeof(LocalWindow).GetMethod("StartAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null)!;
            await Task.Delay(30);
            Require(window.Fail(new InvalidOperationException("an uncaught error")), "An uncaught error found no translation to end.");
            await started;
            Require(Field<TextBlock>("status").Text.StartsWith("an uncaught error", StringComparison.Ordinal) && Field<Button>("start").IsEnabled,
                "An uncaught error must end the translation, say why, and leave the program ready.");

            if (ResourceProbe.HasGpu)
            {
                // The page that the rehearsal reads never ends.
                (ScreenCapture.Marker, SpatialOcr.FirstProgressiveChunk, SpatialOcr.ProgressiveFinal) = (9, new(), new());
                Field<ComboBox>("readingMode").SelectedIndex = 0;
                var rehearsed = Field<SpatialOcr>("preparedOcr");
                await SpatialOcr.FirstProgressiveChunk.Task.WaitAsync(TimeSpan.FromSeconds(30));
                started = (Task)typeof(LocalWindow).GetMethod("StartAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null)!;
                for (int wait = 0; Field<SpatialOcr?>("preparedOcr") is not null && wait < 200; wait++) await Task.Delay(50);
                Require(Field<SpatialOcr?>("preparedOcr") is null && Field<object?>("rehearsal") is null && rehearsed.Shutdown is null && !started.IsCompleted,
                    "Start must end the rehearsal and take over its workers.");
                (ScreenCapture.Marker, SpatialOcr.FirstProgressiveChunk, SpatialOcr.ProgressiveFinal) = (0, null, null);
                Field<Button>("stop").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await started;
                Field<ComboBox>("readingMode").SelectedIndex = 1;
                await Prepared();
            }
            else Console.WriteLine("Without a graphics card the window rehearses nothing, so its Start during a rehearsal was not checked.");

            SpatialOcr.WarmupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Field<ListBox>("readingMode").SelectedIndex = 0;
            var abandoned = Field<SpatialOcr>("preparedOcr");
            Field<ListBox>("readingMode").SelectedIndex = 1;
            Field<ListBox>("readingMode").SelectedIndex = 0;
            window.Close();
            await Prepared();
            await Task.Delay(30);
            Require(abandoned.Shutdown is not null && Field<SpatialOcr?>("preparedOcr") is null,
                "Rapid mode changes and Close cancel pending warmup and release abandoned workers.");
            Console.WriteLine("Model warmup lifecycle passed.");
        }
        finally
        {
            SpatialOcr.WarmupGate = null;
            window.Close();
            await Prepared();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The made-up page goes through a whole pass. Neither a failure of it nor a cancel reaches the caller.</summary>
    private static async Task CheckRehearsal(string root)
    {
        EventLog.Open(Path.Combine(root, "log"));
        string log = EventLog.FilePath ?? throw new Exception("This check needs the event log; unset " + EventLog.Switch + ".");
        using var cancellation = new CancellationTokenSource();
        Task Play() => Rehearsal.RunAsync(new SpatialOcr(), new LocalTranslator(), "ja-comic", "th", overwrite: true,
            new CaptionStyleOptions(CaptionRole.Auto), cancellation.Token).WaitAsync(TimeSpan.FromSeconds(30));
        ScreenCapture.Marker = 9;
        try
        {
            await Play();
            (LocalTranslator.Failure, LocalTranslator.FailureGate) = (new WorkerException("lost", "The worker is gone."), new());
            LocalTranslator.FailureGate.SetResult();
            await Play();
            LocalTranslator.Failure = null;
            (SpatialOcr.FirstProgressiveChunk, SpatialOcr.ProgressiveFinal) = (new(), new());
            var held = Play();
            await SpatialOcr.FirstProgressiveChunk.Task;
            cancellation.Cancel();
            await held;
            await Play();   // nothing starts after a cancel
        }
        finally
        {
            (ScreenCapture.Marker, LocalTranslator.Failure, SpatialOcr.FirstProgressiveChunk, SpatialOcr.ProgressiveFinal) = (0, null, null, null);
            EventLog.Close();
        }
        var events = File.ReadLines(log).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        var ended = events.Where(item => item.GetProperty("ev").GetString() == "pass.end").ToArray();
        Require(ended.Select(item => item.GetProperty("data").GetProperty("outcome").GetString()).SequenceEqual(new[] { "ready", "ready", "failed", "canceled" })
            && ended.All(item => item.GetProperty("gen").GetInt32() == Rehearsal.Generation)
            && events.Any(item => item.GetProperty("ev").GetString() == "pass.render" && item.GetProperty("pass").GetInt32() == ended[0].GetProperty("pass").GetInt32()),
            "The rehearsal must read, translate and draw its page twice, and end quietly when it fails or is cancelled: "
            + string.Join(", ", ended.Select(item => item.GetProperty("data").GetRawText())));
        Console.WriteLine("PASS: the rehearsal takes its page through two whole passes; its failure and its cancel stay with it.");
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new Exception(message);
    }
}

namespace Tsuzuki
{
    public sealed class SelectionAreaWindow : Window
    {
        public RectangleF SelectedArea { get; } = new();
    }
}

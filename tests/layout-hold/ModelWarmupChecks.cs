using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Translumo.Local;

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

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new Exception(message);
    }
}

namespace Translumo
{
    public sealed class SelectionAreaWindow : Window
    {
        public RectangleF SelectedArea { get; } = new();
    }
}

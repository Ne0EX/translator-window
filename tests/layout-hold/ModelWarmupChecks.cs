using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Tsuzuki.Local;

internal static class ModelWarmupChecks
{
    internal static async Task Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "tsuzuki-warmup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, ".venv", "Scripts"));
        Directory.CreateDirectory(Path.Combine(root, "models", "hy-mt2"));
        File.WriteAllText(Path.Combine(root, ".venv", "Scripts", "python.exe"), "");
        File.WriteAllText(Path.Combine(root, "models", "hy-mt2", "test.gguf"), "");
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
            Field<ComboBox>("readingMode").SelectedIndex = 1;
            await Prepared();
            var best = Field<SpatialOcr>("preparedOcr");
            Require(fast.Shutdown is not null && translator.Disposed && !ReferenceEquals(fast, best)
                && best.Reading.Inpainting && SpatialOcr.Warmed.Contains(best),
                "Changing to Best releases Fast workers and warms the inpainting configuration.");

            typeof(LocalWindow).GetField("area", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, new Rectangle(0, 0, 640, 480));
            var started = (Task)typeof(LocalWindow).GetMethod("StartAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null)!;
            await Task.Delay(30);
            Require(Field<SpatialOcr?>("preparedOcr") is null && ReferenceEquals(SpatialOcr.Warmed[^1], best),
                "Start transfers the warmed OCR worker to the session without constructing a cold replacement.");
            Field<Button>("stop").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await started;
            Require(best.Shutdown is not null && Field<SpatialOcr?>("preparedOcr") is null,
                "Stop releases the transferred worker without starting a new warmup.");

            Require(!window.Fail(new InvalidOperationException("nothing runs")), "Without a translation an uncaught error is not the window's.");
            started = (Task)typeof(LocalWindow).GetMethod("StartAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null)!;
            await Task.Delay(30);
            Require(window.Fail(new InvalidOperationException("an uncaught error")), "An uncaught error found no translation to end.");
            await started;
            Require(Field<TextBlock>("status").Text.StartsWith("an uncaught error", StringComparison.Ordinal) && Field<Button>("start").IsEnabled,
                "An uncaught error must end the translation, say why, and leave the program ready.");

            SpatialOcr.WarmupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Field<ComboBox>("readingMode").SelectedIndex = 0;
            var abandoned = Field<SpatialOcr>("preparedOcr");
            Field<ComboBox>("readingMode").SelectedIndex = 1;
            Field<ComboBox>("readingMode").SelectedIndex = 0;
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

namespace Tsuzuki
{
    public sealed class SelectionAreaWindow : Window
    {
        public RectangleF SelectedArea { get; } = new();
    }
}

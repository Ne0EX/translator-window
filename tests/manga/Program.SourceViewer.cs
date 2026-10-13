using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

internal static partial class Program
{
    private static readonly JsonSerializerOptions ViewerJson = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static string ViewerValue(string[] args, string option)
    {
        int index = Array.IndexOf(args, option);
        if (index < 0 || index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"{option} needs an explicit value.");
        return args[index + 1];
    }

    private static ViewerPage[] ViewerPages(string folder)
    {
        Require(Directory.Exists(folder), "The frozen local PNG page folder must exist.");
        var files = Directory.GetFiles(folder, "page-*.png").OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToArray();
        Require(files.Length > 0, "The source viewer needs at least one page-*.png source page.");
        return files.Select(path => {
            using var stream = File.OpenRead(path);
            return new ViewerPage(Path.GetFullPath(path), Convert.ToHexString(SHA256.HashData(stream)));
        }).ToArray();
    }

    private static BitmapImage ViewerBitmap(ViewerPage page)
    {
        using var stream = File.OpenRead(page.Path);
        Require(Convert.ToHexString(SHA256.HashData(stream)) == page.Sha256, "A frozen source page changed; start a new viewer inventory.");
        stream.Position = 0;
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
        Require(decoder is PngBitmapDecoder && decoder.Frames.Count == 1
            && (long)decoder.Frames[0].PixelWidth * decoder.Frames[0].PixelHeight <= 16_000_000,
            "Source pages must be single PNG images of at most 16 million pixels.");
        stream.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = stream; bitmap.EndInit(); bitmap.Freeze();
        return bitmap;
    }

    private static int RunSourceViewer(string[] args)
    {
        try
        {
            string root = Path.GetFullPath(ViewerValue(args, "--root"));
            Require(Directory.Exists(root), "The explicit repository root must exist.");
            string folder = Path.GetFullPath(Path.Combine(root, ViewerValue(args, "--pages")));
            var pages = ViewerPages(folder);
            string inventory = Path.Combine(root, ".cache", "source-viewer", DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff") + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(inventory);
            File.WriteAllText(Path.Combine(inventory, "manifest.json"), JsonSerializer.Serialize(new {
                schemaVersion = 1, mode = "source-only", root, folder, pages,
                assemblyVersion = typeof(Program).Assembly.FullName,
                moduleId = typeof(Program).Assembly.ManifestModule.ModuleVersionId,
                order = "page-*.png; filename-ordinal-ignore-case; use zero-padded page numbers; detail crops excluded",
                sourcePixelsAt100Percent = "one image pixel per physical display pixel",
                limitation = "Source-only viewer evidence does not establish caption visibility, meaning, safe placement or flicker."
            }, ViewerJson));
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.Run(new SourceViewerWindow(pages, inventory));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            MessageBox.Show(error.Message, "Local manga source viewer", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    private sealed record ViewerPage(string Path, string Sha256);

    private sealed class SourceViewerWindow : Window
    {
        private readonly ViewerPage[] pages;
        private readonly string inventory;
        private readonly Image image = new() { Stretch = Stretch.Fill, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        private readonly ScrollViewer scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Brushes.White };
        private int pageIndex;
        private double zoom = 1;
        private BitmapImage? bitmap;

        public SourceViewerWindow(ViewerPage[] sourcePages, string evidenceDirectory)
        {
            pages = sourcePages; inventory = evidenceDirectory;
            Title = "Local manga source viewer"; Background = Brushes.White; ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = true; WindowStartupLocation = WindowStartupLocation.Manual;
            WindowStyle = WindowStyle.None;
            scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
            scroll.Content = image; Content = scroll;
            Loaded += (_, _) => {
                var screen = Forms.Screen.PrimaryScreen?.WorkingArea ?? throw new InvalidOperationException("No primary screen is available.");
                var bounds = new Drawing.Rectangle(screen.Left + 40, screen.Top + 60,
                    Math.Min(1200, screen.Width - 80), Math.Min(1200, screen.Height - 120));
                Require(SetWindowPos(new WindowInteropHelper(this).Handle, nint.Zero, bounds.X, bounds.Y,
                    bounds.Width, bounds.Height, 0x0044), "Could not position the source viewer.");
                LoadPage(0);
            };
            DpiChanged += (_, _) => ChangeZoom(zoom);
            PreviewKeyDown += (_, key) => {
                try
                {
                    if (key.Key == Key.Left) ChangePage(-1);
                    else if (key.Key == Key.Right) ChangePage(1);
                    else if (key.Key == Key.PageUp) scroll.ScrollToVerticalOffset(Math.Max(0, scroll.VerticalOffset - scroll.ViewportHeight * 0.9));
                    else if (key.Key == Key.PageDown) scroll.ScrollToVerticalOffset(scroll.VerticalOffset + scroll.ViewportHeight * 0.9);
                    else if (key.Key == Key.Home) scroll.ScrollToTop();
                    else if (key.Key is Key.OemPlus or Key.Add) ChangeZoom(1.25);
                    else if (key.Key is Key.OemMinus or Key.Subtract or Key.D0 or Key.NumPad0) ChangeZoom(1);
                    else if (key.Key == Key.S) SaveEvidence();
                    else if (key.Key == Key.Escape) Close();
                    else return;
                    key.Handled = true;
                }
                catch (Exception error) { MessageBox.Show(this, error.Message, Title); }
            };
        }

        private void ChangePage(int delta)
        {
            int next = Math.Clamp(pageIndex + delta, 0, pages.Length - 1);
            if (next == pageIndex) return;
            LoadPage(next);
        }
        private void LoadPage(int index)
        {
            var nextBitmap = ViewerBitmap(pages[index]);
            pageIndex = index; bitmap = nextBitmap; image.Source = bitmap;
            ChangeZoom(zoom); scroll.ScrollToTop(); scroll.ScrollToLeftEnd();
        }
        private void ChangeZoom(double value)
        {
            zoom = value;
            if (bitmap is null) return;
            var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice
                ?? throw new InvalidOperationException("Source viewer has no physical display transform.");
            image.Width = bitmap.PixelWidth * transform.M11 * zoom;
            image.Height = bitmap.PixelHeight * transform.M22 * zoom;
            Title = $"Local manga source viewer | {pageIndex + 1}/{pages.Length} | {Path.GetFileName(pages[pageIndex].Path)} | {zoom:P0}";
            UpdateLayout();
        }
        internal void VerifyNavigation()
        {
            UpdateLayout();
            ChangePage(1); UpdateLayout();
            Require(Title.Contains("page-02.png", StringComparison.Ordinal), "Next must show the next frozen filename.");
            var scale = PresentationSource.FromVisual(this)!.CompositionTarget!.TransformToDevice;
            Require(Math.Abs(image.ActualWidth * scale.M11 - 16) < 0.1, "100% must map each image pixel to one physical display pixel.");
            Require(Math.Abs(image.ActualHeight * scale.M22 - 1536) < 0.1, "The 1536-pixel page must retain native height at 100%.");
            void Press(Key key)
            {
                RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, 0, key)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                UpdateLayout();
            }
            Press(Key.PageDown);
            Require(scroll.VerticalOffset > 0, "The 1536-pixel source page must scroll at 100%.");
            Press(Key.PageUp);
            Require(scroll.VerticalOffset == 0, "PageUp reversal must restore the exact source position at 100%.");
            Press(Key.PageDown);
            Require(scroll.VerticalOffset > 0, "The source page must scroll again before Home.");
            Press(Key.Home);
            Require(scroll.VerticalOffset == 0, "Home must restore the exact source position at 100%.");
            ChangeZoom(1.25); UpdateLayout();
            Require(Math.Abs(image.ActualWidth * scale.M11 - 20) < 0.1, "125% must enlarge source pixels predictably.");
            ChangeZoom(1); ChangePage(-1); UpdateLayout();
            Require(Title.Contains("page-01.png", StringComparison.Ordinal), "Prev and zoom return must restore the original page identity.");
            SaveEvidence();
            using var report = JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(inventory, "*.json").Single()));
            Require(report.RootElement.GetProperty("mode").GetString() == "source-only"
                && report.RootElement.GetProperty("zoom").GetDouble() == 1
                && report.RootElement.GetProperty("sourceViewportBounds")[2].GetInt32() > 0,
                "Saved evidence must identify the actual source-only viewport and zoom.");
        }

        private void SaveEvidence()
        {
            UpdateLayout();
            var toDevice = PresentationSource.FromVisual(this)!.CompositionTarget!.TransformToDevice;
            var origin = scroll.PointToScreen(new Point(0, 0));
            int width = (int)Math.Round(scroll.ActualWidth * toDevice.M11);
            int height = (int)Math.Round(scroll.ActualHeight * toDevice.M22);
            Require(width > 0 && height > 0 && (long)width * height <= 16_000_000, "Source viewport exceeds the diagnostic pixel limit.");
            var rendered = new RenderTargetBitmap(width, height, 96 * toDevice.M11, 96 * toDevice.M22, PixelFormats.Pbgra32);
            rendered.Render(scroll);
            string id = DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff") + "-" + Guid.NewGuid().ToString("N");
            string png = Path.Combine(inventory, id + ".source-viewport.png");
            using (var stream = File.Create(png)) { var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(rendered)); encoder.Save(stream); }
            File.WriteAllText(Path.Combine(inventory, id + ".json"), JsonSerializer.Serialize(new {
                schemaVersion = 1, mode = "source-only", pageIndex, page = pages[pageIndex], zoom,
                horizontalOffsetDip = scroll.HorizontalOffset, verticalOffsetDip = scroll.VerticalOffset,
                sourceViewportBounds = new[] { (int)Math.Round(origin.X), (int)Math.Round(origin.Y), width, height },
                displayScale = new[] { toDevice.M11, toDevice.M22 }, sourcePixels = new[] { bitmap!.PixelWidth, bitmap.PixelHeight },
                sourceViewportEvidence = Path.GetFileName(png), sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(png))),
                limitation = "This is the source-only WPF viewport; no caption layer/compositor or translation acceptance is captured. Exclude diagnostic export from timed reading."
            }, ViewerJson));
            Title += " | Source evidence saved";
        }
    }

    private static int VerifySourceViewer()
    {
        string folder = Path.Combine(Path.GetTempPath(), "translumo-source-viewer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            foreach (string name in new[] { "page-10.png", "page-02.png", "page-01.png" })
            {
                int height = name == "page-02.png" ? 1536 : 24;
                var pixels = Enumerable.Repeat((byte)255, 16 * height * 4).ToArray();
                var bitmap = BitmapSource.Create(16, height, 144, 144, PixelFormats.Bgra32, null, pixels, 16 * 4);
                using var stream = File.Create(Path.Combine(folder, name));
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); encoder.Save(stream);
            }
            var pages = ViewerPages(folder);
            Require(pages.Select(page => Path.GetFileName(page.Path)).SequenceEqual(new[] { "page-01.png", "page-02.png", "page-10.png" }), "Viewer pages must retain declared filename order.");
            var image = ViewerBitmap(pages[0]);
            Require(image.PixelWidth == 16 && image.PixelHeight == 24 && image.IsFrozen, "Viewer must load actual frozen source pixels regardless of encoded DPI.");
            var evidence = Path.Combine(folder, "evidence"); Directory.CreateDirectory(evidence);
            var window = new SourceViewerWindow(pages, evidence);
            try
            {
                window.Show(); window.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                window.VerifyNavigation();
            }
            finally { window.Close(); }
            File.AppendAllText(pages[0].Path, "changed");
            bool rejected = false;
            try { ViewerBitmap(pages[0]); } catch { rejected = true; }
            Require(rejected, "Changed source bytes must reject the frozen inventory.");
            rejected = false;
            try { ViewerValue(new[] { "--root", "--pages" }, "--root"); } catch { rejected = true; }
            Require(rejected, "Viewer flags require explicit root/folder values.");
            Console.WriteLine("PASS source viewer: filename order, native pixels/encoded DPI, frozen asset identity, actual WPF page/scroll/zoom/source evidence and malformed argument checks; no models or captions.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally
        {
            foreach (string path in Directory.GetFiles(folder)) File.Delete(path);
            string evidence = Path.Combine(folder, "evidence");
            if (Directory.Exists(evidence))
            {
                foreach (string path in Directory.GetFiles(evidence)) File.Delete(path);
                Directory.Delete(evidence);
            }
            Directory.Delete(folder);
        }
    }
}

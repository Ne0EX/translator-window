using System;

using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;
using Rectangle = System.Drawing.Rectangle;

namespace Tsuzuki.Local;

public sealed class LocalWindow : Window
{
    private readonly ComboBox readingMode = new() { ItemsSource = new[] { "Fast", "Best quality", "Custom" }, SelectedIndex = 0 };
    private readonly CheckBox inpainting = new() { Content = "Inpainting" };
    private readonly CheckBox autoStyling = new() { Content = "Auto-styling" };
    private readonly StackPanel custom = new();
    private readonly TextBlock modeDescription = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private bool modeNoticeShown;
    private readonly ComboBox mode = new() { ItemsSource = new[] { "Selected area", "Window", "Screen" }, SelectedIndex = 0 };
    private readonly ComboBox style = new() { ItemsSource = new[] { "Subtitle overlay — beside text", "Subtitle overwrite — cover text" }, SelectedIndex = 1 };
    private readonly ComboBox captionRole = new() { ItemsSource = Enum.GetValues<CaptionRole>(), SelectedItem = CaptionRole.Auto };
    private readonly ComboBox captionTypeface = new() { ItemsSource = new[] { "Auto" }.Concat(ThaiTypefaces), SelectedIndex = 0 };
    private readonly ComboBox captionWeight = new() { ItemsSource = new[] { "Auto" }.Concat(Enum.GetNames<CaptionWeight>()), SelectedItem = "Auto" };
    private readonly TextBox captionForeground = new() { Text = "Auto" };
    private readonly ComboBox captionEffect = new() { ItemsSource = new[] { "Auto" }.Concat(Enum.GetNames<CaptionEffect>()), SelectedItem = "Auto" };
    private readonly ComboBox source = new() { ItemsSource = Languages, DisplayMemberPath = "Name", SelectedValuePath = "Code", SelectedValue = "ja" };
    private readonly ComboBox target = new() { ItemsSource = Languages, DisplayMemberPath = "Name", SelectedValuePath = "Code", SelectedValue = "th" };
    private readonly ComboBox windows = new() { DisplayMemberPath = "Title", MinWidth = 240 };
    private readonly ComboBox screens = new() { DisplayMemberPath = "DeviceName", ItemsSource = Forms.Screen.AllScreens, SelectedIndex = 0 };
    private readonly CheckBox comics = new() { Content = "Manga / webtoon text detection", IsChecked = true, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Slider padding = new() { Minimum = 0, Maximum = 30, Value = 6, TickFrequency = 1, IsSnapToTickEnabled = true };
    private readonly TextBox python = new(), model = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Text = "Choose what to capture, then start." };
    private readonly TextBlock areaDescription = new() { Text = "No area selected", Margin = new Thickness(10, 5, 0, 0) };
    private readonly Button start = new() { Content = "Start translation", Padding = new Thickness(20, 9, 20, 9) };
    private readonly Button stop = new() { Content = "Stop", IsEnabled = false, Padding = new Thickness(20, 9, 20, 9), Margin = new Thickness(10, 0, 0, 0) };
    private readonly StackPanel settings = new();
    private readonly SubtitleOverlay overlay = new();
    private readonly string root;
    private Rectangle area;
    private CancellationTokenSource? cancellation;
    private Exception? uncaught;
    private Task? running;
    private LocalTranslator? translator;
    private SpatialOcr? preparedOcr;
    private Task preparation = Task.CompletedTask;
    private CancellationTokenSource? preparationCancellation, rehearsal;
    private Exception? preparationError;
    private (string Python, string Model, string Source, string Target, bool Comics, ReadingSessionOptions Reading)? preparedConfiguration;
    private readonly bool restoreSettings;
    private bool closing;
    private static readonly LanguageChoice[] Languages =
    {
        new("ja", "Japanese"), new("ko", "Korean"), new("en", "English"), new("th", "Thai")
    };
    private static readonly string[] ThaiTypefaces = AvailableThaiTypefaces();

    public LocalWindow() : this(FindRoot(), true) { }

    internal LocalWindow(string root, bool restoreSettings)
    {
        this.root = root;
        this.restoreSettings = restoreSettings;
        Title = $"Tsuzuki {typeof(LocalWindow).Assembly.GetName().Version?.ToString(3)}";
        Width = 610; Height = 790; MinWidth = 490; MinHeight = 580;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14; Background = Brushes.WhiteSmoke;
        var panel = new StackPanel { Margin = new Thickness(26) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(new TextBlock { Text = "Read in your language", FontSize = 28, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = "On-device recognition and translation", Foreground = Brushes.DimGray, Margin = new Thickness(0, 4, 0, 20) });
        panel.Children.Add(settings);
        AddField("Reading mode", readingMode);
        settings.Children.Add(modeDescription);
        readingMode.SelectionChanged += (_, _) => UpdateReadingMode();
        AddField("Capture", mode);
        var areaRow = new StackPanel { Orientation = Orientation.Horizontal };
        var selectArea = new Button { Content = "Select area…", Padding = new Thickness(12, 6, 12, 6) };
        selectArea.Click += (_, _) => SelectArea();
        areaRow.Children.Add(selectArea); areaRow.Children.Add(areaDescription); settings.Children.Add(areaRow);
        var windowRow = new DockPanel();
        var refresh = new Button { Content = "Refresh", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(8, 0, 0, 0) };
        refresh.Click += (_, _) => RefreshWindows();
        DockPanel.SetDock(refresh, Dock.Right); windowRow.Children.Add(refresh); windowRow.Children.Add(windows);
        System.Windows.Automation.AutomationProperties.SetName(windows, "Application window");
        var windowLabel = AddField("Application window (keep visible)", windowRow);
        var screenLabel = AddField("Screen", screens);
        AddField("Source language", source); settings.Children.Add(comics);
        AddField("Translate to", target);
        AddField("Subtitle style", style);
        settings.Children.Add(custom);
        custom.Children.Add(inpainting); custom.Children.Add(autoStyling);
        AddField("Caption preset", captionRole, custom);
        AddField("Thai typeface", captionTypeface, custom);
        AddField("Caption weight", captionWeight, custom);
        AddField("Foreground (Auto, #RRGGBB or #AARRGGBB)", captionForeground, custom);
        AddField("Outline / shadow", captionEffect, custom);
        AddField("Cover padding (0–30 pixels)", padding);
        var modelSettings = new StackPanel();
        modelSettings.Children.Add(new TextBlock { Text = "Python runtime" }); modelSettings.Children.Add(python);
        modelSettings.Children.Add(new TextBlock { Text = "Local translation model folder", Margin = new Thickness(0, 8, 0, 0) }); modelSettings.Children.Add(model);
        settings.Children.Add(new Expander { Header = "Local model setup", Content = modelSettings, Margin = new Thickness(0, 14, 0, 12) });
        python.Text = Path.Combine(root, ".venv", "Scripts", "python.exe");
        model.Text = Path.Combine(root, "models", "hy-mt2");
        if (restoreSettings) LoadSettings();
        UpdateReadingMode();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 16) };
        buttons.Children.Add(start); buttons.Children.Add(stop); panel.Children.Add(buttons); panel.Children.Add(status);
        panel.Children.Add(new TextBlock { Text = "Keep reading and scrolling while translated captions appear.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray, Margin = new Thickness(0, 10, 0, 0) });
        start.Click += async (_, _) => { running = StartAsync(); await running; };
        stop.Click += (_, _) => { preparationCancellation?.Cancel(); cancellation?.Cancel(); };
        Loaded += (_, _) => PrepareModels();
        source.SelectionChanged += (_, _) => PrepareModels();
        target.SelectionChanged += (_, _) => PrepareModels();
        comics.Checked += (_, _) => PrepareModels();
        comics.Unchecked += (_, _) => PrepareModels();
        inpainting.Checked += (_, _) => PrepareModels();
        inpainting.Unchecked += (_, _) => PrepareModels();
        autoStyling.Checked += (_, _) => PrepareModels();
        autoStyling.Unchecked += (_, _) => PrepareModels();
        python.LostKeyboardFocus += (_, _) => PrepareModels();
        model.LostKeyboardFocus += (_, _) => PrepareModels();
        mode.SelectionChanged += (_, _) => { UpdateCaptureControls(); status.Text = "Choose the capture target, then start translation."; };
        void UpdateCaptureControls()
        {
            areaRow.Visibility = mode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            windowRow.Visibility = mode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            windowLabel.Visibility = windowRow.Visibility;
            screens.Visibility = screenLabel.Visibility = mode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateCaptureControls(); RefreshWindows();
        SourceInitialized += (_, _) =>
        {
            overlay.ControlsHandle = new WindowInteropHelper(this).Handle;
            if (!ScreenCapture.ExcludeFromCapture(overlay.ControlsHandle))
                status.Text = "This Windows version cannot exclude controls from capture. Keep this window outside the capture area.";
        };
        LocationChanged += (_, _) => overlay.RefreshControlExclusion();
        SizeChanged += (_, _) => overlay.RefreshControlExclusion();
        StateChanged += (_, _) => overlay.RefreshControlExclusion();
        Closing += async (_, args) =>
        {
            if (closing) return;
            args.Cancel = true; closing = true;
            preparationCancellation?.Cancel(); cancellation?.Cancel();
            await preparation;
            if (running is not null) await running;
            if (preparedOcr is not null) await preparedOcr.DisposeAsync();
            // A finished session completes the await synchronously; Close() inside this Closing handler would throw.
            await Task.Yield();
            translator?.Dispose(); overlay.Close(); SaveSettings(); Close();
        };
    }

    private void UpdateReadingMode()
    {
        custom.Visibility = readingMode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        modeDescription.Text = readingMode.SelectedIndex switch
        {
            1 => "Best quality loads the inpainting model and follows source text styling.",
            2 => "Choose inpainting, auto-styling and caption style independently.",
            _ => "Fast uses less GPU memory; free text over art may get a white cover."
        };
        PrepareModels();
    }

    private void PrepareModels()
    {
        if (!IsLoaded || closing || cancellation is not null) return;
        var saved = CurrentSettings();
        var configuration = (saved.Python, saved.Model, saved.Source, saved.Target, saved.Comics, saved.Session());
        if (preparedConfiguration == configuration && preparationError is null) return;
        preparationCancellation?.Cancel();
        var lifetime = new CancellationTokenSource();
        preparationCancellation = lifetime;
        preparedConfiguration = configuration;
        preparationError = null;
        preparation = PrepareModelsAsync(preparation, saved, lifetime);
    }

    private async Task PrepareModelsAsync(Task previous, LocalWindowSettings saved, CancellationTokenSource lifetime)
    {
        bool ready = false;
        try
        {
            // Join the old preparation before replacing workers: rapid mode changes must never load two OCR models.
            await previous;
            lifetime.Token.ThrowIfCancellationRequested();
            if (preparedOcr is not null) await preparedOcr.DisposeAsync();
            preparedOcr = null;
            translator?.Dispose(); translator = null;
            lifetime.Token.ThrowIfCancellationRequested();
            ValidateModelPaths(saved);
            translator = new LocalTranslator(saved.Python, Path.Combine(root, "local-model", "worker.py"), saved.Model);
            preparedOcr = new SpatialOcr(Path.Combine(root, "models", "tessdata"), saved.Python,
                Path.Combine(root, "local-ocr", "worker.py"), Path.Combine(root, "models", "comic-text-detector", "comictextdetector.onnx"),
                saved.Session());
            await Task.WhenAll(translator.StartAsync(lifetime.Token),
                saved.Comics ? preparedOcr.WarmAsync(lifetime.Token) : Task.CompletedTask);
            ready = true;
            // Not on a processor alone, which would need minutes, and not when the reader is waiting already.
            if (cancellation is null && saved is { Comics: true, Source: "ja" } && ResourceProbe.HasGpu
                && preparedOcr.Slow.Length == 0 && translator.Slow.Length == 0)
            {
                using (rehearsal = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
                    await Rehearsal.RunAsync(preparedOcr, translator, saved.Source + "-comic", saved.Target, saved.Overwrite, saved.SessionCaptionStyle(), rehearsal.Token);
                rehearsal = null;
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            EventLog.WriteFault("fatal", error, EventLog.Level.Fatal);
            if (ReferenceEquals(preparationCancellation, lifetime))
            {
                preparationError = error;
                if (cancellation is null && !closing) status.Text = error.Message;
            }
        }
        finally
        {
            if (!ready)
            {
                if (preparedOcr is not null) await preparedOcr.DisposeAsync();
                preparedOcr = null;
                translator?.Dispose(); translator = null;
            }
            if (ReferenceEquals(preparationCancellation, lifetime)) preparationCancellation = null;
            lifetime.Dispose();
        }
    }

    private static void ValidateModelPaths(LocalWindowSettings saved)
    {
        if (!File.Exists(saved.Python) || !Directory.Exists(saved.Model) || Directory.EnumerateFiles(saved.Model, "*.gguf").Count() != 1)
            throw new InvalidOperationException("Install the local model first: run local-model/setup.ps1 in the project folder, then verify the paths under Local model setup.");
    }

    private TextBlock AddField(string label, UIElement control, StackPanel? parent = null)
    {
        var caption = new TextBlock { Text = label, Margin = new Thickness(0, 10, 0, 4) };
        (parent ?? settings).Children.Add(caption);
        System.Windows.Automation.AutomationProperties.SetName(control, label);
        (parent ?? settings).Children.Add(control);
        return caption;
    }

    private void RefreshWindows()
    {
        var old = windows.SelectedItem as WindowTarget;
        windows.ItemsSource = ScreenCapture.ListWindows();
        windows.SelectedItem = windows.Items.Cast<WindowTarget>().FirstOrDefault(w => w.Handle == old?.Handle);
        if (windows.SelectedItem is null && windows.Items.Count > 0) windows.SelectedIndex = 0;
    }

    private void SelectArea()
    {
        Hide();
        try
        {
            var selector = new SelectionAreaWindow { WindowState = WindowState.Normal, Topmost = true };
            selector.SourceInitialized += (_, _) =>
            {
                var rect = ScreenCapture.VirtualBounds;
                NativePosition.Place(new WindowInteropHelper(selector).Handle, rect);
            };
            if (selector.ShowDialog() == true)
            {
                area = Rectangle.Round(selector.SelectedArea);
                areaDescription.Text = $"{area.Width} × {area.Height} at {area.X}, {area.Y}";
            }
        }
        finally { Show(); Activate(); }
    }

    private async Task StartAsync()
    {
        SpatialOcr? ocr = null;
        try
        {
            Func<Rectangle?> getBounds;
            nint selectedWindow = 0;
            if (mode.SelectedIndex == 0)
            {
                if (area.Width < 4 || area.Height < 4) throw new InvalidOperationException("Select an area first.");
                getBounds = () => Rectangle.Intersect(area, ScreenCapture.VirtualBounds);
            }
            else if (mode.SelectedIndex == 1)
            {
                if (windows.SelectedItem is not WindowTarget selected) throw new InvalidOperationException("Select a visible application window.");
                getBounds = () => ScreenCapture.GetWindowBounds(selected.Handle);
                selectedWindow = selected.Handle;
            }
            else
            {
                if (screens.SelectedItem is not Forms.Screen selected) throw new InvalidOperationException("Select a screen.");
                getBounds = () => Forms.Screen.AllScreens.FirstOrDefault(s => s.DeviceName == selected.DeviceName)?.Bounds;
            }
            var saved = CurrentSettings();
            ValidateModelPaths(saved);
            SaveSettings();
            PrepareModels();
            cancellation = new CancellationTokenSource(); uncaught = null;
            settings.IsEnabled = false; start.IsEnabled = false; stop.IsEnabled = true;
            status.Text = "Loading the local models…";
            rehearsal?.Cancel();
            await preparation;
            cancellation.Token.ThrowIfCancellationRequested();
            if (preparationError is not null) throw new InvalidOperationException(preparationError.Message, preparationError);
            ocr = preparedOcr ?? throw new InvalidOperationException("Local model preparation did not finish.");
            preparedOcr = null;
            preparedConfiguration = null;
            var sourceCode = (string)source.SelectedValue;
            if (comics.IsChecked == true) sourceCode += "-comic";
            bool hideOriginals = comics.IsChecked == true && style.SelectedIndex == 1;
            if (selectedWindow != 0)
                ocr.TitleCandidates = () => ReadingSeries.TitleCandidates(ScreenCapture.WindowTitle(selectedWindow));
            var windowSource = PresentationSource.FromVisual(this) as HwndSource
                ?? throw new InvalidOperationException("The translation window is not ready.");
            nint overlayWindow = new WindowInteropHelper(overlay).EnsureHandle();
            using var navigation = new NavigationInputObserver(windowSource, getBounds, selectedWindow,
                new WindowInteropHelper(this).Handle, overlayWindow);
            var session = new LiveTranslationSession(translator!, overlay, text => status.Text = text, ocr, navigation,
                Path.Combine(root, ".cache", "live-qa")) { Scope = selectedWindow == 0 ? null : new UiaReadingScope(selectedWindow) };
            await session.RunAsync(getBounds, sourceCode, (string)target.SelectedValue,
                style.SelectedIndex == 0 ? SubtitleStyle.Overlay : SubtitleStyle.Overwrite, (int)padding.Value,
                cancellation.Token, hideOriginals, saved.SessionCaptionStyle());
        }
        catch (OperationCanceledException) when (uncaught is null)
        {
            // A failed worker shutdown keeps its own status; it is not a clean stop.
            if (ocr?.Shutdown is not { Outcome: "failed" }) status.Text = "Translation stopped.";
        }
        catch (Exception error) when (cancellation is null) { status.Text = error.Message; }   // a choice is missing, nothing ran yet
        catch (Exception error)
        {
            if (uncaught is null && (preparationError is null || error.InnerException != preparationError)) EventLog.WriteFault("fatal", error, EventLog.Level.Fatal);
            status.Text = (uncaught ?? error).Message + (EventLog.FilePath is { } log ? $" The log file is {log}" : "");
        }
        finally
        {
            overlay.Clear();
            if (cancellation is not null)
            {
                preparationCancellation?.Cancel();
                await preparation;
                if (preparedOcr is not null) await preparedOcr.DisposeAsync();
                if (ocr is { Shutdown: null }) await ocr.DisposeAsync();
                preparedOcr = null; preparedConfiguration = null;
                translator?.Dispose(); translator = null;
                cancellation.Dispose(); cancellation = null;
            }
            settings.IsEnabled = true; start.IsEnabled = true; stop.IsEnabled = false;
        }
    }

    /// <summary>Ends the running translation after an error nobody caught. False when none runs.</summary>
    internal bool Fail(Exception error)
    {
        if (cancellation is null) return false;
        uncaught ??= error;
        cancellation.Cancel();
        return true;
    }

    private static string FindRoot()
    {
        foreach (var startPath in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (var path = new DirectoryInfo(startPath); path is not null; path = path.Parent)
                if (File.Exists(Path.Combine(path.FullName, "local-model", "worker.py")) && Directory.Exists(Path.Combine(path.FullName, ".venv"))) return path.FullName;
        return AppContext.BaseDirectory;
    }

    private string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TsuzukiLocal", "settings.json");

    internal CaptionStyleOptions SelectedCaptionStyle => new(
        captionRole.SelectedItem is CaptionRole role ? role : CaptionRole.Dialogue,
        captionTypeface.SelectedItem is string family && family != "Auto" ? family : null,
        Enum.TryParse<CaptionWeight>(captionWeight.SelectedItem as string, out var weight) ? weight : null,
        captionForeground.Text == "Auto" ? null : captionForeground.Text,
        Enum.TryParse<CaptionEffect>(captionEffect.SelectedItem as string, out var effect) ? effect : null);

    private void LoadSettings()
    {
        try
        {
            LocalWindowSettings saved;
            bool showNotice = false;
            var oldSettings = SettingsPath.Replace("TsuzukiLocal", "TranslumoLocal"); // legacy-name: settings saved before the rename
            if (!File.Exists(SettingsPath) && File.Exists(oldSettings))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
                File.Copy(oldSettings, SettingsPath);
            }
            bool save = !File.Exists(SettingsPath);
            if (save) saved = LocalWindowSettings.FirstRun(CurrentSettings(), LocalWindowSettings.ProbeGpuMiB);
            else
            {
                using var document = JsonDocument.Parse(File.ReadAllText(SettingsPath));
                var loaded = document.RootElement.Deserialize<LocalWindowSettings>();
                if (loaded is null) return;
                var fields = document.RootElement.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
                (saved, showNotice) = loaded.Migrate(fields, LocalWindowSettings.ProbeGpuMiB);
                save = loaded != saved;
            }
            readingMode.SelectedIndex = (int)saved.ParsedMode;
            inpainting.IsChecked = saved.CustomInpainting; autoStyling.IsChecked = saved.CustomAutoStyling;
            modeNoticeShown = saved.ModeNoticeShown;
            if (Languages.Any(l => l.Code == saved.Source)) source.SelectedValue = saved.Source;
            if (Languages.Any(l => l.Code == saved.Target)) target.SelectedValue = saved.Target;
            if (!string.IsNullOrWhiteSpace(saved.Python)) python.Text = saved.Python;
            if (!string.IsNullOrWhiteSpace(saved.Model)) model.Text = saved.Model;
            style.SelectedIndex = saved.Overwrite ? 1 : 0; comics.IsChecked = saved.Comics;
            padding.Value = Math.Clamp(saved.Padding, 0, 30);
            var caption = saved.CaptionChoices();
            captionRole.SelectedItem = caption.Role;
            if (caption.Typeface is { } family)
                captionTypeface.ItemsSource = new[] { "Auto" }.Concat(ThaiTypefaces).Append(family).Distinct(StringComparer.OrdinalIgnoreCase);
            captionTypeface.SelectedItem = caption.Typeface ?? "Auto";
            captionWeight.SelectedItem = caption.Weight?.ToString() ?? "Auto";
            captionForeground.Text = caption.Foreground ?? "Auto";
            captionEffect.SelectedItem = caption.Effect?.ToString() ?? "Auto";
            if (showNotice) status.Text = "Reading modes are now available. Your mode is "
                + readingMode.SelectedItem + ". Explicit caption choices are kept under Custom.";
            if (save) SaveSettings();
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        { status.Text = "Saved settings could not be read. Using defaults."; }
    }

    private LocalWindowSettings CurrentSettings()
    {
        var caption = SelectedCaptionStyle;
        return new((string)source.SelectedValue, (string)target.SelectedValue,
            python.Text, model.Text, style.SelectedIndex == 1, (int)padding.Value, comics.IsChecked == true,
            caption.Role.ToString(), caption.Typeface ?? "Auto", caption.Weight?.ToString() ?? "Auto",
            caption.Foreground ?? "Auto", caption.Effect?.ToString() ?? "Auto", 1,
            LocalWindowSettings.CurrentSettingsVersion, ((ReadingMode)readingMode.SelectedIndex).ToString(),
            inpainting.IsChecked == true, autoStyling.IsChecked == true, modeNoticeShown);
    }

    private void SaveSettings()
    {
        if (!restoreSettings) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            var text = JsonSerializer.Serialize(CurrentSettings());
            File.WriteAllText(SettingsPath + ".tmp", text);
            File.Move(SettingsPath + ".tmp", SettingsPath, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { status.Text = "Settings could not be saved: " + error.Message; }
    }

    private sealed record LanguageChoice(string Code, string Name);

    private static string[] AvailableThaiTypefaces()
    {
        var installed = Fonts.SystemFontFamilies.Select(font => font.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var supported = new[] { "Leelawadee UI", "Tahoma", "Segoe UI" }.Where(installed.Contains).ToArray();
        return supported.Length == 0 ? new[] { "Leelawadee UI" } : supported;
    }
}

internal static class NativePosition
{
    public static void Place(nint handle, Rectangle bounds)
    {
        if (!SetWindowPos(handle, new nint(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0040))
            throw new System.ComponentModel.Win32Exception();
    }
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint handle, nint after, int x, int y, int width, int height, uint flags);
}

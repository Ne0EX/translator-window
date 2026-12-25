using System;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;
using Rectangle = System.Drawing.Rectangle;
using Shapes = System.Windows.Shapes;

namespace Tsuzuki.Local;

public sealed class LocalWindow : Window
{
    private const string Idle = "Choose what to read, then start.";
    private static readonly string[] ModeWords =
    {
        "Translation only, on a plain caption.",
        "Cleans the original lettering off the art and matches its style.",
        "Two switches: Clean the page and Match the lettering."
    };
    private readonly ListBox rail = new()
    {
        Style = Paper.Style("List"), ItemContainerStyle = Paper.Style("Mark"), ItemTemplate = (DataTemplate)Paper.Look["RailContent"], SelectedIndex = 0,
        ItemsSource = new[]
        {
            new Choice("Read", "", "", Glyph("M4 5.5A1.5 1.5 0 0 1 5.5 4H11v15H5.5A1.5 1.5 0 0 0 4 20.5zM20 5.5A1.5 1.5 0 0 0 18.5 4H13v15h5.5a1.5 1.5 0 0 1 1.5 1.5z")),
            new Choice("Options", "", "", Glyph("M4 7h10M18 7h2M4 17h2M10 17h10M14 7a2 2 0 1 0 4 0a2 2 0 1 0 -4 0M6 17a2 2 0 1 0 4 0a2 2 0 1 0 -4 0")),
            new Choice("Privacy", "", "", Glyph("M6.5 11h11a1.5 1.5 0 0 1 1.5 1.5v6a1.5 1.5 0 0 1 -1.5 1.5h-11a1.5 1.5 0 0 1 -1.5 -1.5v-6a1.5 1.5 0 0 1 1.5 -1.5zM8 11V8a4 4 0 0 1 8 0v3"))
        }
    };
    private readonly ListBox readingMode = new() { Style = Paper.Style("Segments"), ItemsSource = new[] { "Fast", "Best quality", "Custom" }, SelectedIndex = 0 };
    private readonly CheckBox inpainting = Switch("Clean the page", "Removes the original lettering from the art.");
    private readonly CheckBox autoStyling = Switch("Match the lettering", "Copies the weight, slant and color of the original.");
    private readonly StackPanel custom = new(), captionChoices = new();
    private readonly TextBlock modeDescription = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 16) };
    private bool modeNoticeShown;
    private readonly ListBox mode = new()
    {
        Style = Paper.Style("List"), ItemContainerStyle = Paper.Style("Card"), ItemTemplate = (DataTemplate)Paper.Look["CardContent"], SelectedIndex = 0,
        ItemsSource = new[]
        {
            new Choice("A part of the screen", "Draw a box around the page. Best for a browser tab.", "1", Glyph("M4 8V5a1 1 0 0 1 1 -1h3M16 4h3a1 1 0 0 1 1 1v3M20 16v3a1 1 0 0 1 -1 1h-3M8 20H5a1 1 0 0 1 -1 -1v-3")),
            new Choice("A window", "Follows it when it moves. Pauses when you minimize it.", "2", Glyph("M4.5 5h15a1.5 1.5 0 0 1 1.5 1.5v11a1.5 1.5 0 0 1 -1.5 1.5h-15a1.5 1.5 0 0 1 -1.5 -1.5v-11a1.5 1.5 0 0 1 1.5 -1.5zM3 9h18")),
            new Choice("The whole screen", "Everything on one display.", "3", Glyph("M4.5 4h15a1.5 1.5 0 0 1 1.5 1.5v9a1.5 1.5 0 0 1 -1.5 1.5h-15a1.5 1.5 0 0 1 -1.5 -1.5v-9a1.5 1.5 0 0 1 1.5 -1.5zM9 20h6M12 16v4"))
        }
    };
    private readonly CheckBox reuse = new() { Style = Paper.Style("Check"), Content = "Use the same box as last time", IsChecked = true };
    private readonly ComboBox style = new() { ItemsSource = new[] { "In the balloon", "Beside the text" }, SelectedIndex = 0 };
    private readonly ComboBox captionRole = new() { ItemsSource = Enum.GetValues<CaptionRole>(), SelectedItem = CaptionRole.Auto };
    private readonly ComboBox captionTypeface = new() { ItemsSource = new[] { "Auto" }.Concat(ThaiTypefaces), SelectedIndex = 0 };
    private readonly ComboBox captionWeight = new() { ItemsSource = new[] { "Auto" }.Concat(Enum.GetNames<CaptionWeight>()), SelectedItem = "Auto" };
    private readonly TextBox captionForeground = new() { Text = "Auto", Width = 200 };
    private readonly ComboBox captionEffect = new() { ItemsSource = new[] { "Auto" }.Concat(Enum.GetNames<CaptionEffect>()), SelectedItem = "Auto" };
    private readonly ComboBox source = new() { ItemsSource = Languages, DisplayMemberPath = "Name", SelectedValuePath = "Code", SelectedValue = "ja" };
    private readonly ComboBox target = new() { ItemsSource = Languages, DisplayMemberPath = "Name", SelectedValuePath = "Code", SelectedValue = "th" };
    private readonly ComboBox windows = new() { DisplayMemberPath = "Title" };
    private readonly ComboBox screens = new()
    {
        SelectedIndex = 0,
        ItemsSource = Forms.Screen.AllScreens.Select((screen, index) => new ScreenChoice(screen, index + 1)).ToArray()
    };
    private readonly CheckBox comics = Switch("Manga and webtoon text detection");
    private readonly Slider backlightLevel = new() { Minimum = 5, Maximum = 80, Value = 20, TickFrequency = 5, IsSnapToTickEnabled = true, Width = 200 };
    private readonly Slider frostLevel = new() { Minimum = 0, Maximum = 40, Value = 10, TickFrequency = 1, IsSnapToTickEnabled = true, Width = 200 };
    private readonly Slider liftHold = new() { Minimum = 100, Maximum = 600, Value = 250, TickFrequency = 10, IsSnapToTickEnabled = true, Width = 200 };
    private readonly Slider liftSpeed = new() { Minimum = 80, Maximum = 600, Value = 280, TickFrequency = 20, IsSnapToTickEnabled = true, Width = 200 };
    private readonly Slider padding = new() { Minimum = 0, Maximum = 30, Value = 6, TickFrequency = 1, IsSnapToTickEnabled = true, Width = 200 };
    private const string LiftKeys = "Hold right-click, or F8", BacklightKeys = "Hold Shift + right-click, or F9";
    private readonly TextBox python = new() { Width = 380 }, model = new() { Width = 380 };
    // Translator models: the installed ones to pick from, and a link or file to install another.
    private readonly ListBox translators = new() { Style = Paper.Style("List") };
    private readonly TextBox modelLink = new() { Tag = "https://huggingface.co/owner/model" };
    private readonly TextBlock noModels = new() { Text = "No translator model is installed yet. Install one below.", Foreground = Paper.Pencil, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 12) };
    private readonly StackPanel modelOffers = new();
    private readonly TextBlock modelNote = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Paper.Pencil, Margin = new Thickness(0, 12, 0, 12),
        Text = "Larger models usually translate better and run slower. Built for Hy-MT2 models; other GGUF files may translate poorly. Links download from huggingface.co under the model's own license." };
    private readonly Task<long?> graphics = Task.Run(LocalWindowSettings.ProbeGpuMiB);
    private CancellationTokenSource? install;
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Text = Idle };
    private readonly TextBlock watchLabel = Label("Tsuzuki will watch");
    // The parts that stay fixed while a session runs, the notes that say so, and what shows only while reading.
    private readonly List<UIElement> locked = new(), lockNotes = new(), whileReading = new();
    private readonly TextBlock modelState = new() { FontFamily = Paper.Mono, FontSize = 11, Foreground = Paper.Pencil };
    private readonly TextBlock watchTitle = new() { FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock railMemory = new() { FontFamily = Paper.Mono, FontSize = 11, Foreground = Paper.Pencil, Margin = new Thickness(12) };
    private readonly TextBlock optionsMemory = new() { FontFamily = Paper.Mono, FontSize = 11, Foreground = Paper.Pencil, Margin = new Thickness(0, 12, 0, 12) };
    private readonly Button start = new() { Style = Paper.Style("Start") };
    private readonly Button stop = new() { Style = Paper.Style("Halt"), IsEnabled = false, Visibility = Visibility.Collapsed };
    private readonly StackPanel choices = new(), optionsBody = new(), privacyBody = new();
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
        MinWidth = 920; MinHeight = 560;
        Width = Math.Max(MinWidth, Math.Min(1200, SystemParameters.WorkArea.Width)); Height = Math.Max(MinHeight, Math.Min(720, SystemParameters.WorkArea.Height));
        FontFamily = Paper.Sans; FontSize = 14; Foreground = Paper.Ink;
        comics.IsChecked = true;
        foreach (var list in new[] { rail, mode, readingMode }) KeepOne(list);
        Named(rail, "Sections"); Named(mode, "What to read"); Named(readingMode, "Quality");
        Named(start, "Start reading"); Named(reuse, "Use the same box as last time");
        System.Windows.Automation.AutomationProperties.SetAutomationId(status, "Status");

        // Read: what to read on the left, what will be watched and the start button on the right.
        var windowRow = Beside("Window", windows);
        var screenRow = Beside("Display", screens);
        var pick = new Grid { MinHeight = 56, Margin = new Thickness(0, 8, 0, 0) };
        foreach (var row in new FrameworkElement[] { reuse, windowRow, screenRow }) { row.VerticalAlignment = VerticalAlignment.Center; pick.Children.Add(row); }
        var change = new Button { Style = Paper.Style("Link"), Content = "Change", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
        change.Click += (_, _) => rail.SelectedIndex = 1;
        var reading = new DockPanel { Margin = new Thickness(0, 16, 0, 16) };
        var readingLabel = Label("Reading"); readingLabel.VerticalAlignment = VerticalAlignment.Center; readingLabel.Margin = new Thickness(0, 0, 16, 0);
        DockPanel.SetDock(readingLabel, Dock.Left); DockPanel.SetDock(change, Dock.Right);
        reading.Children.Add(readingLabel); reading.Children.Add(change); reading.Children.Add(summary);
        // The note appears inside the gap under the heading, so pressing Start does not move the choices under it.
        var readNote = LockNote("Stop reading to change these settings.");
        readNote.Margin = default;
        choices.Children.Add(mode); choices.Children.Add(pick);
        choices.Children.Add(new Border { BorderBrush = Paper.Ink, BorderThickness = new Thickness(0, Paper.Hair, 0, Paper.Hair), Margin = new Thickness(0, 16, 0, 0), Child = reading });

        var (preview, marks) = Preview();
        var go = new StackPanel { Orientation = Orientation.Horizontal };
        go.Children.Add(new TextBlock { Text = "続く", FontFamily = Paper.Serif, FontWeight = FontWeights.Bold, FontSize = 24, VerticalAlignment = VerticalAlignment.Center });
        go.Children.Add(new TextBlock { Text = "Start reading", FontWeight = FontWeights.SemiBold, FontSize = 16, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        start.Content = go;
        var watching = new StackPanel();
        watching.Children.Add(watchTitle); watching.Children.Add(modelState);
        var stopWords = new StackPanel { Orientation = Orientation.Horizontal };
        var square = new Shapes.Rectangle { Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center };
        square.SetBinding(Shapes.Shape.FillProperty, new System.Windows.Data.Binding("Foreground") { Source = stop });
        stopWords.Children.Add(square);
        stopWords.Children.Add(new TextBlock { Text = "Stop", FontWeight = FontWeights.SemiBold, FontSize = 16, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        stop.Content = stopWords; Named(stop, "Stop");
        // The status is whatever the session last said; while it runs a plain line says so above it.
        var live = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        live.Children.Add(new Shapes.Ellipse { Width = 8, Height = 8, Fill = Paper.Shu, VerticalAlignment = VerticalAlignment.Center });
        live.Children.Add(new TextBlock { Text = "Reading now", FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 0, 0, 0) });
        var statusBox = new StackPanel();
        statusBox.Children.Add(live); statusBox.Children.Add(status);
        var gestures = new StackPanel();
        var gestureLabel = Label("While reading"); gestureLabel.Margin = new Thickness(0, 0, 0, 4);
        gestures.Children.Add(gestureLabel);
        foreach (var (what, keys) in new[] { ("Lift the sheet to see the original", LiftKeys), ("Backlight to see both at once", BacklightKeys) })
        {
            gestures.Children.Add(new TextBlock { Text = what, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap });
            gestures.Children.Add(new TextBlock { Text = keys, FontFamily = Paper.Mono, FontSize = 12, Margin = new Thickness(0, 0, 0, 4) });
        }
        var guide = Patch(gestures, new Thickness(12, 12, 12, 4), 8);
        live.Visibility = guide.Visibility = Visibility.Collapsed;
        whileReading.Add(live); whileReading.Add(guide);
        var watch = new StackPanel { Margin = new Thickness(20) };
        watch.Children.Add(Patch(watchLabel, new Thickness(6, 2, 6, 2), 0));
        watch.Children.Add(preview);
        watch.Children.Add(Patch(watching, new Thickness(12, 8, 12, 8), 8));
        watch.Children.Add(start); watch.Children.Add(stop);
        watch.Children.Add(Patch(statusBox, new Thickness(12, 8, 12, 8), 8));
        watch.Children.Add(guide);
        foreach (FrameworkElement part in watch.Children.Cast<FrameworkElement>().Skip(1)) part.Margin = new Thickness(0, 12, 0, 0);
        var aside = new Grid { VerticalAlignment = VerticalAlignment.Top };
        aside.Children.Add(new Border { Background = Paper.Field, CornerRadius = new CornerRadius(12) });
        aside.Children.Add(new Border { Background = Paper.Tone, BorderBrush = Paper.Ink, BorderThickness = new Thickness(Paper.Hair), CornerRadius = new CornerRadius(12), Child = watch });

        var readBody = new Grid();
        readBody.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.16, GridUnitType.Star), MinWidth = 300 });
        readBody.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        readBody.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 280 });
        var left = new StackPanel();
        left.Children.Add(Heading("What are you reading?", default)); left.Children.Add(new Border { MinHeight = 24, Child = readNote }); left.Children.Add(choices);
        readBody.Children.Add(left); Grid.SetColumn(aside, 2); readBody.Children.Add(aside);
        var read = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = Page(readBody, 1120) };

        // Options: the same settings as before, grouped the way the reader thinks about them.
        custom.Children.Add(Ruled(inpainting)); custom.Children.Add(Ruled(autoStyling));
        var quality = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
        quality.Children.Add(readingMode); quality.Children.Add(modeDescription);
        var memoryRow = Ruled(optionsMemory); memoryRow.Visibility = Visibility.Collapsed;
        foreach (var (label, control) in new (string, FrameworkElement)[]
        {
            ("Caption preset", captionRole), ("Thai typeface", captionTypeface), ("Caption weight", captionWeight),
            ("Foreground (Auto, #RRGGBB or #AARRGGBB)", captionForeground), ("Outline / shadow", captionEffect)
        }) captionChoices.Children.Add(Ruled(Row(label, control)));
        var advanced = new StackPanel();
        advanced.Children.Add(captionChoices);
        advanced.Children.Add(Ruled(Row("Cover padding", Tuned(padding, " px", "Cover padding", _ => { }))));
        advanced.Children.Add(Ruled(Row("Python runtime", python)));
        advanced.Children.Add(Ruled(Row("Local translation model folder", model)));
        optionsBody.Children.Add(Heading("Options", default));
        optionsBody.Children.Add(LockNote("Some settings stay fixed while Tsuzuki reads. Lift and Backlight can still be changed."));
        var checkLink = new Button { Style = Paper.Style("Quiet"), Content = "Check", Margin = new Thickness(8, 0, 0, 0) };
        var addFile = new Button { Style = Paper.Style("Quiet"), Content = "Add a file…", Margin = new Thickness(8, 0, 0, 0) };
        Named(translators, "Translator model"); Named(modelLink, "Hugging Face link"); Named(checkLink, "Check link"); Named(addFile, "Add a model file");
        translators.ItemContainerStyle = Paper.Style("Card"); translators.Margin = new Thickness(0, 12, 0, 4);
        // The link takes the row; the two buttons keep their size beside it.
        var linkRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(addFile, Dock.Right); DockPanel.SetDock(checkLink, Dock.Right);
        linkRow.Children.Add(addFile); linkRow.Children.Add(checkLink); linkRow.Children.Add(modelLink);
        var install = new StackPanel { Margin = new Thickness(0, 12, 0, 12) };
        install.Children.Add(new TextBlock { Text = "Install another model", FontWeight = FontWeights.Medium });
        install.Children.Add(new TextBlock { Text = "Paste a Hugging Face link, or add a GGUF file from this PC.", FontSize = 12, Foreground = Paper.Pencil, TextWrapping = TextWrapping.Wrap });
        install.Children.Add(linkRow);
        var languages = Section("Languages", Row("From", source), Ruled(Row("To", target)));
        var qualitySection = Section("Quality", quality, custom, memoryRow);
        var translatorSection = Section("Translator model", noModels, translators, Ruled(install), modelOffers, Ruled(modelNote));
        var readingSection = Section("Reading", comics, Ruled(Row("Captions", style)));
        // Tried while reading: each slider applies at once, so these stay open when the rest is fixed.
        var liftSection = Section("Lift and Backlight", Row("Lift the sheet to see the original", Value(LiftKeys)),
            Ruled(Row("Hold before the sheet lifts", Tuned(liftHold, " ms", "Hold before the sheet lifts", v => LiftGesture.HoldMilliseconds = v))),
            Ruled(Row("Lift time", Tuned(liftSpeed, " ms", "Lift time", v => SubtitleOverlay.LiftMs = v))),
            Ruled(Row("Backlight to see both at once", Value(BacklightKeys))),
            Ruled(Row("Captions under Backlight", Tuned(backlightLevel, "%", "Captions under Backlight", v => SubtitleOverlay.BacklightOpacity = v / 100.0))),
            Ruled(Row("Frost under Backlight", Tuned(frostLevel, "%", "Frost under Backlight", v => SubtitleOverlay.BacklightFrost = v / 100.0))));
        var advancedBox = new Expander { Header = "Advanced", Content = advanced, Margin = new Thickness(0, 24, 0, 0) };
        translators.SelectionChanged += (_, _) =>
        {
            if ((translators.SelectedItem as FrameworkElement)?.Tag is not TranslatorModel chosen || SamePath(chosen.Folder, model.Text)) return;
            model.Text = chosen.Folder;
            PrepareModels();
        };
        checkLink.Click += async (_, _) => await CheckLinkAsync();
        modelLink.KeyDown += async (_, e) => { if (e.Key == Key.Enter) await CheckLinkAsync(); };
        addFile.Click += async (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "GGUF models (*.gguf)|*.gguf", CheckFileExists = true };
            if (dialog.ShowDialog(this) != true) return;
            string path = dialog.FileName;
            modelOffers.Children.Clear();
            int layers = await Task.Run(() => TranslatorModels.ReadLayers(path));
            if (layers == 0) { modelNote.Text = "That file is not a GGUF model this app can read."; return; }
            Offer(Path.GetFileName(path), new FileInfo(path).Length, layers, (_, token) => TranslatorModels.ImportAsync(root, path, token), await graphics);
        };
        foreach (var part in new UIElement[] { languages, qualitySection, translatorSection, readingSection, liftSection, advancedBox }) optionsBody.Children.Add(part);
        locked.AddRange(new UIElement[] { choices, languages, qualitySection, translatorSection, readingSection, advancedBox });
        var options = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = Page(optionsBody, 720), Visibility = Visibility.Collapsed };

        // Privacy: what leaves this PC, and what does not.
        privacyBody.Children.Add(Heading("Privacy", default));
        privacyBody.Children.Add(new TextBlock { Text = "Tsuzuki reads the page and translates it on this PC.", Foreground = Paper.Pencil, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        privacyBody.Children.Add(Section("Sent out", Row("Sent from this PC", Value("0 B")), Ruled(Row("Cloud translator", Value("Off"))),
            Ruled(Row("Model installs", Value("Only when you ask, from huggingface.co")))));
        privacyBody.Children.Add(Section("Kept here", Row("Reading and translating", Value("On this PC")), Ruled(Row("Settings", Value("On this PC")))));
        var privacy = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = Page(privacyBody, 720), Visibility = Visibility.Collapsed };

        // The sheet: a title bar, the rail, and one page at a time on a whiter second sheet.
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(16, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        brand.Children.Add(new Border
        {
            Width = 26, Height = 26, CornerRadius = new CornerRadius(4), Background = Paper.Shu, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(-4),
            Child = new TextBlock { Text = "続", FontFamily = Paper.Serif, FontWeight = FontWeights.Bold, FontSize = 16, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        });
        brand.Children.Add(new TextBlock { Text = "Tsuzuki", FontFamily = Paper.Serif, FontWeight = FontWeights.Bold, FontSize = 17, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var device = new StackPanel { Orientation = Orientation.Horizontal };
        device.Children.Add(new Shapes.Ellipse { Width = 8, Height = 8, Fill = Paper.Ink, VerticalAlignment = VerticalAlignment.Center });
        // shortcut: true while this build has no way to send anything, wire it to a real counter when cloud translation lands.
        device.Children.Add(new TextBlock { Text = "On-device · 0 B sent", FontSize = 12, FontWeight = FontWeights.Medium, Margin = new Thickness(8, 0, 0, 0) });
        var captions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var maximize = Caption("Maximize", "M2.5 2.5H11.5V11.5H2.5Z", () => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
        captions.Children.Add(Caption("Minimize", "M2 7H12", () => WindowState = WindowState.Minimized));
        captions.Children.Add(maximize);
        captions.Children.Add(Caption("Close", "M3 3L11 11M11 3L3 11", Close));
        var bar = new Grid { Height = 44 };
        bar.Children.Add(brand);
        bar.Children.Add(new Border { Background = Paper.Tint, CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Child = device });
        bar.Children.Add(captions);
        var side = new DockPanel { Margin = new Thickness(12, 16, 12, 0) };
        DockPanel.SetDock(railMemory, Dock.Bottom); side.Children.Add(railMemory); side.Children.Add(rail);
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Paper.Hair) });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        var divider = new Border { Background = Paper.Ink }; Grid.SetColumn(divider, 1);
        var pages = new Grid { Background = Paper.Layer }; Grid.SetColumn(pages, 2);
        pages.Children.Add(read); pages.Children.Add(options); pages.Children.Add(privacy);
        body.Children.Add(side); body.Children.Add(divider); body.Children.Add(pages);
        var layout = new DockPanel();
        var underline = new Border { Height = Paper.Hair, Background = Paper.Ink };
        DockPanel.SetDock(bar, Dock.Top); DockPanel.SetDock(underline, Dock.Top);
        layout.Children.Add(bar); layout.Children.Add(underline); layout.Children.Add(body);
        Paper.Lay(this, layout, 44);

        python.Text = Path.Combine(root, ".venv", "Scripts", "python.exe");
        model.Text = Path.Combine(root, "models", "hy-mt2");
        if (restoreSettings) { LoadSettings(); _ = ShowGraphicsMemoryAsync(memoryRow); }
        _ = RefreshTranslatorsAsync();
        UpdateReadingMode();
        rail.SelectionChanged += (_, _) =>
        {
            if (rail.SelectedIndex < 0) return;
            read.Visibility = rail.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            options.Visibility = rail.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            privacy.Visibility = rail.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            options.ScrollToTop(); privacy.ScrollToTop();
        };
        StateChanged += (_, _) =>
        {
            bool full = WindowState == WindowState.Maximized;
            Named(maximize, full ? "Restore" : "Maximize");
            ((Shapes.Path)maximize.Content).Data = Geometry.Parse(full ? "M2.5 4.5H9.5V11.5H2.5ZM4.5 4.5V2.5H11.5V9.5H9.5" : "M2.5 2.5H11.5V11.5H2.5Z");
        };
        readingMode.SelectionChanged += (_, _) => { if (readingMode.SelectedIndex >= 0) UpdateReadingMode(); };
        start.Click += async (_, _) => { running = StartAsync(); await running; };
        stop.Click += (_, _) => { preparationCancellation?.Cancel(); cancellation?.Cancel(); };
        Loaded += (_, _) => PrepareModels();
        source.SelectionChanged += (_, _) => { PrepareModels(); Describe(); };
        target.SelectionChanged += (_, _) => { PrepareModels(); Describe(); };
        comics.Checked += (_, _) => PrepareModels();
        comics.Unchecked += (_, _) => PrepareModels();
        inpainting.Checked += (_, _) => PrepareModels();
        inpainting.Unchecked += (_, _) => PrepareModels();
        autoStyling.Checked += (_, _) => { PrepareModels(); Describe(); };
        autoStyling.Unchecked += (_, _) => { PrepareModels(); Describe(); };
        python.LostKeyboardFocus += (_, _) => PrepareModels();
        model.LostKeyboardFocus += (_, _) => PrepareModels();
        mode.SelectionChanged += (_, _) =>
        {
            if (mode.SelectedIndex < 0) return;
            if (mode.SelectedIndex == 1) RefreshWindows();
            UpdateCaptureControls(); status.Text = Idle;
        };
        windows.DropDownOpened += (_, _) => RefreshWindows();
        windows.SelectionChanged += (_, _) => UpdateCaptureControls();
        screens.SelectionChanged += (_, _) => UpdateCaptureControls();
        reuse.Checked += (_, _) => UpdateCaptureControls();
        reuse.Unchecked += (_, _) => UpdateCaptureControls();
        // The keys printed on the three cards pick them, unless the reader is typing or choosing in a list.
        PreviewKeyDown += (_, pressed) =>
        {
            int picked = pressed.Key is >= Key.D1 and <= Key.D3 ? pressed.Key - Key.D1
                : pressed.Key is >= Key.NumPad1 and <= Key.NumPad3 ? pressed.Key - Key.NumPad1 : -1;
            if (picked < 0 || Keyboard.Modifiers != ModifierKeys.None || rail.SelectedIndex != 0 || !choices.IsEnabled
                || Keyboard.FocusedElement is TextBox or ComboBox or ComboBoxItem) return;
            mode.SelectedIndex = picked; pressed.Handled = true;
        };
        void UpdateCaptureControls()
        {
            int chosen = mode.SelectedIndex;
            reuse.Visibility = chosen == 0 ? Visibility.Visible : Visibility.Collapsed;
            windowRow.Visibility = chosen == 1 ? Visibility.Visible : Visibility.Collapsed;
            screenRow.Visibility = chosen == 2 ? Visibility.Visible : Visibility.Collapsed;
            for (int i = 0; i < marks.Length; i++) marks[i].Visibility = i == chosen ? Visibility.Visible : Visibility.Collapsed;
            watchTitle.Text = chosen switch
            {
                0 => reuse.IsChecked == true && HasBox ? $"The same box as last time · {area.Width} × {area.Height}" : "The box you draw on the page",
                1 => windows.SelectedItem is WindowTarget window ? Short(window.Title) : "No open window to read",
                _ => screens.SelectedItem is ScreenChoice screen ? $"Everything on Display {screen.Number}" : "No display to read"
            };
        }
        updateCapture = UpdateCaptureControls;
        UpdateCaptureControls(); RefreshWindows(); Describe();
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

    private readonly Action updateCapture;
    private bool Overwrite => style.SelectedIndex == 0;
    private bool HasBox => Rectangle.Intersect(area, ScreenCapture.VirtualBounds) is { Width: >= 4, Height: >= 4 };

    private static Geometry Glyph(string data) => Geometry.Parse(data);
    private static string Short(string text) => text.Length <= 30 ? text : text[..29].TrimEnd() + "…";
    private static void Named(DependencyObject control, string name) => System.Windows.Automation.AutomationProperties.SetName(control, name);
    private static TextBlock Label(string text) => new() { Text = text.ToUpperInvariant(), FontFamily = Paper.Mono, FontSize = 11, Foreground = Paper.Pencil };
    // A slider with its number beside it; a change applies at once, so it can be tried while reading.
    private static FrameworkElement Tuned(Slider slider, string unit, string name, Action<int> apply)
    {
        var number = Value("");
        number.Margin = new Thickness(12, 0, 0, 0); number.VerticalAlignment = VerticalAlignment.Center; number.Width = 56;
        System.Windows.Automation.AutomationProperties.SetName(slider, name);
        void Show() { number.Text = (int)slider.Value + unit; apply((int)slider.Value); }
        slider.ValueChanged += (_, _) => Show();
        Show();
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { slider, number } };
    }

    private static TextBlock Value(string text) => new() { Text = text, FontFamily = Paper.Mono, FontSize = 12, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Right };
    // Every page sits in one centered column; the narrower pages start at its left edge, so their titles line up.
    private static FrameworkElement Page(FrameworkElement content, double width)
    {
        var column = new Grid { ColumnDefinitions = { new ColumnDefinition { MaxWidth = width } }, Children = { content } };
        return new Grid { MaxWidth = 1120, Margin = new Thickness(40, 32, 40, 40), Children = { column } };
    }
    private static TextBlock Heading(string text, Thickness margin) => new() { Text = text, FontFamily = Paper.Serif, FontWeight = FontWeights.Bold, FontSize = 40, TextWrapping = TextWrapping.Wrap, Margin = margin };
    // A line under the page title, shown only while a session runs.
    private TextBlock LockNote(string text)
    {
        var note = new TextBlock { Text = text, FontSize = 12, Foreground = Paper.Pencil, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16), Visibility = Visibility.Collapsed };
        lockNotes.Add(note);
        return note;
    }
    // A list with one choice always made: Ctrl+click on the chosen row would otherwise leave none.
    private static void KeepOne(ListBox list) =>
        list.SelectionChanged += (_, change) => { if (list.SelectedIndex < 0 && change.RemovedItems.Count > 0) list.SelectedItem = change.RemovedItems[0]; };

    private static CheckBox Switch(string title, string? detail = null)
    {
        var words = new StackPanel();
        words.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap });
        if (detail is not null) words.Children.Add(new TextBlock { Text = detail, FontSize = 12, FontWeight = FontWeights.Normal, Opacity = 0.8, TextWrapping = TextWrapping.Wrap });
        var box = new CheckBox { Style = Paper.Style("Switch"), Content = words, Margin = new Thickness(0, 8, 0, 8), MinHeight = 40 };
        Named(box, title);
        return box;
    }

    // One settings row: its label on the left, its control on the right. The label is the control's accessible name.
    private static FrameworkElement Row(string label, FrameworkElement control)
    {
        Named(control, label);
        control.VerticalAlignment = VerticalAlignment.Center;
        var row = new DockPanel { Margin = new Thickness(0, 8, 0, 8), MinHeight = 40 };
        DockPanel.SetDock(control, Dock.Right);
        row.Children.Add(control);
        row.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) });
        return row;
    }

    private static FrameworkElement Beside(string label, FrameworkElement control)
    {
        Named(control, label);
        var row = new DockPanel();
        var words = new TextBlock { Text = label, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        DockPanel.SetDock(words, Dock.Left);
        row.Children.Add(words); row.Children.Add(control);
        return row;
    }

    // A pencil line above a row. It belongs to the row, so a hidden row takes its line with it.
    private static Border Ruled(FrameworkElement row) => new() { BorderBrush = Paper.Rule, BorderThickness = new Thickness(0, Paper.Hair, 0, 0), Child = row };

    private static StackPanel Section(string title, params FrameworkElement[] rows)
    {
        var body = new StackPanel();
        foreach (var row in rows) body.Children.Add(row);
        var label = Label(title); label.Margin = new Thickness(0, 0, 0, 8);
        var section = new StackPanel { Margin = new Thickness(0, 24, 0, 0) };
        section.Children.Add(label);
        section.Children.Add(new Border { BorderBrush = Paper.Ink, BorderThickness = new Thickness(0, Paper.Hair, 0, Paper.Hair), Child = body });
        return section;
    }

    // Text on the screentone panel sits on a small blank patch so it stays readable.
    private static Border Patch(UIElement child, Thickness padding, double radius) =>
        new() { Background = Paper.Field, Padding = padding, CornerRadius = new CornerRadius(radius), HorizontalAlignment = radius == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Stretch, Child = child };

    private Button Caption(string name, string glyph, Action act)
    {
        var button = new Button { Style = Paper.Style("Caption"), Content = new Shapes.Path { Data = Geometry.Parse(glyph), Stroke = Paper.Ink, StrokeThickness = 1.2, Width = 14, Height = 14 } };
        Named(button, name);
        button.Click += (_, _) => act();
        return button;
    }

    // A small drawing of a comic viewer with a second window over it, and one dashed mark per capture choice.
    private static (FrameworkElement Drawing, Shapes.Rectangle[] Marks) Preview()
    {
        var grey = new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF2));
        var canvas = new Canvas { Width = 360, Height = 207 };
        void Put(double left, double top, double width, double height, Brush fill, Brush? stroke = null)
        {
            var box = new Shapes.Rectangle { Width = width, Height = height, Fill = fill, Stroke = stroke ?? Paper.Ink, StrokeThickness = 1 };
            Canvas.SetLeft(box, left); Canvas.SetTop(box, top); canvas.Children.Add(box);
        }
        Put(28, 20, 200, 170, Paper.Field); Put(28, 20, 200, 14, Paper.Rule);
        Put(73, 47, 54, 40, grey); Put(131, 47, 54, 40, Paper.Ink); Put(73, 91, 112, 44, grey); Put(73, 139, 54, 40, Paper.Ink); Put(131, 139, 54, 40, grey);
        var other = new Shapes.Rectangle { Width = 132, Height = 104, Fill = grey, Stroke = Paper.Pencil, StrokeThickness = 1, RadiusX = 3, RadiusY = 3 };
        Canvas.SetRight(other, 28); Canvas.SetTop(other, 34); canvas.Children.Add(other);
        Shapes.Rectangle Mark() => new() { Stroke = Paper.Shu, StrokeThickness = 2, StrokeDashArray = new DoubleCollection { 3, 2 }, RadiusX = 2, RadiusY = 2 };
        var marks = new[] { Mark(), Mark(), Mark() };
        marks[0].Width = 124; marks[0].Height = 146; Canvas.SetLeft(marks[0], 66); Canvas.SetTop(marks[0], 54);
        marks[1].Width = 208; marks[1].Height = 178; Canvas.SetLeft(marks[1], 24); Canvas.SetTop(marks[1], 16);
        marks[2].Margin = new Thickness(8);
        canvas.Children.Add(marks[0]); canvas.Children.Add(marks[1]);
        // Drawn at one size and scaled as a whole, so it fills the panel at any window width.
        var drawing = new Grid { Width = 360, Height = 207 };
        drawing.Children.Add(canvas); drawing.Children.Add(marks[2]);
        return (new Border { MaxHeight = 420, Background = Paper.Field, BorderBrush = Paper.Ink, BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(8), Child = new Viewbox { Child = drawing } }, marks);
    }

    private void Describe()
    {
        if (source.SelectedItem is not LanguageChoice from || target.SelectedItem is not LanguageChoice to) return;
        summary.Text = $"{from.Name} to {to.Name} · {readingMode.SelectedItem} · {(CurrentSettings().Session().AutoStyling ? "Matched" : "Plain")} lettering";
    }

    private async Task ShowGraphicsMemoryAsync(FrameworkElement row)
    {
        if (await graphics is not { } memory) return;
        string fit = LocalWindowSettings.FirstRunMode(memory) == ReadingMode.BestQuality ? "Best quality fits" : "Fast fits";
        int size = (int)Math.Round(memory / 1024.0);
        railMemory.Text = $"This PC · {size} GB VRAM\n{fit}";
        optionsMemory.Text = $"This PC · {size} GB graphics memory · {fit}";
        row.Visibility = Visibility.Visible;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    // A no-break space: the number and its unit stay on one line.
    private static string Gigabytes(long bytes) => $"{bytes / 1073741824.0:0.0}\u00A0GB";

    private static StackPanel ModelWords(string name, long bytes, TranslatorEstimate estimate)
    {
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { Text = $"{name} · {Gigabytes(bytes)}{(estimate.Recommended ? "" : estimate.Fit == TranslatorFit.Slower ? " · slower here" : " · not recommended")}", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        words.Children.Add(new TextBlock { Text = estimate.Words, Opacity = 0.8, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        return words;
    }

    private async Task RefreshTranslatorsAsync()
    {
        long? memory = await graphics;
        var installed = await Task.Run(() => TranslatorModels.Installed(root));
        noModels.Visibility = installed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        translators.Items.Clear();
        foreach (var item in installed)
        {
            var entry = new ListBoxItem { Content = ModelWords(item.Name, item.Bytes, TranslatorModels.Estimate(item.Bytes, item.Layers, memory)), Tag = item };
            System.Windows.Automation.AutomationProperties.SetName(entry, item.Name);
            translators.Items.Add(entry);
            if (SamePath(item.Folder, model.Text)) translators.SelectedItem = entry;
        }
    }

    private async Task CheckLinkAsync()
    {
        modelOffers.Children.Clear();
        if (TranslatorModels.ParseSource(modelLink.Text) is not { } source)
        {
            modelNote.Text = "Paste a Hugging Face model link, for example https://huggingface.co/tencent/Hy-MT2-7B-GGUF.";
            return;
        }
        try
        {
            modelNote.Text = "Asking Hugging Face which files this model has…";
            var files = await TranslatorModels.ListAsync(source.Repository, CancellationToken.None);
            if (source.File is not null) files = files.Where(file => file.Path == source.File).ToArray();
            if (files.Count == 0) { modelNote.Text = "That link has no GGUF file. This app runs GGUF models only."; return; }
            long? memory = await graphics;
            // The layer count is in the file, which is not here yet; 32 is typical and only matters for a model too large for the card.
            foreach (var file in files)
                Offer(Path.GetFileName(file.Path), file.Bytes, 32, (progress, token) => TranslatorModels.DownloadAsync(root, file, progress, token), memory);
            modelNote.Text = "Choose a file to install. The estimate is for this PC.";
        }
        catch (Exception error) when (error is System.Net.Http.HttpRequestException or InvalidOperationException or JsonException or TaskCanceledException)
        {
            modelNote.Text = error is InvalidOperationException ? error.Message : "Could not reach Hugging Face. Check the connection and try again.";
        }
    }

    private void Offer(string name, long bytes, int layers, Func<IProgress<double>, CancellationToken, Task<string>> installer, long? memory)
    {
        var button = new Button { Style = Paper.Style("Quiet"), Content = "Install", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        Named(button, "Install " + name);
        var row = new DockPanel { Margin = new Thickness(0, 8, 0, 8) };
        DockPanel.SetDock(button, Dock.Right);
        row.Children.Add(button); row.Children.Add(ModelWords(name, bytes, TranslatorModels.Estimate(bytes, layers, memory)));
        modelOffers.Children.Add(Ruled(row));
        button.Click += async (_, _) =>
        {
            if (install is not null) { install.Cancel(); return; }
            using var running = install = new CancellationTokenSource();
            button.Content = "Cancel";
            try
            {
                var progress = new Progress<double>(done => modelNote.Text = $"Installing {name}: {done:P0} of {Gigabytes(bytes)}.");
                modelNote.Text = $"Installing {name}…";
                await installer(progress, running.Token);
                modelOffers.Children.Clear();
                modelNote.Text = $"{name} is installed. Choose it above to use it.";
                await RefreshTranslatorsAsync();
            }
            catch (OperationCanceledException) { modelNote.Text = "Install cancelled. Nothing was kept."; }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException)
            {
                modelNote.Text = error is System.Net.Http.HttpRequestException ? "The download stopped. Nothing was kept; try again." : error.Message;
            }
            finally { install = null; button.Content = "Install"; }
        };
    }

    // Settings are fixed while a session runs; a new choice takes effect at the next start.
    private void Running(bool on)
    {
        // A fixed block dims as a whole: the controls in it have no dimmed look of their own, or they would dim twice.
        // shortcut: a control disabled on its own would look enabled, give the styles a disabled look when one is first disabled alone.
        foreach (var part in locked) { part.IsEnabled = !on; part.Opacity = on ? 0.6 : 1; }
        foreach (var note in lockNotes) note.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        foreach (var part in whileReading) part.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        watchLabel.Text = on ? "TSUZUKI IS READING" : "TSUZUKI WILL WATCH";
        status.FontSize = on ? 12 : 14;
        // The button under the keyboard is about to be replaced; the focus follows to the one that takes its place.
        bool held = start.IsKeyboardFocused || stop.IsKeyboardFocused;
        start.IsEnabled = !on; stop.IsEnabled = on;
        start.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        stop.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (held) (on ? stop : start).Focus();
    }

    private void UpdateReadingMode()
    {
        custom.Visibility = captionChoices.Visibility = readingMode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        modeDescription.Text = ModeWords[Math.Max(0, readingMode.SelectedIndex)];
        Describe();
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
        modelState.Text = "Loading models…";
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
            // A model too large for the card keeps only the layers that fit on it; the workers read this when they start.
            string weights = Directory.EnumerateFiles(saved.Model, "*.gguf").Single();
            var plan = TranslatorModels.Estimate(new FileInfo(weights).Length, TranslatorModels.ReadLayers(weights), await graphics);
            Environment.SetEnvironmentVariable("LOCAL_TRANSLATOR_GPU_LAYERS", plan.Fit == TranslatorFit.MostlyCpu ? plan.GpuLayers.ToString() : null);
            translator = new LocalTranslator(saved.Python, Path.Combine(root, "local-model", "worker.py"), saved.Model);
            preparedOcr = new SpatialOcr(Path.Combine(root, "models", "tessdata"), saved.Python,
                Path.Combine(root, "local-ocr", "worker.py"), Path.Combine(root, "models", "comic-text-detector", "comictextdetector.onnx"),
                saved.Session());
            await Task.WhenAll(translator.StartAsync(lifetime.Token),
                saved.Comics ? preparedOcr.WarmAsync(lifetime.Token) : Task.CompletedTask);
            ready = true;
            if (ReferenceEquals(preparationCancellation, lifetime) && !closing) modelState.Text = "Models ready";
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
                modelState.Text = "Models not ready";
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
            throw new InvalidOperationException("Install the local model first: run local-model/setup.ps1 in the project folder, then check the paths under Options, Advanced.");
    }

    private void RefreshWindows()
    {
        var old = windows.SelectedItem as WindowTarget;
        windows.ItemsSource = ScreenCapture.ListWindows();
        windows.SelectedItem = windows.Items.Cast<WindowTarget>().FirstOrDefault(w => w.Handle == old?.Handle);
        if (windows.SelectedItem is null && windows.Items.Count > 0) windows.SelectedIndex = 0;
    }

    private bool SelectArea()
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
            if (selector.ShowDialog() != true) return false;
            area = Rectangle.Round(selector.SelectedArea);
            updateCapture();
            return true;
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
                if ((reuse.IsChecked != true || !HasBox) && !SelectArea() || !HasBox)
                    throw new InvalidOperationException("Draw a box around the page to start.");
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
                if (screens.SelectedItem is not ScreenChoice { Screen: var selected }) throw new InvalidOperationException("Select a screen.");
                getBounds = () => Forms.Screen.AllScreens.FirstOrDefault(s => s.DeviceName == selected.DeviceName)?.Bounds;
            }
            var saved = CurrentSettings();
            ValidateModelPaths(saved);
            SaveSettings();
            PrepareModels();
            cancellation = new CancellationTokenSource(); uncaught = null;
            Running(true);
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
            bool hideOriginals = comics.IsChecked == true && Overwrite;
            if (selectedWindow != 0)
                ocr.TitleCandidates = () => ReadingSeries.TitleCandidates(ScreenCapture.WindowTitle(selectedWindow));
            var windowSource = PresentationSource.FromVisual(this) as HwndSource
                ?? throw new InvalidOperationException("The translation window is not ready.");
            nint overlayWindow = new WindowInteropHelper(overlay).EnsureHandle();
            using var navigation = new NavigationInputObserver(windowSource, getBounds, selectedWindow,
                new WindowInteropHelper(this).Handle, overlayWindow);
            navigation.Lift += overlay.Lift; navigation.Backlight += overlay.Backlight;
            using var lift = new LiftGesture(overlayWindow, new WindowInteropHelper(this).Handle, selectedWindow, Dispatcher, overlay.Lift, overlay.Backlight);
            var session = new LiveTranslationSession(translator!, overlay, text => status.Text = text, ocr, navigation,
                Path.Combine(root, ".cache", "live-qa")) { Scope = selectedWindow == 0 ? null : new UiaReadingScope(selectedWindow) };
            await session.RunAsync(getBounds, sourceCode, (string)target.SelectedValue,
                Overwrite ? SubtitleStyle.Overwrite : SubtitleStyle.Overlay, (int)padding.Value,
                cancellation.Token, hideOriginals, saved.SessionCaptionStyle());
        }
        catch (OperationCanceledException) when (uncaught is null)
        {
            // A failed worker shutdown keeps its own status; it is not a clean stop.
            if (ocr?.Shutdown is not { Outcome: "failed" }) status.Text = "Reading stopped.";
        }
        catch (Exception error) when (cancellation is null) { status.Text = error.Message; }   // a choice is missing, nothing ran yet
        catch (Exception error)
        {
            if (uncaught is null && (preparationError is null || error.InnerException != preparationError)) EventLog.WriteFault("fatal", error, EventLog.Level.Fatal);
            status.Text = (uncaught ?? error).Message + (EventLog.FilePath is { } log ? $" The log file is {log}" : "");
        }
        finally
        {
            overlay.Lift(false); overlay.Backlight(false);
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
                modelState.Text = "Models load when you start";
            }
            Running(false);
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
            style.SelectedIndex = saved.Overwrite ? 0 : 1; comics.IsChecked = saved.Comics;
            padding.Value = Math.Clamp(saved.Padding, 0, 30);
            backlightLevel.Value = saved.BacklightPercent; liftHold.Value = saved.LiftHoldMs; liftSpeed.Value = saved.LiftMs; frostLevel.Value = saved.BacklightFrostPercent;
            area = new Rectangle(saved.AreaX, saved.AreaY, saved.AreaWidth, saved.AreaHeight);
            reuse.IsChecked = saved.ReuseArea;
            mode.SelectedIndex = Math.Clamp(saved.Capture, 0, 2);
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
            python.Text, model.Text, Overwrite, (int)padding.Value, comics.IsChecked == true,
            caption.Role.ToString(), caption.Typeface ?? "Auto", caption.Weight?.ToString() ?? "Auto",
            caption.Foreground ?? "Auto", caption.Effect?.ToString() ?? "Auto", 1,
            LocalWindowSettings.CurrentSettingsVersion, ((ReadingMode)readingMode.SelectedIndex).ToString(),
            inpainting.IsChecked == true, autoStyling.IsChecked == true, modeNoticeShown,
            area.X, area.Y, area.Width, area.Height, reuse.IsChecked == true, mode.SelectedIndex,
            (int)backlightLevel.Value, (int)liftHold.Value, (int)liftSpeed.Value, (int)frostLevel.Value);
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

    private sealed record LanguageChoice(string Code, string Name)
    {
        public override string ToString() => Name;
    }
    private sealed record ScreenChoice(Forms.Screen Screen, int Number)
    {
        public override string ToString() => $"Display {Number} · {Screen.Bounds.Width} × {Screen.Bounds.Height}";
    }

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

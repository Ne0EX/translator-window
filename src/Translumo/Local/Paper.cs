using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Shell;

namespace Translumo.Local;

/// One row of a card list or of the rail. Its title is what a screen reader announces.
internal sealed record Choice(string Title, string Detail, string Key, Geometry Icon)
{
    public override string ToString() => Title;
}

/// The tracing-paper material: the page is never textured, a sheet is matte paper, finished text is solid ink.
internal static class Paper
{
    // shortcut: read once at start, so a reader who turns high contrast on while the app runs restarts it.
    internal static readonly bool HighContrast = SystemParameters.HighContrast;
    /// One device pixel in layout units, so a rule stays a crisp single pixel at 125, 150 or 200 percent.
    // shortcut: sized for the system scale, so on a monitor with a very different scale a rule can be two pixels; revisit if a reader reports it.
    internal static readonly double Hair = 96.0 / GetDpiForSystem();
    internal static readonly FontFamily Sans = new("Segoe UI"), Mono = new("Cascadia Mono, Consolas"), Serif = new("Georgia, Yu Mincho");
    internal static readonly ResourceDictionary Look = (ResourceDictionary)XamlReader.Parse(Colours(Styles));
    internal static Brush Ink => (Brush)Look["Ink"];
    internal static Brush Pencil => (Brush)Look["Pencil"];
    internal static Brush Rule => (Brush)Look["Rule"];
    /// A faint fill for hover and pills. Clear in high contrast, where a fill in the ink color would hide the text on it.
    internal static Brush Tint => (Brush)Look["Tint"];
    internal static Brush Leaf => (Brush)Look["Leaf"];
    internal static Brush Field => (Brush)Look["Field"];
    internal static Brush Shu => (Brush)Look["Shu"];
    /// A second sheet region: whiter, with no blur of its own.
    internal static Brush Layer => (Brush)Look["Layer"];
    /// Screentone, the dot pattern of printed manga.
    internal static Brush Tone => (Brush)Look["Tone"];
    internal static Style Style(string key) => (Style)Look[key];

    /// Turns a window into a sheet. The desktop shows through it, blurred by Windows, under a paper wash and grain.
    /// Without that blur (older Windows, transparency turned off, high contrast) the sheet is opaque.
    internal static void Lay(Window window, UIElement content, double captionHeight)
    {
        var wash = new Border { Background = (Brush)Look["Opaque"] };
        var sheet = new Grid();
        sheet.Children.Add(wash);
        if (!HighContrast)
            foreach (var (name, size) in new[] { ("Cloud", 640.0), ("Grain", 256.0) })
                if (Tile(name, size) is { } tile) sheet.Children.Add(new Rectangle { Fill = tile, IsHitTestVisible = false });
        sheet.Children.Add(content);
        window.Resources.MergedDictionaries.Add(Look);
        window.UseLayoutRounding = true;
        window.Content = sheet;
        window.Background = Brushes.Transparent;
        // No system caption: its buttons would be drawn under the wash. The window keeps its frame, shadow and corners.
        window.WindowStyle = WindowStyle.None;
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            GlassFrameThickness = new Thickness(-1), CaptionHeight = captionHeight,
            ResizeBorderThickness = SystemParameters.WindowResizeBorderThickness, CornerRadius = default
        });
        // Subscribed after the chrome is set: the hook added last sees a window message first.
        window.SourceInitialized += (_, _) =>
        {
            nint handle = new WindowInteropHelper(window).Handle;
            var source = HwndSource.FromHwnd(handle)!;
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
            bool seeThrough = Backdrop(handle, graphite: false);
            if (seeThrough) wash.Background = (Brush)Look["Wash"];
            // Windows blurs behind a window only while its frame is drawn active, so the frame stays active when focus leaves.
            // shortcut: a sheet that opens without focus is opaque until it is first focused, revisit if readers start the app from scripts.
            source.AddHook((nint _, int message, nint wParam, nint lParam, ref bool handled) =>
            {
                if (message == 0x0046) FitWorkArea(handle, lParam);        // WM_WINDOWPOSCHANGING
                if (message != 0x0086 || wParam != 0 || !seeThrough) return 0;      // WM_NCACTIVATE, focus is leaving
                handled = true;
                DefWindowProc(handle, message, 1, -1);
                return 1;
            });
        };
    }

    // A window without a caption maximizes over the taskbar, so a maximized sheet is put on the work area of the monitor
    // Windows chose for it. Done as it is placed, not through WM_GETMINMAXINFO: Windows rescales those sizes on a monitor
    // larger than the primary one.
    // shortcut: with an auto-hidden taskbar the work area is the whole screen, so a maximized sheet may keep the taskbar
    // from sliding in. Leave one pixel free on that edge when a reader reports it.
    private static void FitWorkArea(nint window, nint placement)
    {
        var place = Marshal.PtrToStructure<Placement>(placement);
        if (!IsZoomed(window) || (place.Flags & 3) != 0) return;       // not maximized, or not both moved and sized
        var proposed = new Box { Left = place.X, Top = place.Y, Right = place.X + place.Width, Bottom = place.Y + place.Height };
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromRect(ref proposed, 2), ref monitor)) return;
        var work = monitor.Work;
        // Only a placement that covers the whole work area is cut back, so a smaller one is never fought.
        if (proposed.Left > work.Left || proposed.Top > work.Top || proposed.Right < work.Right || proposed.Bottom < work.Bottom) return;
        (place.X, place.Y, place.Width, place.Height) = (work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top);
        Marshal.StructureToPtr(place, placement, false);
    }

    internal static bool Backdrop(nint window, bool graphite)
    {
        if (HighContrast || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)) return false;
        int dark = graphite ? 1 : 0, acrylic = 3;
        DwmSetWindowAttribute(window, 20, ref dark, sizeof(int));                 // DWMWA_USE_IMMERSIVE_DARK_MODE
        return DwmSetWindowAttribute(window, 38, ref acrylic, sizeof(int)) == 0;  // DWMWA_SYSTEMBACKDROP_TYPE = transient window
    }

    [StructLayout(LayoutKind.Sequential)] private struct Box { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Placement { public nint Window, After; public int X, Y, Width, Height, Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Box Area, Work; public int Flags; }
    [DllImport("user32.dll")] private static extern nint DefWindowProc(nint window, int message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint window);
    [DllImport("user32.dll")] private static extern nint MonitorFromRect(ref Box box, int flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    internal static Brush? Tile(string name, double size)
    {
        using var stream = typeof(Paper).Assembly.GetManifestResourceStream("Translumo.Paper." + name + ".png");
        if (stream is null) return null;
        var brush = new ImageBrush(BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad))
        { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, size, size), ViewportUnits = BrushMappingMode.Absolute };
        brush.Freeze();
        return brush;
    }

    private static string Colours(string xaml)
    {
        string C(Color color) => color.ToString();
        var ink = HighContrast ? SystemColors.WindowTextColor : Color.FromRgb(0x11, 0x11, 0x11);
        var sheet = HighContrast ? SystemColors.WindowColor : Color.FromRgb(0xFA, 0xFA, 0xF7);
        return xaml.Replace("#INK", C(ink))
            .Replace("#PENCIL", C(HighContrast ? ink : Color.FromRgb(0x33, 0x33, 0x33)))
            .Replace("#RULE", C(HighContrast ? ink : Color.FromArgb(0x24, 0x11, 0x11, 0x11)))
            .Replace("#HAIR", Hair.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture))
            .Replace("#TINT", C(HighContrast ? Colors.Transparent : Color.FromArgb(0x24, 0x11, 0x11, 0x11)))
            .Replace("#PRESS", C(HighContrast ? Colors.Transparent : Color.FromArgb(0x3D, 0x11, 0x11, 0x11)))
            .Replace("#LEAF", C(HighContrast ? sheet : Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF)))
            .Replace("#FIELD", C(HighContrast ? sheet : Colors.White))
            .Replace("#FILL", C(HighContrast ? SystemColors.HighlightColor : ink))
            .Replace("#ONINK", C(HighContrast ? SystemColors.HighlightTextColor : Colors.White))
            .Replace("#LAYER", C(HighContrast ? Colors.Transparent : Color.FromArgb(0x80, sheet.R, sheet.G, sheet.B)))
            .Replace("#TONE", C(HighContrast ? Colors.Transparent : Color.FromArgb(0x4D, 0x11, 0x11, 0x11)))
            .Replace("#OPAQUE", C(sheet))
            .Replace("#WASH", C(Color.FromArgb(0x8A, sheet.R, sheet.G, sheet.B)));
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    private const string Styles = """
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
  <SolidColorBrush x:Key="Ink" Color="#INK"/>
  <SolidColorBrush x:Key="Pencil" Color="#PENCIL"/>
  <SolidColorBrush x:Key="Rule" Color="#RULE"/>
  <SolidColorBrush x:Key="Tint" Color="#TINT"/>
  <SolidColorBrush x:Key="Press" Color="#PRESS"/>
  <SolidColorBrush x:Key="Leaf" Color="#LEAF"/>
  <SolidColorBrush x:Key="Field" Color="#FIELD"/>
  <SolidColorBrush x:Key="Fill" Color="#FILL"/>
  <SolidColorBrush x:Key="OnInk" Color="#ONINK"/>
  <SolidColorBrush x:Key="Opaque" Color="#OPAQUE"/>
  <SolidColorBrush x:Key="Wash" Color="#WASH"/>
  <SolidColorBrush x:Key="Shu" Color="#C8321E"/>
  <SolidColorBrush x:Key="Layer" Color="#LAYER"/>
  <DrawingBrush x:Key="Tone" TileMode="Tile" Viewport="0,0,4,4" ViewportUnits="Absolute">
    <DrawingBrush.Drawing>
      <DrawingGroup>
        <GeometryDrawing Brush="Transparent">
          <GeometryDrawing.Geometry><RectangleGeometry Rect="0,0,4,4"/></GeometryDrawing.Geometry>
        </GeometryDrawing>
        <GeometryDrawing Brush="#TONE">
          <GeometryDrawing.Geometry><EllipseGeometry Center="2,2" RadiusX="0.9" RadiusY="0.9"/></GeometryDrawing.Geometry>
        </GeometryDrawing>
      </DrawingGroup>
    </DrawingBrush.Drawing>
  </DrawingBrush>

  <Style x:Key="Focus">
    <Setter Property="Control.Template">
      <Setter.Value>
        <ControlTemplate>
          <Rectangle Margin="-3" RadiusX="8" RadiusY="8" Stroke="{StaticResource Ink}" StrokeThickness="2"/>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="List" TargetType="ListBox">
    <Setter Property="Background" Value="Transparent"/>
    <Setter Property="BorderBrush" Value="{StaticResource Ink}"/>
    <Setter Property="BorderThickness" Value="0"/>
    <Setter Property="Padding" Value="0"/>
    <Setter Property="KeyboardNavigation.TabNavigation" Value="Once"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="ListBox">
          <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{TemplateBinding BorderThickness}" Padding="{TemplateBinding Padding}" CornerRadius="8">
            <ItemsPresenter/>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="Mark" TargetType="ListBoxItem">
    <Setter Property="Foreground" Value="{StaticResource Ink}"/>
    <Setter Property="Background" Value="Transparent"/>
    <Setter Property="BorderBrush" Value="Transparent"/>
    <Setter Property="BorderThickness" Value="0"/>
    <Setter Property="Padding" Value="12,0"/>
    <Setter Property="Margin" Value="0,0,0,4"/>
    <Setter Property="MinHeight" Value="40"/>
    <Setter Property="FontWeight" Value="Medium"/>
    <Setter Property="HorizontalContentAlignment" Value="Stretch"/>
    <Setter Property="VerticalContentAlignment" Value="Center"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource Focus}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="ListBoxItem">
          <Border x:Name="b" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="6" Padding="{TemplateBinding Padding}">
            <ContentPresenter HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}" VerticalAlignment="{TemplateBinding VerticalContentAlignment}"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="b" Property="Background" Value="{StaticResource Tint}"/>
            </Trigger>
            <Trigger Property="IsSelected" Value="True">
              <Setter TargetName="b" Property="Background" Value="{StaticResource Fill}"/>
              <Setter Property="Foreground" Value="{StaticResource OnInk}"/>
              <Setter Property="FontWeight" Value="SemiBold"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key="Card" TargetType="ListBoxItem" BasedOn="{StaticResource Mark}">
    <Setter Property="Background" Value="{StaticResource Leaf}"/>
    <Setter Property="BorderBrush" Value="{StaticResource Ink}"/>
    <Setter Property="BorderThickness" Value="#HAIR"/>
    <Setter Property="Padding" Value="16,10"/>
    <Setter Property="Margin" Value="0,0,0,8"/>
    <Setter Property="MinHeight" Value="64"/>
  </Style>
  <Style x:Key="Segment" TargetType="ListBoxItem" BasedOn="{StaticResource Mark}">
    <Setter Property="Margin" Value="0"/>
    <Setter Property="MinHeight" Value="34"/>
    <Setter Property="FontWeight" Value="SemiBold"/>
    <Setter Property="HorizontalContentAlignment" Value="Center"/>
  </Style>
  <Style x:Key="Segments" TargetType="ListBox" BasedOn="{StaticResource List}">
    <Setter Property="BorderThickness" Value="#HAIR"/>
    <Setter Property="Padding" Value="2"/>
    <Setter Property="ItemContainerStyle" Value="{StaticResource Segment}"/>
    <Setter Property="ItemsPanel">
      <Setter.Value>
        <ItemsPanelTemplate><UniformGrid Rows="1"/></ItemsPanelTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <DataTemplate x:Key="CardContent">
    <DockPanel>
      <Path DockPanel.Dock="Left" Width="24" Height="24" Margin="0,0,16,0" VerticalAlignment="Center" Data="{Binding Icon}" StrokeThickness="1.5" StrokeStartLineCap="Round" StrokeEndLineCap="Round" StrokeLineJoin="Round"
            Stroke="{Binding Foreground, RelativeSource={RelativeSource AncestorType=ListBoxItem}}"/>
      <TextBlock DockPanel.Dock="Right" Margin="16,0,0,0" VerticalAlignment="Center" FontFamily="Cascadia Mono, Consolas" FontSize="11" FontWeight="Normal" Opacity="0.8" Text="{Binding Key}"/>
      <StackPanel VerticalAlignment="Center">
        <TextBlock FontSize="16" FontWeight="SemiBold" Text="{Binding Title}"/>
        <TextBlock FontSize="12" FontWeight="Normal" Opacity="0.8" TextWrapping="Wrap" Text="{Binding Detail}"/>
      </StackPanel>
    </DockPanel>
  </DataTemplate>
  <DataTemplate x:Key="RailContent">
    <StackPanel Orientation="Horizontal">
      <Viewbox Width="18" Height="18">
        <Path Width="24" Height="24" Data="{Binding Icon}" StrokeThickness="1.6" StrokeStartLineCap="Round" StrokeEndLineCap="Round" StrokeLineJoin="Round"
              Stroke="{Binding Foreground, RelativeSource={RelativeSource AncestorType=ListBoxItem}}"/>
      </Viewbox>
      <TextBlock Margin="12,0,0,0" VerticalAlignment="Center" Text="{Binding Title}"/>
    </StackPanel>
  </DataTemplate>

  <Style x:Key="Switch" TargetType="CheckBox">
    <Setter Property="Foreground" Value="{StaticResource Ink}"/>
    <Setter Property="FontWeight" Value="Medium"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource Focus}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="CheckBox">
          <DockPanel x:Name="root" Background="Transparent">
            <Border x:Name="track" DockPanel.Dock="Right" Width="44" Height="24" Margin="16,0,0,0" VerticalAlignment="Center" CornerRadius="12" BorderThickness="1.5" BorderBrush="{StaticResource Pencil}" Background="{StaticResource Field}">
              <Ellipse x:Name="knob" Width="16" Height="16" Margin="2.5,0" HorizontalAlignment="Left" Fill="{StaticResource Pencil}"/>
            </Border>
            <ContentPresenter VerticalAlignment="Center"/>
          </DockPanel>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="track" Property="BorderBrush" Value="{StaticResource Ink}"/>
              <Setter TargetName="knob" Property="Fill" Value="{StaticResource Ink}"/>
            </Trigger>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="root" Property="Opacity" Value="0.45"/>
            </Trigger>
            <Trigger Property="IsChecked" Value="True">
              <Setter TargetName="track" Property="Background" Value="{StaticResource Fill}"/>
              <Setter TargetName="track" Property="BorderBrush" Value="{StaticResource Fill}"/>
              <Setter TargetName="knob" Property="Fill" Value="{StaticResource OnInk}"/>
              <Setter TargetName="knob" Property="HorizontalAlignment" Value="Right"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key="Check" TargetType="CheckBox">
    <Setter Property="Foreground" Value="{StaticResource Ink}"/>
    <Setter Property="MinHeight" Value="40"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource Focus}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="CheckBox">
          <StackPanel x:Name="root" Orientation="Horizontal" Background="Transparent">
            <Border x:Name="box" Width="18" Height="18" VerticalAlignment="Center" CornerRadius="3" BorderThickness="1.5" BorderBrush="{StaticResource Ink}" Background="{StaticResource Field}">
              <Path x:Name="tick" Data="M3 7.5 L6.5 11 L12 4" Stroke="{StaticResource OnInk}" StrokeThickness="2" Visibility="Collapsed"/>
            </Border>
            <ContentPresenter Margin="12,0,0,0" VerticalAlignment="Center"/>
          </StackPanel>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="box" Property="Background" Value="{StaticResource Tint}"/>
            </Trigger>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="root" Property="Opacity" Value="0.45"/>
            </Trigger>
            <Trigger Property="IsChecked" Value="True">
              <Setter TargetName="box" Property="Background" Value="{StaticResource Fill}"/>
              <Setter TargetName="box" Property="BorderBrush" Value="{StaticResource Fill}"/>
              <Setter TargetName="tick" Property="Visibility" Value="Visible"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="Option" TargetType="ComboBoxItem">
    <Setter Property="Foreground" Value="{StaticResource Ink}"/>
    <Setter Property="Padding" Value="12,8"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="ComboBoxItem">
          <Border x:Name="b" Background="Transparent" Padding="{TemplateBinding Padding}">
            <ContentPresenter>
              <ContentPresenter.Resources>
                <Style TargetType="TextBlock"><Setter Property="TextTrimming" Value="CharacterEllipsis"/></Style>
              </ContentPresenter.Resources>
            </ContentPresenter>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsSelected" Value="True">
              <Setter TargetName="b" Property="Background" Value="{StaticResource Tint}"/>
              <Setter Property="FontWeight" Value="SemiBold"/>
            </Trigger>
            <Trigger Property="IsHighlighted" Value="True">
              <Setter TargetName="b" Property="Background" Value="{StaticResource Fill}"/>
              <Setter Property="Foreground" Value="{StaticResource OnInk}"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType="ComboBox">
    <Setter Property="Foreground" Value="{StaticResource Ink}"/>
    <Setter Property="MinHeight" Value="40"/>
    <Setter Property="MinWidth" Value="200"/>
    <Setter Property="ItemContainerStyle" Value="{StaticResource Option}"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource Focus}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="ComboBox">
          <Grid x:Name="root">
            <ToggleButton Focusable="False" IsChecked="{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}">
              <ToggleButton.Template>
                <ControlTemplate TargetType="ToggleButton">
                  <Border x:Name="face" Background="{StaticResource Field}" BorderBrush="{StaticResource Ink}" BorderThickness="#HAIR" CornerRadius="6">
                    <Path x:Name="chevron" Margin="0,0,12,0" HorizontalAlignment="Right" VerticalAlignment="Center" Data="M0 0 L4 4 L8 0" Stroke="{StaticResource Ink}" StrokeThickness="1.5"/>
                  </Border>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True">
                      <Setter TargetName="face" Property="Background" Value="{StaticResource Tint}"/>
                    </Trigger>
                    <Trigger Property="IsChecked" Value="True">
                      <Setter TargetName="chevron" Property="Data" Value="M0 4 L4 0 L8 4"/>
                    </Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
              </ToggleButton.Template>
            </ToggleButton>
            <ContentPresenter Margin="12,0,32,0" VerticalAlignment="Center" IsHitTestVisible="False" Content="{TemplateBinding SelectionBoxItem}" ContentTemplate="{TemplateBinding SelectionBoxItemTemplate}" ContentTemplateSelector="{TemplateBinding ItemTemplateSelector}" ContentStringFormat="{TemplateBinding SelectionBoxItemStringFormat}">
              <ContentPresenter.Resources>
                <Style TargetType="TextBlock"><Setter Property="TextTrimming" Value="CharacterEllipsis"/></Style>
              </ContentPresenter.Resources>
            </ContentPresenter>
            <Popup x:Name="PART_Popup" AllowsTransparency="True" Placement="Bottom" PopupAnimation="None" IsOpen="{TemplateBinding IsDropDownOpen}">
              <Border MinWidth="{Binding ActualWidth, RelativeSource={RelativeSource TemplatedParent}}" MaxWidth="560" MaxHeight="{TemplateBinding MaxDropDownHeight}" Margin="0,4,0,0" Background="{StaticResource Field}" BorderBrush="{StaticResource Ink}" BorderThickness="#HAIR" CornerRadius="6">
                <ScrollViewer VerticalScrollBarVisibility="Auto">
                  <ItemsPresenter/>
                </ScrollViewer>
              </Border>
            </Popup>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="root" Property="Opacity" Value="0.45"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType="TextBox">
    <Setter Property="Foreground" Value="{StaticResource Ink}"/>
    <Setter Property="CaretBrush" Value="{StaticResource Ink}"/>
    <Setter Property="Padding" Value="10,0"/>
    <Setter Property="MinHeight" Value="40"/>
    <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="TextBox">
          <Grid x:Name="root">
            <Border Background="{StaticResource Field}" BorderBrush="{StaticResource Ink}" BorderThickness="#HAIR" CornerRadius="6"/>
            <Rectangle x:Name="ring" Margin="#HAIR" RadiusX="5" RadiusY="5" Stroke="{StaticResource Ink}" StrokeThickness="2" Visibility="Collapsed" IsHitTestVisible="False"/>
            <ScrollViewer x:Name="PART_ContentHost" VerticalAlignment="Center" Focusable="False" HorizontalScrollBarVisibility="Hidden" VerticalScrollBarVisibility="Hidden"/>
            <TextBlock x:Name="hint" Margin="12,0" VerticalAlignment="Center" IsHitTestVisible="False" Opacity="0.7" Foreground="{StaticResource Pencil}" TextTrimming="CharacterEllipsis" Text="{TemplateBinding Tag}" Visibility="Collapsed"/>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property="Text" Value="">
              <Setter TargetName="hint" Property="Visibility" Value="Visible"/>
            </Trigger>
            <Trigger Property="IsKeyboardFocused" Value="True">
              <Setter TargetName="ring" Property="Visibility" Value="Visible"/>
            </Trigger>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="root" Property="Opacity" Value="0.45"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType="Slider">
    <Setter Property="MinHeight" Value="40"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource Focus}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Slider">
          <Grid x:Name="root" Background="Transparent">
            <Border Height="2" VerticalAlignment="Center" Opacity="0.35" Background="{StaticResource Pencil}"/>
            <Track x:Name="PART_Track">
              <Track.DecreaseRepeatButton>
                <RepeatButton Command="Slider.DecreaseLarge" Focusable="False">
                  <RepeatButton.Template>
                    <ControlTemplate TargetType="RepeatButton">
                      <Border Background="Transparent"><Border Height="2" VerticalAlignment="Center" Background="{StaticResource Fill}"/></Border>
                    </ControlTemplate>
                  </RepeatButton.Template>
                </RepeatButton>
              </Track.DecreaseRepeatButton>
              <Track.IncreaseRepeatButton>
                <RepeatButton Command="Slider.IncreaseLarge" Opacity="0" Focusable="False"/>
              </Track.IncreaseRepeatButton>
              <Track.Thumb>
                <Thumb>
                  <Thumb.Template>
                    <ControlTemplate TargetType="Thumb">
                      <Grid Width="16" Height="16" Background="Transparent">
                        <Ellipse x:Name="ring" Margin="-4" Stroke="{StaticResource Ink}" StrokeThickness="1.5" Visibility="Collapsed"/>
                        <Ellipse x:Name="dot" Fill="{StaticResource Fill}"/>
                      </Grid>
                      <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                          <Setter TargetName="ring" Property="Visibility" Value="Visible"/>
                        </Trigger>
                        <Trigger Property="IsDragging" Value="True">
                          <Setter TargetName="ring" Property="Visibility" Value="Visible"/>
                          <Setter TargetName="ring" Property="Stroke" Value="{StaticResource Shu}"/>
                          <Setter TargetName="dot" Property="Fill" Value="{StaticResource Shu}"/>
                        </Trigger>
                      </ControlTemplate.Triggers>
                    </ControlTemplate>
                  </Thumb.Template>
                </Thumb>
              </Track.Thumb>
            </Track>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="root" Property="Opacity" Value="0.45"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <!-- shortcut: vertical bars only, give a horizontal bar its own template when a page first scrolls sideways. -->
  <Style TargetType="ScrollBar">
    <Setter Property="Width" Value="12"/>
    <Setter Property="MinWidth" Value="12"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="ScrollBar">
          <Track x:Name="PART_Track" Margin="0,4" IsDirectionReversed="True">
            <Track.DecreaseRepeatButton>
              <RepeatButton Command="ScrollBar.PageUpCommand" Opacity="0" Focusable="False"/>
            </Track.DecreaseRepeatButton>
            <Track.IncreaseRepeatButton>
              <RepeatButton Command="ScrollBar.PageDownCommand" Opacity="0" Focusable="False"/>
            </Track.IncreaseRepeatButton>
            <Track.Thumb>
              <Thumb>
                <Thumb.Template>
                  <ControlTemplate TargetType="Thumb">
                    <Border Width="4" CornerRadius="2" Background="{StaticResource Pencil}"/>
                  </ControlTemplate>
                </Thumb.Template>
              </Thumb>
            </Track.Thumb>
          </Track>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style x:Key="Start" TargetType="Button">
    <Setter Property="Foreground" Value="{StaticResource OnInk}"/>
    <Setter Property="MinHeight" Value="64"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource Focus}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Button">
          <Grid x:Name="g">
            <Grid.ColumnDefinitions>
              <ColumnDefinition/>
              <ColumnDefinition Width="28"/>
            </Grid.ColumnDefinitions>
            <Rectangle x:Name="r" Fill="{StaticResource Fill}"/>
            <Path x:Name="n" Grid.Column="1" Margin="-1,0,0,0" Fill="{StaticResource Fill}" Stretch="Fill" Data="M0 0 L1 1 L0 2 Z"/>
            <ContentPresenter Grid.ColumnSpan="2" Margin="24,0,44,0" VerticalAlignment="Center"/>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="r" Property="Fill" Value="{StaticResource Pencil}"/>
              <Setter TargetName="n" Property="Fill" Value="{StaticResource Pencil}"/>
            </Trigger>
            <Trigger Property="IsPressed" Value="True">
              <Setter TargetName="r" Property="Fill" Value="{StaticResource Shu}"/>
              <Setter TargetName="n" Property="Fill" Value="{StaticResource Shu}"/>
            </Trigger>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="g" Property="Opacity" Value="0.45"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key="Halt" TargetType="Button">
    <Setter Property="Foreground" Value="{StaticResource OnInk}"/>
    <Setter Property="MinHeight" Value="64"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource Focus}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Button">
          <Grid x:Name="g">
            <Rectangle x:Name="r" Fill="{StaticResource Fill}"/>
            <ContentPresenter Margin="24,0" VerticalAlignment="Center"/>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="r" Property="Fill" Value="{StaticResource Pencil}"/>
            </Trigger>
            <Trigger Property="IsPressed" Value="True">
              <Setter TargetName="r" Property="Fill" Value="{StaticResource Shu}"/>
            </Trigger>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="g" Property="Opacity" Value="0.45"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key="Quiet" TargetType="Button">
    <Setter Property="Foreground" Value="{StaticResource Ink}"/>
    <Setter Property="Background" Value="{StaticResource Leaf}"/>
    <Setter Property="BorderBrush" Value="{StaticResource Ink}"/>
    <Setter Property="BorderThickness" Value="#HAIR"/>
    <Setter Property="Padding" Value="16,0"/>
    <Setter Property="MinHeight" Value="40"/>
    <Setter Property="FontWeight" Value="SemiBold"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource Focus}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Button">
          <Border x:Name="b" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="6" Padding="{TemplateBinding Padding}">
            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="b" Property="Background" Value="{StaticResource Tint}"/>
            </Trigger>
            <Trigger Property="IsPressed" Value="True">
              <Setter TargetName="b" Property="Background" Value="{StaticResource Press}"/>
            </Trigger>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="b" Property="Opacity" Value="0.45"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key="Caption" TargetType="Button" BasedOn="{StaticResource Quiet}">
    <Setter Property="Background" Value="Transparent"/>
    <Setter Property="BorderThickness" Value="0"/>
    <Setter Property="Padding" Value="0"/>
    <Setter Property="Width" Value="46"/>
    <Setter Property="IsTabStop" Value="False"/>
    <Setter Property="WindowChrome.IsHitTestVisibleInChrome" Value="True"/>
  </Style>
  <Style x:Key="Link" TargetType="Button">
    <Setter Property="Foreground" Value="{StaticResource Ink}"/>
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="FocusVisualStyle" Value="{StaticResource Focus}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Button">
          <TextBlock x:Name="t" FontWeight="SemiBold" TextDecorations="Underline" Text="{TemplateBinding Content}"/>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="t" Property="Opacity" Value="0.6"/>
            </Trigger>
            <Trigger Property="IsPressed" Value="True">
              <Setter TargetName="t" Property="Opacity" Value="0.4"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType="Expander">
    <Setter Property="Foreground" Value="{StaticResource Ink}"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Expander">
          <StackPanel>
            <ToggleButton MinHeight="48" FontSize="14" FontWeight="SemiBold" Foreground="{TemplateBinding Foreground}" FocusVisualStyle="{StaticResource Focus}" Content="{TemplateBinding Header}"
                          IsChecked="{Binding IsExpanded, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}">
              <ToggleButton.Template>
                <ControlTemplate TargetType="ToggleButton">
                  <Border x:Name="b" Background="Transparent" BorderBrush="{StaticResource Ink}" BorderThickness="0,#HAIR">
                    <DockPanel>
                      <Path x:Name="chevron" DockPanel.Dock="Right" Margin="0,0,4,0" VerticalAlignment="Center" Data="M0 0 L5 5 L10 0" Stroke="{StaticResource Ink}" StrokeThickness="1.5"/>
                      <ContentPresenter VerticalAlignment="Center"/>
                    </DockPanel>
                  </Border>
                  <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True">
                      <Setter TargetName="b" Property="Background" Value="{StaticResource Tint}"/>
                    </Trigger>
                    <Trigger Property="IsChecked" Value="True">
                      <Setter TargetName="chevron" Property="Data" Value="M0 5 L5 0 L10 5"/>
                    </Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
              </ToggleButton.Template>
            </ToggleButton>
            <ContentPresenter x:Name="content" Visibility="Collapsed"/>
          </StackPanel>
          <ControlTemplate.Triggers>
            <Trigger Property="IsExpanded" Value="True">
              <Setter TargetName="content" Property="Visibility" Value="Visible"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
</ResourceDictionary>
""";
}

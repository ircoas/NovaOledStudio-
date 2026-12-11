using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NovaOledStudio.Hardware;
using NovaOledStudio.Models;
using NovaOledStudio.Rendering;
using NovaOledStudio.Services;
using Drawing = System.Drawing;
using Media = System.Windows.Media;
using WinForms = System.Windows.Forms;

namespace NovaOledStudio;

public partial class MainWindow : Window
{
    private const int PreviewScale = 3; // 384x192 sub-pixel matrix
    private const int StudioScale = 4;  // 512x256 pixel editor

    // Frozen brushes (zero per-tick UI allocations!)
    private static readonly Media.SolidColorBrush s_dotConnectedBrush = CreateFrozenBrush(48, 209, 88);
    private static readonly Media.SolidColorBrush s_dotSearchingBrush = CreateFrozenBrush(245, 158, 11);
    private static readonly Media.SolidColorBrush s_knobActiveBrush = CreateFrozenBrush(41, 151, 255);
    private static readonly Media.SolidColorBrush s_knobIdleBrush = CreateFrozenBrush(39, 53, 79);

    private static Media.SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new Media.SolidColorBrush(Media.Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private readonly AppSettings _settings;
    private NovaOledProject _studioProject;

    private readonly NovaHidDriver _hidDriver = new();
    private readonly WasapiAudioAnalyzer _audioAnalyzer = new(autoStart: false);
    private readonly MediaSessionService _mediaService = new();
    private readonly SystemStatsService _statsService = new();
    private readonly GameProfileWatcher _gameWatcher = new();
    private readonly BurnInGuard _burnInGuard = new();
    private readonly ScreenComposer _composer;

    private readonly WriteableBitmap _previewBitmap;
    private readonly byte[] _previewPixelBuffer = new byte[OledBitmap.ScreenWidth * PreviewScale * OledBitmap.ScreenHeight * PreviewScale * 4];
    private OledBitmap? _lastRenderedPreviewFrame;
    private bool _lastRenderedGrid;

    private readonly WriteableBitmap _studioBitmap;
    private readonly byte[] _studioPixelBuffer = new byte[OledBitmap.ScreenWidth * StudioScale * OledBitmap.ScreenHeight * StudioScale * 4];
    private readonly List<OledBitmap> _studioUndoHistory = new();
    private const int MaxStudioUndoSteps = 30;
    private readonly Border[] _desktopSpectrumBars = new Border[WasapiAudioAnalyzer.BandCount];
    private readonly float[] _uiBands = new float[WasapiAudioAnalyzer.BandCount];
    private readonly float[] _uiPeaks = new float[WasapiAudioAnalyzer.BandCount];
    private readonly float[] _uiWave = new float[WasapiAudioAnalyzer.WaveformPoints];

    // Dedicated background USB HID worker (prevents HidD_SetFeature from ever blocking UI/dragging!)
    private readonly AutoResetEvent _usbWakeEvent = new(false);
    private Thread? _usbWorkerThread;
    private volatile OledBitmap? _queuedUsbFrame;
    private volatile int _queuedBrightness = -1;
    private volatile int _queuedSpecialCmd; // 1 = Blank, 2 = ReturnToStockUi
    private volatile bool _usbConnected;
    private volatile string _usbDeviceName = "Arctis Nova Pro Aranıyor...";
    private volatile bool _usbWorkerStop;

    private readonly DispatcherTimer _renderTimer;
    private WinForms.NotifyIcon? _trayIcon;

    // Pixel Studio Editor State
    private string _activeStudioTool = "Pen1";
    private int _studioFrameIndex;
    private bool _isStudioDragging;
    private bool _studioDragErase;
    private int _dragStartX, _dragStartY;
    private int _hoverX = -1, _hoverY = -1;
    private int _lastPenX = -1, _lastPenY = -1;
    private OledBitmap? _dragBaseSnapshot;

    private MediaTrackInfo? _latestMedia;
    private bool _isLoadingUi = true;
    private bool _isPaused;
    private bool _isExplicitExit;
    private bool _cleanupDone;
    private bool _deferredInitialized;
    private bool _shownTrayBalloonOnce;
    private bool _brightnessInitialized;
    private bool _isTickBusy;
    private int _uiTelemetryCounter;
    private bool _endpointsPopulated;

    public MainWindow(bool startMinimized = false)
    {
        InitializeComponent();

        _settings = AppSettings.Load();
        _audioAnalyzer.PreferredEndpointId = _settings.PreferredAudioEndpointId;

        _studioProject = NovaOledProject.LoadOrCreateWorkspace();
        _composer = new ScreenComposer(_studioProject);

        _previewBitmap = new WriteableBitmap(
            OledBitmap.ScreenWidth * PreviewScale,
            OledBitmap.ScreenHeight * PreviewScale,
            96, 96, Media.PixelFormats.Bgra32, null);
        OledPreviewImage.Source = _previewBitmap;

        _studioBitmap = new WriteableBitmap(
            OledBitmap.ScreenWidth * StudioScale,
            OledBitmap.ScreenHeight * StudioScale,
            96, 96, Media.PixelFormats.Bgra32, null);
        StudioCanvasImage.Source = _studioBitmap;

        ApplyTheme(_settings.ThemeStyle, animateCrossfade: false, isInitialStartup: true);
        LoadSettingsIntoUi();
        _isLoadingUi = false;

        // Paint an instant first OLED preview frame so the mockup is alive on Frame 1
        var initFrame = _composer.ComposeFrame(
            _settings, null, _audioAnalyzer, _statsService, _gameWatcher, _burnInGuard,
            false, null, out string initSummary);
        UpdateMockupOledPreview(initFrame);
        UpdateHeroTelemetry(initFrame, initSummary);

        _renderTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(38) // Background priority keeps 144Hz dragging & animations butter-smooth
        };
        _renderTimer.Tick += OnRenderTick;

        StateChanged += OnWindowStateChanged;
        Loaded += (_, _) => AnimateNavDropletToSelectedTab(immediate: true);
        SizeChanged += (_, _) => AnimateNavDropletToSelectedTab(immediate: true);
        NavTab0.SizeChanged += (_, _) =>
        {
            if (NavTab0.IsChecked == true && NavSlidingDroplet.Width != NavTab0.ActualWidth)
                AnimateNavDropletToSelectedTab(immediate: true);
        };

        SourceInitialized += (_, _) =>
        {
            ApplyWindowBackdrop(_settings.ThemeStyle);
            if (!startMinimized)
                EnsureWindowVisibleOnDesktop();
        };

        if (!startMinimized)
        {
            RootWindowContainer.Opacity = 0.0;
            ContentRendered += (_, _) =>
            {
                AnimateNavDropletToSelectedTab(immediate: true);
                var entranceFade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(140))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                RootWindowContainer.BeginAnimation(OpacityProperty, entranceFade);
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, InitializeDeferredServices);
            };
        }
        else
        {
            WindowState = WindowState.Minimized;
            Hide();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, InitializeDeferredServices);
        }
    }

    private void InitializeDeferredServices()
    {
        if (_deferredInitialized || _cleanupDone) return;
        _deferredInitialized = true;

        InitializeDesktopSpectrumBars();
        PopulateAudioEndpointsDropdown();
        RebuildMediaPriorityListUi();
        RebuildGameRulesListUi();
        _trayIcon = CreateSystemTrayIcon();

        _audioAnalyzer.Start();
        _statsService.StartBackgroundSampling(initialDelayMs: 200);
        StartUsbWorkerThread();
        _renderTimer.Start();
    }

    private void InitializeDesktopSpectrumBars()
    {
        DesktopSpectrumBarsGrid.Children.Clear();
        var barBrush = new Media.LinearGradientBrush(
            Media.Color.FromRgb(0, 229, 255),
            Media.Color.FromRgb(255, 87, 34),
            new System.Windows.Point(0, 1),
            new System.Windows.Point(0, 0));

        for (int i = 0; i < WasapiAudioAnalyzer.BandCount; i++)
        {
            var bar = new Border
            {
                Height = 3,
                Margin = new Thickness(2, 0, 2, 0),
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = barBrush
            };
            _desktopSpectrumBars[i] = bar;
            DesktopSpectrumBarsGrid.Children.Add(bar);
        }
    }

    private void EnsureWindowVisibleOnDesktop()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            ShowWindow(hwnd, 1);
            ShowWindow(hwnd, 9);
            SetForegroundWindow(hwnd);
        }
    }

    public void BringToFrontFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        EnsureWindowVisibleOnDesktop();
        Activate();
    }

    #region Custom Title Bar & Sidebar Navigation

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaxRestore();
            return;
        }
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnMinWindowClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaxRestoreWindowClick(object sender, RoutedEventArgs e) => ToggleMaxRestore();

    private void ToggleMaxRestore()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        bool isMax = WindowState == WindowState.Maximized;
        if (MaxRestoreBtn is not null)
            MaxRestoreBtn.Content = isMax ? "❐" : "□";
        if (RootWindowContainer is not null)
            RootWindowContainer.Margin = isMax ? new Thickness(7) : new Thickness(0);
    }

    private void OnCloseWindowClick(object sender, RoutedEventArgs e) => Close();

    private void OnMinimizeToTrayClick(object sender, RoutedEventArgs e)
    {
        Hide();
        ShowTrayMinimizedHintOnce();
    }

    private void OnToggleThemeClick(object sender, RoutedEventArgs e)
    {
        _settings.ThemeStyle = _settings.ThemeStyle switch
        {
            AppThemeStyle.LiquidDark => AppThemeStyle.LiquidLight,
            AppThemeStyle.LiquidLight => AppThemeStyle.LiquidDark,
            AppThemeStyle.ClassicDark => AppThemeStyle.LiquidDark,
            _ => AppThemeStyle.LiquidLight
        };
        _settings.IsLightTheme = _settings.ThemeStyle is AppThemeStyle.LiquidLight or AppThemeStyle.ClassicLight;
        ApplyTheme(_settings.ThemeStyle, animateCrossfade: true);
        _settings.Save();
    }

    private void OnThemePillChecked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        if (sender is RadioButton rb && int.TryParse(rb.Tag?.ToString(), out int val))
        {
            _settings.ThemeStyle = (AppThemeStyle)val;
            _settings.IsLightTheme = _settings.ThemeStyle is AppThemeStyle.LiquidLight or AppThemeStyle.ClassicLight;
            ApplyTheme(_settings.ThemeStyle, animateCrossfade: true);
            _settings.Save();
        }
    }

    private void ApplyTheme(AppThemeStyle style, bool animateCrossfade = false, bool isInitialStartup = false)
    {
        try
        {
            string relPath = style switch
            {
                AppThemeStyle.LiquidLight => "Themes/LiquidLightTheme.xaml",
                AppThemeStyle.ClassicDark => "Themes/DarkTheme.xaml",
                AppThemeStyle.ClassicLight => "Themes/LightTheme.xaml",
                _ => "Themes/LiquidDarkTheme.xaml"
            };

            var dicts = System.Windows.Application.Current.Resources.MergedDictionaries;
            // App.xaml already loads Themes/LiquidDarkTheme.xaml as MergedDictionaries[0] — skip redundant parse on startup!
            bool alreadyLoaded = isInitialStartup && style == AppThemeStyle.LiquidDark && dicts.Count > 0;
            if (!alreadyLoaded)
            {
                var newDict = new ResourceDictionary { Source = new Uri(relPath, UriKind.Relative) };
                if (dicts.Count > 0)
                    dicts[0] = newDict;
                else
                    dicts.Add(newDict);
            }

            bool isLight = style is AppThemeStyle.LiquidLight or AppThemeStyle.ClassicLight;

            if (ThemeToggleText is not null)
                ThemeToggleText.Text = isLight ? "Koyu Görünüm" : "Açık Görünüm";

            if (ThemeToggleIcon is not null &&
                TryFindResource(isLight ? "IconMoon" : "IconSun") is Media.Geometry geo)
            {
                ThemeToggleIcon.Data = geo;
            }

            bool prevLoad = _isLoadingUi;
            _isLoadingUi = true;
            if (ThemePillLiquidDark is not null) ThemePillLiquidDark.IsChecked = style == AppThemeStyle.LiquidDark;
            if (ThemePillLiquidLight is not null) ThemePillLiquidLight.IsChecked = style == AppThemeStyle.LiquidLight;
            if (ThemePillClassicDark is not null) ThemePillClassicDark.IsChecked = style == AppThemeStyle.ClassicDark;
            if (ThemePillClassicLight is not null) ThemePillClassicLight.IsChecked = style == AppThemeStyle.ClassicLight;
            _isLoadingUi = prevLoad;

            ApplyWindowBackdrop(style);

            if (animateCrossfade && RootWindowContainer is not null)
            {
                var fade = new DoubleAnimation(0.80, 1.0, TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                RootWindowContainer.BeginAnimation(OpacityProperty, fade);
            }
        }
        catch { }
    }

    private void ApplyWindowBackdrop(AppThemeStyle style)
    {
        bool isLiquid = style is AppThemeStyle.LiquidDark or AppThemeStyle.LiquidLight;
        bool isDark = style is AppThemeStyle.LiquidDark or AppThemeStyle.ClassicDark;

        if (LiquidAuroraLayer is not null)
            LiquidAuroraLayer.Visibility = isLiquid ? Visibility.Visible : Visibility.Collapsed;

        if (RootBackdropLayer is not null)
            RootBackdropLayer.Opacity = 1.0;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        try
        {
            // Native Win11 rounded hardware corners (DWMWCP_ROUND = 2)
            int cornerPref = 2;
            DwmSetWindowAttribute(hwnd, 33, ref cornerPref, sizeof(int));

            // Sync DWM shadow/border tone with Dark/Light mode
            int darkFlag = isDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref darkFlag, sizeof(int));

            // Explicitly disable Win11 Desktop Acrylic (3) to avoid the Win11 fast-drag frame-drop bug & preserve 100% ClearType!
            int noBackdrop = 0;
            DwmSetWindowAttribute(hwnd, 38, ref noBackdrop, sizeof(int));
        }
        catch { }
    }

    private void OnWindowPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (CursorLensTx is null) return;
        if (_settings.ThemeStyle is not (AppThemeStyle.LiquidDark or AppThemeStyle.LiquidLight))
            return;

        var pos = e.GetPosition(LiquidAuroraLayer);
        CursorLensTx.X = pos.X - 260;
        CursorLensTx.Y = pos.Y - 260;
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (NavTab2.IsChecked == true &&
            e.Key == Key.Z &&
            (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
            Keyboard.FocusedElement is not TextBox)
        {
            PerformStudioUndo();
            e.Handled = true;
        }
    }

    private void AnimateNavDropletToSelectedTab(bool immediate = false)
    {
        if (NavTabsHost is null || NavSlidingDroplet is null || !IsLoaded) return;

        RadioButton? selected = null;
        if (NavTab0.IsChecked == true) selected = NavTab0;
        else if (NavTab1.IsChecked == true) selected = NavTab1;
        else if (NavTab2.IsChecked == true) selected = NavTab2;
        else if (NavTab3.IsChecked == true) selected = NavTab3;
        else if (NavTab4.IsChecked == true) selected = NavTab4;
        else if (NavTab5.IsChecked == true) selected = NavTab5;

        if (selected is null || selected.ActualWidth <= 0) return;

        var pt = selected.TranslatePoint(new System.Windows.Point(0, 0), NavTabsHost);
        double targetX = pt.X;
        double targetW = selected.ActualWidth;
        double topY = Math.Max(0, (NavTabsHost.ActualHeight - NavSlidingDroplet.Height) / 2.0);
        Canvas.SetTop(NavSlidingDroplet, topY);

        if (immediate)
        {
            NavDropletTx.BeginAnimation(Media.TranslateTransform.XProperty, null);
            NavSlidingDroplet.BeginAnimation(WidthProperty, null);
            NavDropletTx.X = targetX;
            NavSlidingDroplet.Width = targetW;
            return;
        }

        // Elastic spring slide + width morph
        var moveAnim = new DoubleAnimation(targetX, TimeSpan.FromMilliseconds(360))
        {
            EasingFunction = new BackEase { Amplitude = 0.20, EasingMode = EasingMode.EaseOut }
        };
        var widthAnim = new DoubleAnimation(targetW, TimeSpan.FromMilliseconds(280))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        // Liquid droplet horizontal stretch & surface-tension snap mid-flight
        var stretchX = new DoubleAnimationUsingKeyFrames();
        stretchX.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        stretchX.KeyFrames.Add(new EasingDoubleKeyFrame(1.13, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(110)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        stretchX.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(360)), new BackEase { Amplitude = 0.22, EasingMode = EasingMode.EaseOut }));

        var stretchY = new DoubleAnimationUsingKeyFrames();
        stretchY.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        stretchY.KeyFrames.Add(new EasingDoubleKeyFrame(0.91, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(110)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        stretchY.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(360)), new BackEase { Amplitude = 0.22, EasingMode = EasingMode.EaseOut }));

        // Specular diagonal light pass across the moving glass capsule
        var shimmerAnim = new DoubleAnimation(-85, targetW + 45, TimeSpan.FromMilliseconds(420))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        NavDropletTx.BeginAnimation(Media.TranslateTransform.XProperty, moveAnim);
        NavSlidingDroplet.BeginAnimation(WidthProperty, widthAnim);
        NavDropletScale.BeginAnimation(Media.ScaleTransform.ScaleXProperty, stretchX);
        NavDropletScale.BeginAnimation(Media.ScaleTransform.ScaleYProperty, stretchY);
        NavDropletShimmerTx.BeginAnimation(Media.TranslateTransform.XProperty, shimmerAnim);
    }

    private void AnimatePageEntrance()
    {
        if (PagesTransitionHost is null || PagesSlideTx is null) return;

        var fadeIn = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(210))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var slideUp = new DoubleAnimation(10.0, 0.0, TimeSpan.FromMilliseconds(230))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        PagesTransitionHost.BeginAnimation(OpacityProperty, fadeIn);
        PagesSlideTx.BeginAnimation(Media.TranslateTransform.YProperty, slideUp);
    }

    private void OnNavTabChanged(object sender, RoutedEventArgs e)
    {
        if (Page0Overview is null) return;

        Page0Overview.Visibility = NavTab0.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Page1Media.Visibility = NavTab1.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Page2PixelStudio.Visibility = NavTab2.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Page3Gallery.Visibility = NavTab3.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Page4Hardware.Visibility = NavTab4.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Page5Protection.Visibility = NavTab5.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        AnimateNavDropletToSelectedTab(immediate: false);
        AnimatePageEntrance();

        if (NavTab1.IsChecked == true && !_endpointsPopulated)
            PopulateAudioEndpointsDropdown();
        if (NavTab2.IsChecked == true)
            RefreshStudioCanvasUi();
    }

    #endregion

    #region System Tray

    private WinForms.NotifyIcon CreateSystemTrayIcon()
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Nova OLED Studio'yu Aç", null, (_, _) => Dispatcher.Invoke(BringToFrontFromTray));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Akıllı Otomatik Mod", null, (_, _) => Dispatcher.Invoke(() => SwitchDisplayMode(OledDisplayMode.SmartAuto)));
        menu.Items.Add("Canlı Ses Visualizer", null, (_, _) => Dispatcher.Invoke(() => SwitchDisplayMode(OledDisplayMode.AudioVisualizer)));
        menu.Items.Add("Dev Donanım Monitörü", null, (_, _) => Dispatcher.Invoke(() => SwitchDisplayMode(OledDisplayMode.HardwareMonitor)));
        menu.Items.Add("Alfa Romeo 147 Şablonu", null, (_, _) => Dispatcher.Invoke(() => ActivateBuiltInGalleryPreset("AlfaRomeo")));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Ekranı Tamamen Karart", null, (_, _) => Dispatcher.Invoke(() => OnBlankNowClick(this, new RoutedEventArgs())));
        menu.Items.Add("Orijinal GameDAC Menüsü", null, (_, _) => Dispatcher.Invoke(() => OnReturnStockUiClick(this, new RoutedEventArgs())));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Tamamen Çıkış Yap", null, (_, _) => Dispatcher.Invoke(ExitApplicationCleanly));

        Drawing.Icon? trayIco = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
                trayIco = Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
        }
        catch { }
        trayIco ??= BuildFallbackTrayIcon();

        var notify = new WinForms.NotifyIcon
        {
            Icon = trayIco,
            Text = "Nova OLED Studio",
            Visible = true,
            ContextMenuStrip = menu
        };
        notify.DoubleClick += (_, _) => Dispatcher.Invoke(BringToFrontFromTray);
        return notify;
    }

    private static Drawing.Icon BuildFallbackTrayIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var bg = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 18, 24, 38));
            using var pen = new Drawing.Pen(Drawing.Color.FromArgb(255, 255, 87, 34), 2.5f);
            g.FillEllipse(bg, 2, 2, 28, 28);
            g.DrawEllipse(pen, 2, 2, 28, 28);
            using var f = new Drawing.Font("Segoe UI", 12f, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
            g.DrawString("N", f, Drawing.Brushes.White, 10f, 8f);
        }
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Drawing.Icon.FromHandle(hIcon);
            return (Drawing.Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    #endregion

    #region Main Render & Background USB HID Worker

    private void StartUsbWorkerThread()
    {
        _usbWorkerThread = new Thread(UsbWorkerLoop)
        {
            IsBackground = true,
            Name = "NovaUsbHidWorker"
        };
        _usbWorkerThread.Start();
    }

    private void UsbWorkerLoop()
    {
        while (!_usbWorkerStop)
        {
            _usbWakeEvent.WaitOne(250);
            if (_usbWorkerStop) break;

            try
            {
                int special = Interlocked.Exchange(ref _queuedSpecialCmd, 0);
                if (special == 1)
                {
                    _hidDriver.BlankScreen();
                    _usbConnected = _hidDriver.IsConnected;
                    _usbDeviceName = _hidDriver.ConnectedDeviceName;
                    continue;
                }
                if (special == 2)
                {
                    _hidDriver.ReturnToStockUi();
                    _usbConnected = _hidDriver.IsConnected;
                    _usbDeviceName = _hidDriver.ConnectedDeviceName;
                    continue;
                }

                int brt = Interlocked.Exchange(ref _queuedBrightness, -1);
                if (brt >= 1 && brt <= 10)
                {
                    _hidDriver.SetBrightness(brt);
                }

                var frame = Interlocked.Exchange(ref _queuedUsbFrame, null);
                if (frame is not null)
                {
                    bool ok = _hidDriver.DrawFrame(frame);
                    if (ok && !_brightnessInitialized)
                    {
                        _hidDriver.SetBrightness(_settings.Brightness);
                        _brightnessInitialized = true;
                    }
                    _usbConnected = ok;
                    _usbDeviceName = _hidDriver.ConnectedDeviceName;
                    if (!ok) _brightnessInitialized = false;
                }
            }
            catch
            {
                _usbConnected = false;
                _brightnessInitialized = false;
            }
        }
    }

    private async void OnRenderTick(object? sender, EventArgs e)
    {
        if (_isTickBusy) return;
        _isTickBusy = true;

        try
        {
            _latestMedia = await _mediaService.GetPrioritizedMediaAsync(_settings.MediaPriorities, _audioAnalyzer);

            bool forceStudioLive = NavTab2.IsChecked == true && StudioLiveOledCheck.IsChecked == true;
            OledBitmap? liveStudioBmp = forceStudioLive ? GetCurrentStudioPreviewFrame() : null;

            var frame = _composer.ComposeFrame(
                _settings,
                _latestMedia,
                _audioAnalyzer,
                _statsService,
                _gameWatcher,
                _burnInGuard,
                forceStudioLive,
                liveStudioBmp,
                out string summary);

            UpdateMockupOledPreview(frame);
            UpdateHeroTelemetry(frame, summary);
            UpdateDesktopSpectrumUi();

            _uiTelemetryCounter++;
            if (_uiTelemetryCounter >= 20)
            {
                _uiTelemetryCounter = 0;
                _statsService.SampleIfDue();
                UpdateHardwareCardsUi();
                if (!_endpointsPopulated && _audioAnalyzer.GetAvailableEndpoints().Count > 0)
                    PopulateAudioEndpointsDropdown();
            }

            if (_isPaused)
            {
                ActiveContentText.Text = "Gönderim Duraklatıldı";
                return;
            }

            double secsSinceKnob = (DateTime.UtcNow - _hidDriver.LastKnobActivityUtc).TotalSeconds;
            if (secsSinceKnob < 2.5)
            {
                KnobGlowRing.Stroke = s_knobActiveBrush;
                if (_hidDriver.LastHardwareVolume.HasValue)
                    MockupVolumeText.Text = $"SES %{_hidDriver.LastHardwareVolume}";

                if (_settings.AllowKnobNativeOverlay)
                {
                    ActiveContentText.Text = $"GameDAC Tekerleği Aktif ({MockupVolumeText.Text}) — Menüye Yol Veriliyor";
                    return;
                }
            }
            else
            {
                KnobGlowRing.Stroke = s_knobIdleBrush;
                MockupVolumeText.Text = _hidDriver.LastHardwareVolume.HasValue
                    ? $"SES %{_hidDriver.LastHardwareVolume}"
                    : "GEN 2";
            }

            // Hand off frame to background USB worker in 0.0001ms (UI thread never blocks on HidD_SetFeature!)
            _queuedUsbFrame = frame;
            _usbWakeEvent.Set();
            UpdateConnectionBadge(_usbConnected, _usbDeviceName);
        }
        finally
        {
            _isTickBusy = false;
        }
    }

    private void UpdateDesktopSpectrumUi()
    {
        if (NavTab1.IsChecked != true) return;

        _audioAnalyzer.GetSpectrumSnapshot(_uiBands, _uiPeaks, _uiWave);
        for (int i = 0; i < WasapiAudioAnalyzer.BandCount; i++)
        {
            double h = 3.0 + Math.Clamp(_uiBands[i], 0f, 1f) * 51.0;
            _desktopSpectrumBars[i].Height = h;
        }
        ActiveAudioEndpointBadge.Text = $"Aktif Yakalanan Çıkış: {_audioAnalyzer.ActiveEndpointName}";
    }

    private void UpdateHeroTelemetry(OledBitmap frame, string summary)
    {
        if (!_isPaused)
            ActiveContentText.Text = summary;

        double litPct = frame.LitRatio() * 100.0;
        string safety = litPct < 18 ? "Çok Güvenli" : (litPct < 40 ? "Dengeli" : "Parlak");
        LitRatioText.Text = $"%{litPct:0.0} • {safety}";

        var (sx, sy) = _burnInGuard.GetCurrentPixelOffset(_settings.PixelShift);
        ShiftAndBrtText.Text = $"({sx:+#;-#;0}, {sy:+#;-#;0}) px • Seviye {_settings.Brightness}/10";

        SidebarAudioText.Text = _audioAnalyzer.IsAudioPlaying
            ? $"Aktif (%{(int)Math.Clamp(_audioAnalyzer.MasterPeak * 140, 1, 100)})"
            : "Sessiz";
    }

    private void UpdateHardwareCardsUi()
    {
        string gpuTempPart = _statsService.GpuTempC.HasValue ? $" ({_statsService.GpuTempC:0}°C)" : "";
        SidebarHwText.Text = $"%{_statsService.CpuPercent:0} / %{_statsService.GpuPercent:0}{gpuTempPart}";

        CardCpuModelText.Text = _statsService.CpuName;
        string cpuTempStr = _statsService.CpuTempC.HasValue ? $" • {_statsService.CpuTempC:0}°C" : "";
        CardCpuText.Text = $"%{_statsService.CpuPercent:0}{cpuTempStr}";
        CardCpuBar.Value = _statsService.CpuPercent;
        CardCpuSourceText.Text = $"Kaynak: {_statsService.CpuSourceInfo}";

        string vramInfo = _statsService.GpuVramTotalGb > 0.5
            ? $" • VRAM {_statsService.GpuVramUsedGb:0.1}/{_statsService.GpuVramTotalGb:0} GB"
            : "";
        CardGpuHeaderText.Text = $"{_statsService.GpuName}{vramInfo}";
        CardGpuText.Text = _statsService.GpuTempC.HasValue
            ? $"%{_statsService.GpuPercent:0} • {_statsService.GpuTempC:0}°C"
            : $"%{_statsService.GpuPercent:0}";
        CardGpuBar.Value = _statsService.GpuPercent;
        CardGpuSourceText.Text = $"Kaynak: {_statsService.GpuSourceInfo}";

        CardRamText.Text = $"%{_statsService.RamPercent:0} ({_statsService.RamUsedGb:0.1} / {_statsService.RamTotalGb:0} GB)";
        CardRamBar.Value = _statsService.RamPercent;

        CardNetText.Text = $"↓ {SystemStatsService.FormatSpeedShort(_statsService.NetDownKbps)}   ↑ {SystemStatsService.FormatSpeedShort(_statsService.NetUpKbps)}";
    }

    private void UpdateConnectionBadge(bool connected, string label)
    {
        if (connected)
        {
            StatusDot.Fill = s_dotConnectedBrush;
            DeviceStatusText.Text = label;
        }
        else
        {
            StatusDot.Fill = s_dotSearchingBrush;
            DeviceStatusText.Text = "Arctis Nova Pro Aranıyor (Simülatör Aktif)";
        }
    }

    private void UpdateMockupOledPreview(OledBitmap frame)
    {
        bool showGrid = _settings.ShowPixelGridInPreview;
        if (_lastRenderedPreviewFrame is not null &&
            showGrid == _lastRenderedGrid &&
            frame.ContentEquals(_lastRenderedPreviewFrame))
        {
            return;
        }

        _lastRenderedPreviewFrame = frame.Clone();
        _lastRenderedGrid = showGrid;

        int outW = OledBitmap.ScreenWidth * PreviewScale;
        int outH = OledBitmap.ScreenHeight * PreviewScale;
        byte[] buf = _previewPixelBuffer;

        for (int oy = 0; oy < OledBitmap.ScreenHeight; oy++)
        {
            for (int ox = 0; ox < OledBitmap.ScreenWidth; ox++)
            {
                bool lit = frame.GetPixel(ox, oy);
                for (int sy = 0; sy < PreviewScale; sy++)
                {
                    for (int sx = 0; sx < PreviewScale; sx++)
                    {
                        bool isGap = showGrid && (sx == PreviewScale - 1 || sy == PreviewScale - 1);
                        int px = ox * PreviewScale + sx;
                        int py = oy * PreviewScale + sy;
                        int idx = (py * outW + px) * 4;

                        if (lit)
                        {
                            if (isGap)
                            {
                                buf[idx] = 148; buf[idx + 1] = 144; buf[idx + 2] = 136; buf[idx + 3] = 255;
                            }
                            else
                            {
                                buf[idx] = 255; buf[idx + 1] = 253; buf[idx + 2] = 248; buf[idx + 3] = 255;
                            }
                        }
                        else
                        {
                            byte dark = isGap ? (byte)4 : (byte)10;
                            buf[idx] = dark; buf[idx + 1] = (byte)(dark + 1); buf[idx + 2] = (byte)(dark + 3); buf[idx + 3] = 255;
                        }
                    }
                }
            }
        }

        _previewBitmap.WritePixels(new Int32Rect(0, 0, outW, outH), buf, outW * 4, 0);
    }

    #endregion

    #region Audio Endpoint Selector & Settings

    private void PopulateAudioEndpointsDropdown()
    {
        bool prevLoading = _isLoadingUi;
        _isLoadingUi = true;

        AudioEndpointCombo.Items.Clear();
        var autoItem = new ComboBoxItem
        {
            Content = "Otomatik Akıllı Seçim (SteelSeries Sonar & Nova Pro Uyumlu)",
            Tag = "Auto"
        };
        AudioEndpointCombo.Items.Add(autoItem);

        var endpoints = _audioAnalyzer.GetAvailableEndpoints();
        if (endpoints.Count > 0)
            _endpointsPopulated = true;

        int selectedIdx = 0;
        for (int i = 0; i < endpoints.Count; i++)
        {
            var ep = endpoints[i];
            var item = new ComboBoxItem
            {
                Content = ep.FriendlyName,
                Tag = ep.Id
            };
            AudioEndpointCombo.Items.Add(item);
            if (string.Equals(ep.Id, _settings.PreferredAudioEndpointId, StringComparison.OrdinalIgnoreCase))
                selectedIdx = i + 1;
        }

        AudioEndpointCombo.SelectedIndex = selectedIdx;
        _isLoadingUi = prevLoading;
    }

    private void OnRefreshAudioEndpointsClick(object sender, RoutedEventArgs e)
    {
        PopulateAudioEndpointsDropdown();
    }

    private void OnAudioEndpointSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi) return;
        if (AudioEndpointCombo.SelectedItem is ComboBoxItem item && item.Tag is string id)
        {
            _settings.PreferredAudioEndpointId = id;
            _audioAnalyzer.PreferredEndpointId = id;
            _settings.Save();
        }
    }

    private void LoadSettingsIntoUi()
    {
        _isLoadingUi = true;

        ModeCardSmart.IsChecked = _settings.DisplayMode == OledDisplayMode.SmartAuto;
        ModeCardVisualizer.IsChecked = _settings.DisplayMode == OledDisplayMode.AudioVisualizer;
        ModeCardMediaOnly.IsChecked = _settings.DisplayMode == OledDisplayMode.MediaOnly;
        ModeCardClock.IsChecked = _settings.DisplayMode == OledDisplayMode.ClockAndCalendar;
        ModeCardHardware.IsChecked = _settings.DisplayMode == OledDisplayMode.HardwareMonitor;
        ModeCardGallery.IsChecked = _settings.DisplayMode == OledDisplayMode.PixelStudioAndGallery;

        SelectComboByTag(SmartFallbackCombo, ((int)_settings.SmartIdleFallback).ToString(), defaultIndex: 0);
        ClockStyleCombo.SelectedIndex = (int)_settings.ClockStyle;
        ShowSecondsCheck.IsChecked = _settings.ClockShowSeconds;
        ShowDateCheck.IsChecked = _settings.ClockShowDate;

        HybridMediaSpectrumCheck.IsChecked = _settings.UseHybridSpectrumInMedia;
        VisualizerStyleCombo.SelectedIndex = (int)_settings.VisualizerStyle;
        VisualizerGainSlider.Value = _settings.VisualizerGain;
        GainValueText.Text = $"{_settings.VisualizerGain:0.0}x";

        ThresholdSlider.Value = _settings.ImageThreshold;
        ThresholdValueText.Text = _settings.ImageThreshold.ToString();
        DitherCheck.IsChecked = _settings.ImageDither;
        InvertCheck.IsChecked = _settings.ImageInvert;
        StretchCheck.IsChecked = _settings.ImageStretch;
        UpdateSelectedFileText();

        HardwareStyleCombo.SelectedIndex = (int)_settings.HardwareStyle;
        EnableGameProfilesCheck.IsChecked = _settings.EnableGameAutoProfiles;

        BrightnessSlider.Value = _settings.Brightness;
        UpdateBrightnessLabel(_settings.Brightness);
        PixelShiftCombo.SelectedIndex = (int)_settings.PixelShift;
        SelectComboByTag(IdleTimeoutCombo, _settings.IdleBlankMinutes.ToString(), defaultIndex: 2);

        BlankOnLockCheck.IsChecked = _settings.BlankOnSessionLock;
        PeriodicRestCheck.IsChecked = _settings.PeriodicRestEnabled;
        LimitBrightCheck.IsChecked = _settings.LimitBrightWhiteBlocks;
        AllowKnobCheck.IsChecked = _settings.AllowKnobNativeOverlay;
        TrayOnCloseCheck.IsChecked = _settings.MinimizeToTrayOnClose;
        PixelGridCheck.IsChecked = _settings.ShowPixelGridInPreview;
        QuitActionCombo.SelectedIndex = (int)_settings.QuitAction;
        AutoStartCheck.IsChecked = AppSettings.IsAutoStartEnabled();

        StudioFpsDelaySlider.Value = Math.Clamp(_studioProject.FrameDelayMs, 40, 600);
        StudioDelayText.Text = $"{_studioProject.FrameDelayMs} ms";

        _isLoadingUi = false;
    }

    private static void SelectComboByTag(ComboBox combo, string tagValue, int defaultIndex)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), tagValue, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = defaultIndex;
    }

    private void SaveUiToSettings()
    {
        if (_isLoadingUi) return;

        if (SmartFallbackCombo.SelectedItem is ComboBoxItem fbItem &&
            int.TryParse(fbItem.Tag?.ToString(), out int fbMode))
        {
            _settings.SmartIdleFallback = (OledDisplayMode)fbMode;
        }

        if (ClockStyleCombo.SelectedIndex >= 0)
            _settings.ClockStyle = (ClockVisualStyle)ClockStyleCombo.SelectedIndex;
        _settings.ClockShowSeconds = ShowSecondsCheck.IsChecked == true;
        _settings.ClockShowDate = ShowDateCheck.IsChecked == true;

        _settings.UseHybridSpectrumInMedia = HybridMediaSpectrumCheck.IsChecked == true;
        if (VisualizerStyleCombo.SelectedIndex >= 0)
            _settings.VisualizerStyle = (VisualizerStyle)VisualizerStyleCombo.SelectedIndex;
        _settings.VisualizerGain = Math.Round(VisualizerGainSlider.Value, 1);

        _settings.ImageThreshold = (int)Math.Round(ThresholdSlider.Value);
        _settings.ImageDither = DitherCheck.IsChecked == true;
        _settings.ImageInvert = InvertCheck.IsChecked == true;
        _settings.ImageStretch = StretchCheck.IsChecked == true;

        if (HardwareStyleCombo.SelectedIndex >= 0)
            _settings.HardwareStyle = (HardwareHudStyle)HardwareStyleCombo.SelectedIndex;
        _settings.EnableGameAutoProfiles = EnableGameProfilesCheck.IsChecked == true;

        if (PixelShiftCombo.SelectedIndex >= 0)
            _settings.PixelShift = (PixelShiftLevel)PixelShiftCombo.SelectedIndex;

        if (IdleTimeoutCombo.SelectedItem is ComboBoxItem idleItem &&
            int.TryParse(idleItem.Tag?.ToString(), out int idleMins))
        {
            _settings.IdleBlankMinutes = idleMins;
        }

        _settings.BlankOnSessionLock = BlankOnLockCheck.IsChecked == true;
        _settings.PeriodicRestEnabled = PeriodicRestCheck.IsChecked == true;
        _settings.LimitBrightWhiteBlocks = LimitBrightCheck.IsChecked == true;
        _settings.AllowKnobNativeOverlay = AllowKnobCheck.IsChecked == true;
        _settings.MinimizeToTrayOnClose = TrayOnCloseCheck.IsChecked == true;
        _settings.ShowPixelGridInPreview = PixelGridCheck.IsChecked == true;
        if (QuitActionCombo.SelectedIndex >= 0)
            _settings.QuitAction = (QuitScreenAction)QuitActionCombo.SelectedIndex;

        _settings.Save();
    }

    private void OnSettingsChanged(object sender, RoutedEventArgs e) => SaveUiToSettings();

    private void OnModeCardChecked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        if (sender is RadioButton rb && int.TryParse(rb.Tag?.ToString(), out int modeVal))
        {
            _composer.IsPixelSweeperActive = false;
            SweeperBtn.Content = "Piksel Süpürücü / Yenileyici Başlat";
            _settings.DisplayMode = (OledDisplayMode)modeVal;
            _isPaused = false;
            PauseResumeButton.Content = "Gönderimi Duraklat";
            _settings.Save();
        }
    }

    private void SwitchDisplayMode(OledDisplayMode mode)
    {
        _composer.IsPixelSweeperActive = false;
        SweeperBtn.Content = "Piksel Süpürücü / Yenileyici Başlat";
        _settings.DisplayMode = mode;
        _isPaused = false;
        PauseResumeButton.Content = "Gönderimi Duraklat";
        LoadSettingsIntoUi();
        _settings.Save();
    }

    private void OnGainSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (GainValueText is not null)
            GainValueText.Text = $"{e.NewValue:0.0}x";
        SaveUiToSettings();
    }

    private void OnTryVisualizerClick(object sender, RoutedEventArgs e) => SwitchDisplayMode(OledDisplayMode.AudioVisualizer);

    private void OnThresholdChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ThresholdValueText is not null)
            ThresholdValueText.Text = ((int)Math.Round(e.NewValue)).ToString();
        SaveUiToSettings();
    }

    private void OnBrightnessChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int level = (int)Math.Round(e.NewValue);
        UpdateBrightnessLabel(level);
        if (_isLoadingUi) return;

        _settings.Brightness = level;
        _settings.Save();
        _queuedBrightness = level;
        _usbWakeEvent.Set();
    }

    private void UpdateBrightnessLabel(int level)
    {
        if (BrightnessValueText is null) return;
        string tag = level <= 3 ? "(OLED Dostu)" : (level <= 6 ? "(Orta)" : "(Yüksek)");
        BrightnessValueText.Text = $"{level} / 10 {tag}";
    }

    private void OnAutoStartChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        AppSettings.SetAutoStart(AutoStartCheck.IsChecked == true);
    }

    private void OnTogglePixelSweeperClick(object sender, RoutedEventArgs e)
    {
        _composer.IsPixelSweeperActive = !_composer.IsPixelSweeperActive;
        _isPaused = false;
        PauseResumeButton.Content = "Gönderimi Duraklat";
        SweeperBtn.Content = _composer.IsPixelSweeperActive
            ? "Piksel Süpürücüyü Durdur"
            : "Piksel Süpürücü / Yenileyici Başlat";
    }

    #endregion

    #region Dynamic Media Priority List UI

    private void RebuildMediaPriorityListUi()
    {
        MediaPriorityListPanel.Children.Clear();

        for (int i = 0; i < _settings.MediaPriorities.Count; i++)
        {
            int idx = i;
            var item = _settings.MediaPriorities[i];

            var rowBorder = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };
            rowBorder.SetResourceReference(Border.BackgroundProperty, "SurfaceSubtleBrush");
            rowBorder.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var rankTxt = new TextBlock
            {
                Text = $"#{idx + 1}",
                FontWeight = FontWeights.Bold,
                Foreground = new Media.SolidColorBrush(Media.Color.FromRgb(255, 110, 64)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(rankTxt, 0);

            var enableChk = new CheckBox
            {
                Content = item.Name,
                IsChecked = item.Enabled,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0)
            };
            enableChk.Checked += (_, _) => { item.Enabled = true; _settings.Save(); };
            enableChk.Unchecked += (_, _) => { item.Enabled = false; _settings.Save(); };
            Grid.SetColumn(enableChk, 1);

            var btnPanel = new StackPanel { Orientation = Orientation.Horizontal };
            var upBtn = new Button
            {
                Content = "▲",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(0, 0, 4, 0),
                IsEnabled = idx > 0
            };
            upBtn.Click += (_, _) => MoveMediaPriority(idx, -1);

            var downBtn = new Button
            {
                Content = "▼",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(9, 3, 9, 3),
                IsEnabled = idx < _settings.MediaPriorities.Count - 1
            };
            downBtn.Click += (_, _) => MoveMediaPriority(idx, 1);

            btnPanel.Children.Add(upBtn);
            btnPanel.Children.Add(downBtn);
            Grid.SetColumn(btnPanel, 2);

            grid.Children.Add(rankTxt);
            grid.Children.Add(enableChk);
            grid.Children.Add(btnPanel);

            rowBorder.Child = grid;
            MediaPriorityListPanel.Children.Add(rowBorder);
        }
    }

    private void MoveMediaPriority(int index, int delta)
    {
        int target = index + delta;
        if (target < 0 || target >= _settings.MediaPriorities.Count) return;

        (_settings.MediaPriorities[index], _settings.MediaPriorities[target]) =
            (_settings.MediaPriorities[target], _settings.MediaPriorities[index]);

        _settings.Save();
        RebuildMediaPriorityListUi();
    }

    #endregion

    #region 128x64 Interactive Pixel Studio & .novaoled Sharing

    private OledBitmap CurrentStudioFrame
    {
        get
        {
            if (_studioProject.Frames.Count == 0)
                _studioProject.Frames.Add(new OledBitmap());
            _studioFrameIndex = Math.Clamp(_studioFrameIndex, 0, _studioProject.Frames.Count - 1);
            return _studioProject.Frames[_studioFrameIndex];
        }
    }

    private OledBitmap GetCurrentStudioPreviewFrame()
    {
        var frame = CurrentStudioFrame.Clone();
        if (_activeStudioTool == "Text" && _hoverX >= 0 && _hoverY >= 0)
        {
            var stamp = RenderCurrentStampBitmap();
            frame.Blit(stamp, _hoverX, _hoverY);
        }
        return frame;
    }

    private OledBitmap RenderCurrentStampBitmap()
    {
        string text = StudioStampTextBox?.Text ?? "";
        float size = 14f;
        if (StudioFontSizeCombo?.SelectedItem is ComboBoxItem item &&
            float.TryParse(item.Tag?.ToString(), out float parsed))
        {
            size = parsed;
        }
        if (size <= 9.5f)
        {
            int w = Math.Max(1, PixelFont5x7.MeasureWidth(text, 1) + 2);
            var pxBmp = new OledBitmap(w, 8);
            PixelFont5x7.DrawText(pxBmp, text, 0, 0, 1);
            return pxBmp;
        }
        return OledBitmap.RenderTextBitmap(text, "Segoe UI", size, Drawing.FontStyle.Bold);
    }

    private void RefreshStudioCanvasUi()
    {
        if (StudioFrameInfoText is null) return;

        _studioFrameIndex = Math.Clamp(_studioFrameIndex, 0, Math.Max(0, _studioProject.Frames.Count - 1));
        StudioFrameInfoText.Text = $"Kare {_studioFrameIndex + 1} / {_studioProject.Frames.Count}";

        var frame = GetCurrentStudioPreviewFrame();
        int outW = OledBitmap.ScreenWidth * StudioScale;
        int outH = OledBitmap.ScreenHeight * StudioScale;
        byte[] buf = _studioPixelBuffer;

        for (int oy = 0; oy < OledBitmap.ScreenHeight; oy++)
        {
            for (int ox = 0; ox < OledBitmap.ScreenWidth; ox++)
            {
                bool lit = frame.GetPixel(ox, oy);
                bool majorGridX = (ox % 16) == 0;
                bool majorGridY = (oy % 16) == 0;

                for (int sy = 0; sy < StudioScale; sy++)
                {
                    for (int sx = 0; sx < StudioScale; sx++)
                    {
                        int px = ox * StudioScale + sx;
                        int py = oy * StudioScale + sy;
                        int idx = (py * outW + px) * 4;

                        bool isCellBorder = sx == StudioScale - 1 || sy == StudioScale - 1;
                        if (lit)
                        {
                            byte v = isCellBorder ? (byte)205 : (byte)255;
                            buf[idx] = v; buf[idx + 1] = v; buf[idx + 2] = v; buf[idx + 3] = 255;
                        }
                        else
                        {
                            if ((sx == 0 && majorGridX) || (sy == 0 && majorGridY))
                            {
                                buf[idx] = 48; buf[idx + 1] = 34; buf[idx + 2] = 24; buf[idx + 3] = 255;
                            }
                            else if (isCellBorder)
                            {
                                buf[idx] = 26; buf[idx + 1] = 19; buf[idx + 2] = 14; buf[idx + 3] = 255;
                            }
                            else
                            {
                                buf[idx] = 13; buf[idx + 1] = 10; buf[idx + 2] = 8; buf[idx + 3] = 255;
                            }
                        }
                    }
                }
            }
        }

        _studioBitmap.WritePixels(new Int32Rect(0, 0, outW, outH), buf, outW * 4, 0);
    }

    private (int X, int Y) MapMouseToOledCoord(MouseEventArgs e)
    {
        var pos = e.GetPosition(StudioCanvasImage);
        double normX = pos.X / Math.Max(1.0, StudioCanvasImage.ActualWidth);
        double normY = pos.Y / Math.Max(1.0, StudioCanvasImage.ActualHeight);
        int ox = Math.Clamp((int)(normX * OledBitmap.ScreenWidth), 0, OledBitmap.ScreenWidth - 1);
        int oy = Math.Clamp((int)(normY * OledBitmap.ScreenHeight), 0, OledBitmap.ScreenHeight - 1);
        return (ox, oy);
    }

    private void OnStudioToolChanged(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string toolName)
        {
            _activeStudioTool = toolName;
            RefreshStudioCanvasUi();
        }
    }

    private void PushStudioUndoSnapshot()
    {
        _studioUndoHistory.Add(CurrentStudioFrame.Clone());
        if (_studioUndoHistory.Count > MaxStudioUndoSteps)
            _studioUndoHistory.RemoveAt(0);
        if (StudioUndoBtn is not null)
            StudioUndoBtn.IsEnabled = _studioUndoHistory.Count > 0;
    }

    private void ClearStudioUndoHistory()
    {
        _studioUndoHistory.Clear();
        if (StudioUndoBtn is not null)
            StudioUndoBtn.IsEnabled = false;
    }

    private void PerformStudioUndo()
    {
        if (_studioUndoHistory.Count == 0) return;
        var prev = _studioUndoHistory[^1];
        _studioUndoHistory.RemoveAt(_studioUndoHistory.Count - 1);
        _studioProject.Frames[_studioFrameIndex] = prev;
        _studioProject.SaveWorkspace();
        if (StudioUndoBtn is not null)
            StudioUndoBtn.IsEnabled = _studioUndoHistory.Count > 0;
        RefreshStudioCanvasUi();
    }

    private void OnStudioUndoClick(object sender, RoutedEventArgs e) => PerformStudioUndo();

    private void OnStudioCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        var (ox, oy) = MapMouseToOledCoord(e);
        _studioDragErase = e.RightButton == MouseButtonState.Pressed;

        if (_activeStudioTool == "Text" && !_studioDragErase)
        {
            PushStudioUndoSnapshot();
            var stamp = RenderCurrentStampBitmap();
            CurrentStudioFrame.Blit(stamp, ox, oy);
            _studioProject.SaveWorkspace();
            RefreshStudioCanvasUi();
            return;
        }

        PushStudioUndoSnapshot();
        _isStudioDragging = true;
        _dragStartX = ox;
        _dragStartY = oy;
        _lastPenX = ox;
        _lastPenY = oy;
        _dragBaseSnapshot = CurrentStudioFrame.Clone();
        StudioCanvasImage.CaptureMouse();

        ApplyStudioStrokePoint(ox, oy);
        RefreshStudioCanvasUi();
    }

    private void OnStudioCanvasMouseMove(object sender, MouseEventArgs e)
    {
        var (ox, oy) = MapMouseToOledCoord(e);
        _hoverX = ox;
        _hoverY = oy;
        StudioCoordText.Text = $"X: {ox}, Y: {oy}";

        if (!_isStudioDragging)
        {
            if (_activeStudioTool == "Text")
                RefreshStudioCanvasUi();
            return;
        }

        ApplyStudioDragMove(ox, oy);
        RefreshStudioCanvasUi();
    }

    private void OnStudioCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isStudioDragging)
        {
            _isStudioDragging = false;
            _dragBaseSnapshot = null;
            StudioCanvasImage.ReleaseMouseCapture();
            _studioProject.SaveWorkspace();
            RefreshStudioCanvasUi();
        }
    }

    private void OnStudioCanvasMouseLeave(object sender, MouseEventArgs e)
    {
        _hoverX = -1;
        _hoverY = -1;
        if (!_isStudioDragging && _activeStudioTool == "Text")
            RefreshStudioCanvasUi();
    }

    private void ApplyStudioStrokePoint(int ox, int oy)
    {
        bool drawOn = !_studioDragErase;
        if (_activeStudioTool == "Eraser" || _studioDragErase)
            CurrentStudioFrame.FillRect(ox - 1, oy - 1, 3, 3, false);
        else if (_activeStudioTool == "Pen2")
            CurrentStudioFrame.FillRect(ox, oy, 2, 2, drawOn);
        else if (_activeStudioTool == "Pen1")
            CurrentStudioFrame.SetPixel(ox, oy, drawOn);
    }

    private void ApplyStudioDragMove(int ox, int oy)
    {
        if (_studioDragErase || _activeStudioTool == "Eraser")
        {
            CurrentStudioFrame.DrawLine(_lastPenX, _lastPenY, ox, oy, on: false, thickness: 3);
            _lastPenX = ox;
            _lastPenY = oy;
            return;
        }

        switch (_activeStudioTool)
        {
            case "Pen1":
                CurrentStudioFrame.DrawLine(_lastPenX, _lastPenY, ox, oy, on: true, thickness: 1);
                _lastPenX = ox; _lastPenY = oy;
                break;

            case "Pen2":
                CurrentStudioFrame.DrawLine(_lastPenX, _lastPenY, ox, oy, on: true, thickness: 2);
                _lastPenX = ox; _lastPenY = oy;
                break;

            case "Line":
                if (_dragBaseSnapshot is not null)
                {
                    RestoreFromDragSnapshot();
                    CurrentStudioFrame.DrawLine(_dragStartX, _dragStartY, ox, oy, on: true, thickness: 1);
                }
                break;

            case "Rect":
            case "FillRect":
                if (_dragBaseSnapshot is not null)
                {
                    RestoreFromDragSnapshot();
                    int rx = Math.Min(_dragStartX, ox);
                    int ry = Math.Min(_dragStartY, oy);
                    int rw = Math.Abs(ox - _dragStartX) + 1;
                    int rh = Math.Abs(oy - _dragStartY) + 1;
                    if (_activeStudioTool == "FillRect")
                        CurrentStudioFrame.FillRect(rx, ry, rw, rh, true);
                    else
                        CurrentStudioFrame.DrawRect(rx, ry, rw, rh, true);
                }
                break;

            case "Circle":
                if (_dragBaseSnapshot is not null)
                {
                    RestoreFromDragSnapshot();
                    int r = (int)Math.Round(Math.Sqrt(Math.Pow(ox - _dragStartX, 2) + Math.Pow(oy - _dragStartY, 2)));
                    CurrentStudioFrame.DrawCircle(_dragStartX, _dragStartY, r, filled: false, on: true);
                }
                break;
        }
    }

    private void RestoreFromDragSnapshot()
    {
        if (_dragBaseSnapshot is null) return;
        CurrentStudioFrame.Clear(false);
        CurrentStudioFrame.Blit(_dragBaseSnapshot, 0, 0, opaque: true);
    }

    private void OnStudioClearClick(object sender, RoutedEventArgs e)
    {
        PushStudioUndoSnapshot();
        CurrentStudioFrame.Clear(false);
        _studioProject.SaveWorkspace();
        RefreshStudioCanvasUi();
    }

    private void OnStudioInvertClick(object sender, RoutedEventArgs e)
    {
        PushStudioUndoSnapshot();
        CurrentStudioFrame.Invert();
        _studioProject.SaveWorkspace();
        RefreshStudioCanvasUi();
    }

    private void OnStudioMirrorClick(object sender, RoutedEventArgs e)
    {
        PushStudioUndoSnapshot();
        CurrentStudioFrame.MirrorHorizontal();
        _studioProject.SaveWorkspace();
        RefreshStudioCanvasUi();
    }

    private void NudgeCurrentStudioFrame(int dx, int dy)
    {
        PushStudioUndoSnapshot();
        _studioProject.Frames[_studioFrameIndex] = CurrentStudioFrame.Shifted(dx, dy);
        _studioProject.SaveWorkspace();
        RefreshStudioCanvasUi();
    }

    private void OnStudioShiftLeftClick(object sender, RoutedEventArgs e) => NudgeCurrentStudioFrame(-1, 0);
    private void OnStudioShiftRightClick(object sender, RoutedEventArgs e) => NudgeCurrentStudioFrame(1, 0);
    private void OnStudioShiftUpClick(object sender, RoutedEventArgs e) => NudgeCurrentStudioFrame(0, -1);
    private void OnStudioShiftDownClick(object sender, RoutedEventArgs e) => NudgeCurrentStudioFrame(0, 1);

    private void OnStudioPrevFrameClick(object sender, RoutedEventArgs e)
    {
        if (_studioProject.Frames.Count <= 1) return;
        ClearStudioUndoHistory();
        _studioFrameIndex = (_studioFrameIndex - 1 + _studioProject.Frames.Count) % _studioProject.Frames.Count;
        RefreshStudioCanvasUi();
    }

    private void OnStudioNextFrameClick(object sender, RoutedEventArgs e)
    {
        if (_studioProject.Frames.Count <= 1) return;
        ClearStudioUndoHistory();
        _studioFrameIndex = (_studioFrameIndex + 1) % _studioProject.Frames.Count;
        RefreshStudioCanvasUi();
    }

    private void OnStudioAddFrameClick(object sender, RoutedEventArgs e)
    {
        ClearStudioUndoHistory();
        _studioProject.Frames.Insert(_studioFrameIndex + 1, new OledBitmap());
        _studioFrameIndex++;
        _studioProject.SaveWorkspace();
        RefreshStudioCanvasUi();
    }

    private void OnStudioDuplicateFrameClick(object sender, RoutedEventArgs e)
    {
        ClearStudioUndoHistory();
        _studioProject.Frames.Insert(_studioFrameIndex + 1, CurrentStudioFrame.Clone());
        _studioFrameIndex++;
        _studioProject.SaveWorkspace();
        RefreshStudioCanvasUi();
    }

    private void OnStudioDeleteFrameClick(object sender, RoutedEventArgs e)
    {
        ClearStudioUndoHistory();
        if (_studioProject.Frames.Count <= 1)
            CurrentStudioFrame.Clear(false);
        else
        {
            _studioProject.Frames.RemoveAt(_studioFrameIndex);
            _studioFrameIndex = Math.Clamp(_studioFrameIndex, 0, _studioProject.Frames.Count - 1);
        }
        _studioProject.SaveWorkspace();
        RefreshStudioCanvasUi();
    }

    private void OnStudioDelayChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int ms = (int)Math.Round(e.NewValue);
        if (StudioDelayText is not null)
            StudioDelayText.Text = $"{ms} ms";
        if (_isLoadingUi || _studioProject is null) return;
        _studioProject.FrameDelayMs = ms;
        _studioProject.SaveWorkspace();
    }

    private void OnExportNovaOledClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Piksel Tasarımını / Animasyonunu .novaoled Olarak Kaydet",
            Filter = "Nova OLED Tasarım Paketi (*.novaoled)|*.novaoled",
            FileName = "tasarimim.novaoled"
        };

        if (dlg.ShowDialog(this) == true)
        {
            _studioProject.Title = Path.GetFileNameWithoutExtension(dlg.FileName);
            _studioProject.SaveToFile(dlg.FileName);
            _studioProject.SaveWorkspace();
        }
    }

    private void OnImportNovaOledClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Topluluk .novaoled Tasarım Dosyası Aç",
            Filter = "Nova OLED Tasarım Paketi (*.novaoled)|*.novaoled|Tüm Dosyalar (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            try
            {
                _studioProject = NovaOledProject.LoadFromFile(dlg.FileName);
                _composer.StudioProject = _studioProject;
                _studioFrameIndex = 0;
                ClearStudioUndoHistory();
                _studioProject.SaveWorkspace();

                _isLoadingUi = true;
                StudioFpsDelaySlider.Value = Math.Clamp(_studioProject.FrameDelayMs, 40, 600);
                StudioDelayText.Text = $"{_studioProject.FrameDelayMs} ms";
                _isLoadingUi = false;

                RefreshStudioCanvasUi();
                OnActivateStudioProjectClick(this, new RoutedEventArgs());
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Dosya açılamadı: {ex.Message}", "Nova OLED Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void OnActivateStudioProjectClick(object sender, RoutedEventArgs e)
    {
        _studioProject.SaveWorkspace();
        _composer.IsPixelSweeperActive = false;
        SweeperBtn.Content = "Piksel Süpürücü / Yenileyici Başlat";
        _settings.ActiveGalleryKind = GallerySourceKind.PixelStudioProject;
        _settings.DisplayMode = OledDisplayMode.PixelStudioAndGallery;
        StudioLiveOledCheck.IsChecked = false;
        _isPaused = false;
        PauseResumeButton.Content = "Gönderimi Duraklat";
        LoadSettingsIntoUi();
        _settings.Save();
    }

    #endregion

    #region Gallery Presets & GIF / Image Loader

    private void OnGalleryPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string presetId)
            ActivateBuiltInGalleryPreset(presetId);
    }

    private void ActivateBuiltInGalleryPreset(string presetId)
    {
        _composer.IsPixelSweeperActive = false;
        SweeperBtn.Content = "Piksel Süpürücü / Yenileyici Başlat";
        _settings.BuiltInPreset = presetId;
        _settings.ActiveGalleryKind = GallerySourceKind.BuiltInPreset;
        _settings.DisplayMode = OledDisplayMode.PixelStudioAndGallery;
        _isPaused = false;
        PauseResumeButton.Content = "Gönderimi Duraklat";
        LoadSettingsIntoUi();
        _settings.Save();
    }

    private void OnPickImageClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "OLED Ekran İçin Resim veya Hareketli GIF Seçin",
            Filter = "Görsel ve GIF Dosyaları (*.gif;*.png;*.jpg;*.jpeg;*.bmp)|*.gif;*.png;*.jpg;*.jpeg;*.bmp|Tüm Dosyalar (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            _composer.IsPixelSweeperActive = false;
            SweeperBtn.Content = "Piksel Süpürücü / Yenileyici Başlat";
            _settings.CustomMediaPath = dlg.FileName;
            _settings.ActiveGalleryKind = GallerySourceKind.ExternalImageOrGif;
            _settings.DisplayMode = OledDisplayMode.PixelStudioAndGallery;
            _isPaused = false;
            PauseResumeButton.Content = "Gönderimi Duraklat";
            LoadSettingsIntoUi();
            _settings.Save();
        }
    }

    private void OnSendImageToStudioClick(object sender, RoutedEventArgs e)
    {
        var frame = _composer.AnimationLoader.GetCurrentFrame(
            _settings.CustomMediaPath,
            _settings.ImageThreshold,
            _settings.ImageDither,
            _settings.ImageInvert,
            _settings.ImageStretch);

        if (frame is null)
        {
            MessageBox.Show(this, "Önce bilgisayardan bir resim veya GIF seçin.", "Nova OLED Studio", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        PushStudioUndoSnapshot();
        _studioProject.Frames[_studioFrameIndex] = frame.Clone();
        _studioProject.SaveWorkspace();
        NavTab2.IsChecked = true;
        RefreshStudioCanvasUi();
    }

    private void UpdateSelectedFileText()
    {
        if (SelectedFileText is null) return;
        if (!string.IsNullOrWhiteSpace(_settings.CustomMediaPath) && File.Exists(_settings.CustomMediaPath))
            SelectedFileText.Text = $"Aktif Dosya: {_settings.CustomMediaPath}";
        else
            SelectedFileText.Text = "Henüz dışarıdan bir GIF veya görsel seçilmedi.";
    }

    #endregion

    #region Hardware Mode & Game Auto-Profiles

    private void OnActivateHardwareModeClick(object sender, RoutedEventArgs e) =>
        SwitchDisplayMode(OledDisplayMode.HardwareMonitor);

    private void RebuildGameRulesListUi()
    {
        GameRulesListPanel.Children.Clear();

        for (int i = 0; i < _settings.GameProfiles.Count; i++)
        {
            int idx = i;
            var rule = _settings.GameProfiles[i];

            var row = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };
            row.SetResourceReference(Border.BackgroundProperty, "SurfaceSubtleBrush");
            row.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            string actionName = rule.Action switch
            {
                GameProfileAction.HardwareMonitor => "Dev Donanım Monitörü",
                GameProfileAction.AudioVisualizer => "Ses Visualizer",
                GameProfileAction.BlankScreen => "Ekranı Karart",
                _ => "Sadece Saat"
            };

            var chk = new CheckBox
            {
                Content = $"{rule.DisplayLabel}  ({rule.ProcessName}.exe)   →   {actionName}",
                IsChecked = rule.Enabled,
                Margin = new Thickness(0)
            };
            chk.Checked += (_, _) => { rule.Enabled = true; _settings.Save(); };
            chk.Unchecked += (_, _) => { rule.Enabled = false; _settings.Save(); };
            Grid.SetColumn(chk, 0);

            var delBtn = new Button
            {
                Content = "Sil",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(10, 3, 10, 3)
            };
            delBtn.Click += (_, _) =>
            {
                _settings.GameProfiles.RemoveAt(idx);
                _settings.Save();
                RebuildGameRulesListUi();
            };
            Grid.SetColumn(delBtn, 1);

            grid.Children.Add(chk);
            grid.Children.Add(delBtn);
            row.Child = grid;
            GameRulesListPanel.Children.Add(row);
        }
    }

    private void OnAddGameRuleClick(object sender, RoutedEventArgs e)
    {
        string proc = (NewRuleProcBox.Text ?? "").Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(proc)) return;

        string label = string.IsNullOrWhiteSpace(NewRuleLabelBox.Text) ? proc : NewRuleLabelBox.Text.Trim();
        var action = (GameProfileAction)Math.Max(0, NewRuleActionCombo.SelectedIndex);

        _settings.GameProfiles.Add(new GameAutoProfileRule
        {
            ProcessName = proc,
            DisplayLabel = label,
            Action = action,
            Enabled = true
        });

        _settings.Save();
        RebuildGameRulesListUi();
    }

    private void OnPickRunningAppClick(object sender, RoutedEventArgs e)
    {
        var apps = GameProfileWatcher.GetRunningDesktopApps();
        if (apps.Count == 0) return;

        var menu = new ContextMenu();
        foreach (var (procName, winTitle) in apps)
        {
            string shortTitle = winTitle.Length > 36 ? winTitle[..36] + "..." : winTitle;
            var mi = new MenuItem { Header = $"{procName}.exe — {shortTitle}" };
            mi.Click += (_, _) =>
            {
                NewRuleProcBox.Text = procName;
                NewRuleLabelBox.Text = procName;
            };
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    #endregion

    #region Quick Actions & Clean Exit

    private void OnPauseResumeClick(object sender, RoutedEventArgs e)
    {
        _isPaused = !_isPaused;
        PauseResumeButton.Content = _isPaused ? "Gönderime Devam Et" : "Gönderimi Duraklat";
    }

    private void OnBlankNowClick(object sender, RoutedEventArgs e)
    {
        _composer.IsPixelSweeperActive = false;
        SweeperBtn.Content = "Piksel Süpürücü / Yenileyici Başlat";
        _isPaused = true;
        PauseResumeButton.Content = "Gönderime Devam Et";
        _queuedSpecialCmd = 1;
        _usbWakeEvent.Set();
        UpdateMockupOledPreview(new OledBitmap());
        ActiveContentText.Text = "Ekran Tamamen Karartıldı (%0 Aktif Piksel)";
    }

    private void OnReturnStockUiClick(object sender, RoutedEventArgs e)
    {
        _composer.IsPixelSweeperActive = false;
        SweeperBtn.Content = "Piksel Süpürücü / Yenileyici Başlat";
        _isPaused = true;
        PauseResumeButton.Content = "Gönderime Devam Et";
        _queuedSpecialCmd = 2;
        _usbWakeEvent.Set();
        ActiveContentText.Text = "Orijinal SteelSeries GameDAC Menüsüne Dönüldü";
    }

    private void ShowTrayMinimizedHintOnce()
    {
        if (_shownTrayBalloonOnce || _trayIcon is null) return;
        _shownTrayBalloonOnce = true;
        try
        {
            _trayIcon.ShowBalloonTip(
                2500,
                "Nova OLED Arka Planda Çalışıyor",
                "OLED ekranınız güncellenmeye devam ediyor. Tamamen kapatmak için sağ alttaki simgeye sağ tıklayın.",
                WinForms.ToolTipIcon.Info);
        }
        catch { }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_isExplicitExit && _settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            ShowTrayMinimizedHintOnce();
            return;
        }

        PerformCleanupBeforeExit();
        base.OnClosing(e);
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => System.Windows.Application.Current?.Shutdown());
    }

    private void ExitApplicationCleanly()
    {
        _isExplicitExit = true;
        PerformCleanupBeforeExit();
        System.Windows.Application.Current?.Shutdown();
    }

    private void PerformCleanupBeforeExit()
    {
        if (_cleanupDone) return;
        _cleanupDone = true;

        _renderTimer.Stop();
        _usbWorkerStop = true;
        _usbWakeEvent.Set();
        try { _usbWorkerThread?.Join(500); } catch { }

        _studioProject.SaveWorkspace();
        _settings.Save();

        try
        {
            if (_settings.QuitAction == QuitScreenAction.BlankScreen)
                _hidDriver.BlankScreen();
            else
                _hidDriver.ReturnToStockUi();
        }
        catch { }

        if (_trayIcon is not null)
        {
            try
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            catch { }
            _trayIcon = null;
        }

        _usbWakeEvent.Dispose();
        _audioAnalyzer.Dispose();
        _statsService.Dispose();
        _burnInGuard.Dispose();
        _hidDriver.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    #endregion
}

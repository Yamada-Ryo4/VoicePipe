using System.ComponentModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Hardcodet.Wpf.TaskbarNotification;
using Serilog.Events;
using VoicePipe.Services;
using VoicePipe.Sinks;

namespace VoicePipe.UI;

public partial class MainWindow : Window
{
    private enum ActiveTab { Mixer, Settings, Logs }
    private ActiveTab _activeTab = ActiveTab.Mixer;
    private string _activeSettingsTab = "General";
    private int _inlineLogLines;
    private const int MaxInlineLogLines = 2000;
    private bool _isDark = true;
    private bool _sidebarCollapsed;
    private int _sidebarEpoch;
    private string _currentLang = "zh-CN";

    private ResourceDictionary? _iconsDict;
    private ResourceDictionary? _themeDict;
    private ResourceDictionary? _langDict;      // active language, merged ON TOP (wins lookup)
    private ResourceDictionary? _langBaseDict;  // en-US fallback BASE, kept beneath the active language

    private const string FallbackLang = "en-US";

    // ── 全局热键 + 自启服务 ──
    private readonly HotkeyManager _hotkeys = new();
    private readonly AutoStartService _autoStart = new();
    private bool _realExit; // 托盘"退出"或 MinimizeToTray=false 时为 true，允许真正关闭
    private bool _cleanupStarted;
    private bool _repairingVbCable;

    public MainWindow()
    {
        InitializeComponent();
        Background = new SolidColorBrush(Color.FromRgb(0x17, 0x19, 0x1D));

        var settings = Core.AppSettings.Current;
        _isDark = settings.IsDarkTheme;
        SetLanguage(settings.Language);
        UpdateThemeIndicator();

        foreach (ComboBoxItem item in LangSelector.Items)
        {
            if (item.Tag?.ToString() == settings.Language)
            {
                LangSelector.SelectedItem = item;
                break;
            }
        }

        Activated   += (_, _) => (DataContext as ViewModels.MainViewModel)?.SetWindowFocused(true);
        Deactivated += (_, _) => (DataContext as ViewModels.MainViewModel)?.SetWindowFocused(false);

        // ★ 拦截未展开 ComboBox 上的鼠标滚轮事件，防止滚动页面时误切下拉项并透传至外层 ScrollViewer。
        AddHandler(UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(OnWindowPreviewMouseWheel), handledEventsToo: false);

        if (DataContext is ViewModels.MainViewModel vm)
        {
            vm.PropertyChanged += OnViewModelPropertyChanged;
            vm.OnLanguageChanged();
        }

        InitInlineLogs();
        AecDetailsToggle.Checked += AecDetailsToggle_Checked;
        Loaded += OnWindowLoaded;
        SourceInitialized += OnSourceInitialized;
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        // 首次布局：所有分段滑块与折叠面板直接就位（不从 0 长出），尺寸变化时同步重算
        if (DataContext is ViewModels.MainViewModel vm)
        {
            MotionHelper.AnimateCollapsible(MonitorCollapseHost, MonitorChevron, vm.MonitorExpanded, animate: false);
            MotionHelper.AnimateCollapsible(NoiseGateCollapseHost, NoiseGateChevron, vm.NoiseGateExpanded, animate: false);
            MotionHelper.AnimateCollapsible(ProxyAddressHost, null, vm.HasProxy, animate: false);
        }
        UpdateVizSegment(animate: false);
        UpdateSettingsTabVisual(animate: false);
        UpdateProxySegment(animate: false);

        VizSegmentTrack.SizeChanged += (_, args) =>
        {
            if (Math.Abs(args.NewSize.Width - args.PreviousSize.Width) > 0.5)
                UpdateVizSegment(animate: false);
        };
        SettingsTabTrack.SizeChanged += (_, args) =>
        {
            if (Math.Abs(args.NewSize.Width - args.PreviousSize.Width) > 0.5)
                UpdateSettingsTabVisual(animate: false);
        };
        ProxySegmentTrack.SizeChanged += (_, args) =>
        {
            if (Math.Abs(args.NewSize.Width - args.PreviousSize.Width) > 0.5)
                UpdateProxySegment(animate: false);
        };
        ProxySegmentTrack.IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is true)
                Dispatcher.InvokeAsync(() =>
                {
                    if (DataContext is ViewModels.MainViewModel m)
                        MotionHelper.AnimateCollapsible(ProxyAddressHost, null, m.HasProxy, animate: false);
                    UpdateProxySegment(animate: false);
                }, System.Windows.Threading.DispatcherPriority.Loaded);
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (DataContext is not ViewModels.MainViewModel vm) return;
        switch (e.PropertyName)
        {
            case nameof(ViewModels.MainViewModel.ShowSpectrum):
                Dispatcher.InvokeAsync(() => UpdateVizSegment(animate: true));
                break;
            case nameof(ViewModels.MainViewModel.MonitorExpanded):
                Dispatcher.InvokeAsync(() =>
                    MotionHelper.AnimateCollapsible(MonitorCollapseHost, MonitorChevron, vm.MonitorExpanded, animate: true));
                break;
            case nameof(ViewModels.MainViewModel.NoiseGateExpanded):
                Dispatcher.InvokeAsync(() =>
                    MotionHelper.AnimateCollapsible(NoiseGateCollapseHost, NoiseGateChevron, vm.NoiseGateExpanded, animate: true));
                break;
            case nameof(ViewModels.MainViewModel.ProxyMode):
                Dispatcher.InvokeAsync(() =>
                {
                    UpdateProxySegment(animate: true);
                    MotionHelper.AnimateCollapsible(ProxyAddressHost, null, vm.HasProxy, animate: true);
                });
                break;
        }
    }

    internal static void OnWindowPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.OriginalSource is not DependencyObject source)
            return;

        var combo = FindVisualAncestor<ComboBox>(source);
        if (combo == null || combo.IsDropDownOpen)
            return;

        e.Handled = true;
        var parent = FindVisualAncestor<UIElement>(GetSafeParent(combo));
        if (parent != null)
        {
            var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
                Source = combo
            };
            parent.RaiseEvent(forwarded);
        }
    }

    private static DependencyObject? GetSafeParent(DependencyObject? current)
    {
        if (current == null) return null;
        return current is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current)
            : LogicalTreeHelper.GetParent(current);
    }

    private static T? FindVisualAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T match)
                return match;
            current = GetSafeParent(current);
        }
        return null;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var settings = Core.AppSettings.Current;
        DwmHelper.ApplyTitleBarTheme(this, _isDark);

        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
                TrayIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "托盘图标加载失败，使用默认");
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        _hotkeys.Initialize(hwnd);
        _hotkeys.HotkeyPressed += OnHotkeyPressed;
        bool muteOk     = _hotkeys.Register(HotkeyManager.Action.ToggleMute, settings.MuteHotkey);
        bool pipelineOk = _hotkeys.Register(HotkeyManager.Action.TogglePipeline, settings.PipelineHotkey);

        if (DataContext is ViewModels.MainViewModel vm)
        {
            vm.InitSettings(_hotkeys, _autoStart);
            vm.MuteHotkeyConflict     = settings.MuteHotkey.IsSet     && !muteOk;
            vm.PipelineHotkeyConflict = settings.PipelineHotkey.IsSet && !pipelineOk;
            if (vm.MuteHotkeyConflict || vm.PipelineHotkeyConflict)
                Serilog.Log.Warning("启动时热键冲突: Mute={MuteConflict} Pipeline={PipelineConflict}",
                    vm.MuteHotkeyConflict, vm.PipelineHotkeyConflict);
        }

        try { settings.AutoStartBoot = _autoStart.IsEnabled(); } catch { }

        bool isBootLaunch = Environment.GetCommandLineArgs().Contains("--boot", StringComparer.OrdinalIgnoreCase);
        if (isBootLaunch && settings.StartMinimized && settings.MinimizeToTray)
        {
            Serilog.Log.Information("开机静默到托盘：隐藏主窗口（--boot 启动）");
            Hide();
        }
    }

    private void OnHotkeyPressed(object? sender, HotkeyManager.Action action)
    {
        if (DataContext is not ViewModels.MainViewModel vm) return;
        Serilog.Log.Information("全局热键触发: {Action}", action);
        switch (action)
        {
            case HotkeyManager.Action.ToggleMute:
                vm.ToggleMicMute();
                ShowTrayTip(vm.IsMicMuted
                    ? (Application.Current.TryFindResource("StrTipMicMuted") as string ?? "Microphone muted")
                    : (Application.Current.TryFindResource("StrTipMicUnmuted") as string ?? "Microphone unmuted"));
                break;
            case HotkeyManager.Action.TogglePipeline:
                _ = TogglePipelineAndNotifyAsync(vm);
                break;
        }
    }

    private async Task TogglePipelineAndNotifyAsync(ViewModels.MainViewModel vm)
    {
        try
        {
            bool wasRunning = vm.IsRunning;
            bool nowRunning = await vm.TogglePipelineAsync();
            if (nowRunning == wasRunning) return;
            ShowTrayTip(nowRunning
                ? (Application.Current?.TryFindResource("StrTipPipelineOn") as string ?? "Mixing started")
                : (Application.Current?.TryFindResource("StrTipPipelineOff") as string ?? "Mixing stopped"));
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "全局热键切换管线异常");
        }
    }

    private void ShowTrayTip(string message)
    {
        try { TrayIcon?.ShowBalloonTip("VoicePipe", message, Hardcodet.Wpf.TaskbarNotification.BalloonIcon.None); }
        catch { }
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_realExit && !App.IsShutdownRequested && Core.AppSettings.Current.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            Serilog.Log.Information("窗口关闭->最小化到托盘（管线继续运行）");
            return;
        }

        BeginExitCleanup();
    }

    private void BeginExitCleanup()
    {
        if (_cleanupStarted) return;
        _cleanupStarted = true;
        Serilog.Log.Information("应用退出，开始清理");
        try { _hotkeys.HotkeyPressed -= OnHotkeyPressed; _hotkeys.Dispose(); } catch { }
        if (DataContext is ViewModels.MainViewModel vm)
        {
            vm.PropertyChanged -= OnViewModelPropertyChanged;
            try { vm.Cleanup(); } catch { }
        }
        InMemoryLogSink.OnLogEmitted -= OnInlineLogEmitted;
        try { TrayIcon?.Dispose(); } catch { }

        if (!App.IsShutdownRequested)
            App.RequestShutdown();
    }

    private void Window_ManipulationBoundaryFeedback(object sender, System.Windows.Input.ManipulationBoundaryFeedbackEventArgs e)
    {
        e.Handled = true;
    }

    // ── 系统托盘 ──
    private void Tray_Restore(object sender, RoutedEventArgs e)
    {
        Serilog.Log.Information("托盘：还原窗口");
        Show();
        WindowState = WindowState.Normal;
        Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Render, () => { });
        Activate();
    }

    private void Tray_Exit(object sender, RoutedEventArgs e)
    {
        Serilog.Log.Information("托盘：退出");
        _realExit = true;
        Close();
    }

    // ── 侧栏导航与过阻尼收放（收起先淡出文字防挤压，再阻尼缩宽）──
    private void NavMixer_Click(object sender, RoutedEventArgs e) => SwitchTab(ActiveTab.Mixer);
    private void NavSettings_Click(object sender, RoutedEventArgs e) => SwitchTab(ActiveTab.Settings);
    private void NavLogs_Click(object sender, RoutedEventArgs e) => SwitchTab(ActiveTab.Logs);

    private void SidebarCable_Click(object sender, RoutedEventArgs e)
    {
        SwitchTab(ActiveTab.Settings);
        SelectSettingsTab("Troubleshoot", animate: true);
    }

    private void SwitchTab(ActiveTab target)
    {
        if (_activeTab == target) return;
        int prevOrder = (int)_activeTab;
        _activeTab = target;
        if (DataContext is ViewModels.MainViewModel vm)
            vm.ShowSettings = target == ActiveTab.Settings;

        UpdateNavHighlight(target);
        AnimateTabSwitch(target, forward: (int)target > prevOrder);

        if (target == ActiveTab.Settings)
        {
            Dispatcher.InvokeAsync(() =>
            {
                UpdateSettingsTabVisual(animate: false);
                UpdateProxySegment(animate: false);
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }
        else if (target == ActiveTab.Logs && CbInlineAutoScroll.IsChecked == true)
        {
            InlineLogBox.CaretIndex = InlineLogBox.Text.Length;
            InlineLogBox.ScrollToEnd();
        }
    }

    private void UpdateNavHighlight(ActiveTab active)
    {
        var tabs = new (ActiveTab Tab, Button Btn)[]
        {
            (ActiveTab.Mixer, NavMixerBtn),
            (ActiveTab.Settings, NavSettingsBtn),
            (ActiveTab.Logs, NavLogsBtn)
        };
        foreach (var (tab, btn) in tabs)
        {
            bool isActive = tab == active;
            btn.SetResourceReference(BackgroundProperty, isActive ? "BgSecondaryBrush" : "Transparent");
            btn.SetResourceReference(ForegroundProperty, isActive ? "TextPrimaryBrush" : "TextSecBrush");
        }
    }

    private void ToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        int epoch = ++_sidebarEpoch;
        var labels = new UIElement[]
        {
            SidebarBrandTitle, SidebarBrandVersion,
            NavMixerLabel, NavSettingsLabel, NavLogsLabel,
            SidebarCableText, ThemeLabel
        };

        double targetW = _sidebarCollapsed ? 64 : 200;

        if (!MotionHelper.AnimationsEnabled)
        {
            SidebarHost.BeginAnimation(WidthProperty, null);
            SidebarHost.Width = targetW;
            var vis = _sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
            foreach (var el in labels)
            {
                el.BeginAnimation(OpacityProperty, null);
                el.Opacity = _sidebarCollapsed ? 0 : 1;
                el.Visibility = vis;
            }
            ApplySidebarLayout(_sidebarCollapsed);
            return;
        }

        if (_sidebarCollapsed)
        {
            // 先 60ms 淡出文字，在 BeginAnimation 之前绑定 Completed（WPF BeginAnimation 会克隆动画对象），
            // 文字刚隐去即刻切为垂直堆叠居中布局，再阻尼收窄至 64px
            for (int i = 0; i < labels.Length; i++)
            {
                var fade = new DoubleAnimation(0, new Duration(TimeSpan.FromMilliseconds(60)))
                {
                    EasingFunction = MotionHelper.CreateExitEase()
                };
                if (i == labels.Length - 1)
                {
                    fade.Completed += (_, _) =>
                    {
                        if (_sidebarEpoch != epoch || !_sidebarCollapsed) return;
                        foreach (var el in labels) el.Visibility = Visibility.Collapsed;
                        ApplySidebarLayout(collapsed: true);
                    };
                }
                labels[i].BeginAnimation(OpacityProperty, fade);
            }
            var wAnim = new DoubleAnimation(targetW, new Duration(TimeSpan.FromMilliseconds(220)))
            {
                BeginTime = TimeSpan.FromMilliseconds(40),
                EasingFunction = MotionHelper.CreateSnapEase()
            };
            SidebarHost.BeginAnimation(WidthProperty, wAnim);
        }
        else
        {
            ApplySidebarLayout(collapsed: false);
            foreach (var el in labels)
            {
                el.BeginAnimation(OpacityProperty, null);
                el.Visibility = Visibility.Visible;
                el.Opacity = 0;
            }
            var wAnim = new DoubleAnimation(targetW, new Duration(TimeSpan.FromMilliseconds(260)))
            {
                EasingFunction = MotionHelper.CreateSnapEase()
            };
            SidebarHost.BeginAnimation(WidthProperty, wAnim);

            foreach (var el in labels)
            {
                var fade = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(140)))
                {
                    BeginTime = TimeSpan.FromMilliseconds(70),
                    EasingFunction = MotionHelper.CreateSnapEase()
                };
                el.BeginAnimation(OpacityProperty, fade);
            }
        }
    }

    private void ApplySidebarLayout(bool collapsed)
    {
        var navAlign = collapsed ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        var navPad = collapsed ? new Thickness(0) : new Thickness(12, 0, 12, 0);

        SidebarBrandHeader.Margin = collapsed ? new Thickness(0, 0, 0, 24) : new Thickness(4, 0, 4, 24);
        SidebarLogoBox.HorizontalAlignment = collapsed ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        Grid.SetColumnSpan(SidebarLogoBox, collapsed ? 3 : 1);

        foreach (var btn in new[] { NavMixerBtn, NavSettingsBtn, NavLogsBtn, SidebarCableBtn, ThemeToggleBtn })
        {
            btn.HorizontalContentAlignment = navAlign;
            btn.Padding = navPad;
        }

        if (collapsed)
        {
            // 收起态：主题切换与展开按钮上下堆叠，各占满 40×32 居中点击区，零挤压、零重叠
            Grid.SetRow(ThemeToggleBtn, 0);
            Grid.SetColumn(ThemeToggleBtn, 0);
            Grid.SetColumnSpan(ThemeToggleBtn, 2);

            Grid.SetRow(SidebarCollapseBtn, 1);
            Grid.SetColumn(SidebarCollapseBtn, 0);
            Grid.SetColumnSpan(SidebarCollapseBtn, 2);
            SidebarCollapseBtn.Width = double.NaN;
            SidebarCollapseBtn.Margin = new Thickness(0, 4, 0, 0);
        }
        else
        {
            Grid.SetRow(ThemeToggleBtn, 0);
            Grid.SetColumn(ThemeToggleBtn, 0);
            Grid.SetColumnSpan(ThemeToggleBtn, 1);

            Grid.SetRow(SidebarCollapseBtn, 0);
            Grid.SetColumn(SidebarCollapseBtn, 1);
            Grid.SetColumnSpan(SidebarCollapseBtn, 1);
            SidebarCollapseBtn.Width = 32;
            SidebarCollapseBtn.Margin = new Thickness(4, 0, 0, 0);
        }
    }

    // ── 分段指示块（波形/频谱、设置分组 Tab、代理模式；保持统一字重杜绝宽度抖动取消动画）──
    private void UpdateVizSegment(bool animate)
    {
        bool spectrum = (DataContext as ViewModels.MainViewModel)?.ShowSpectrum == true;
        Button activeBtn = spectrum ? BtnVizSpectrum : BtnVizWave;
        Button inactiveBtn = spectrum ? BtnVizWave : BtnVizSpectrum;

        activeBtn.SetResourceReference(ForegroundProperty, "PrimaryFgBrush");
        inactiveBtn.SetResourceReference(ForegroundProperty, "TextSecBrush");

        MotionHelper.MoveSegmentIndicator(VizSegmentPill, activeBtn, VizSegmentTrack, animate);
    }

    private void SettingsTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button clicked || clicked.Tag is not string tab) return;
        SelectSettingsTab(tab, animate: true);
    }

    private void SelectSettingsTab(string tab, bool animate)
    {
        _activeSettingsTab = tab;
        SettingsTabGeneral.Visibility      = tab == "General"      ? Visibility.Visible : Visibility.Collapsed;
        SettingsTabTroubleshoot.Visibility = tab == "Troubleshoot" ? Visibility.Visible : Visibility.Collapsed;
        SettingsTabUpdates.Visibility      = tab == "Updates"      ? Visibility.Visible : Visibility.Collapsed;

        UpdateSettingsTabVisual(animate);
        if (tab == "Updates")
            Dispatcher.InvokeAsync(() =>
            {
                if (DataContext is ViewModels.MainViewModel m)
                    MotionHelper.AnimateCollapsible(ProxyAddressHost, null, m.HasProxy, animate: false);
                UpdateProxySegment(animate: false);
            }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void UpdateSettingsTabVisual(bool animate)
    {
        Button target = _activeSettingsTab switch
        {
            "Troubleshoot" => TabBtnTroubleshoot,
            "Updates"      => TabBtnUpdates,
            _              => TabBtnGeneral
        };
        foreach (var btn in new[] { TabBtnGeneral, TabBtnTroubleshoot, TabBtnUpdates })
        {
            bool active = ReferenceEquals(btn, target);
            btn.SetResourceReference(ForegroundProperty, active ? "TextPrimaryBrush" : "TextSecBrush");
        }
        MotionHelper.MoveSegmentIndicator(SettingsTabPill, target, SettingsTabTrack, animate);
    }

    private void UpdateProxySegment(bool animate)
    {
        string mode = (DataContext as ViewModels.MainViewModel)?.ProxyMode ?? "none";
        Button target = mode.ToLowerInvariant() switch
        {
            "http"      => BtnProxyHttp,
            "socks5"    => BtnProxySocks5,
            "urlprefix" => BtnProxyUrlPrefix,
            _           => BtnProxyNone
        };
        foreach (var btn in new[] { BtnProxyNone, BtnProxyHttp, BtnProxySocks5, BtnProxyUrlPrefix })
        {
            bool active = ReferenceEquals(btn, target);
            btn.SetResourceReference(ForegroundProperty, active ? "TextPrimaryBrush" : "TextSecBrush");
        }
        MotionHelper.MoveSegmentIndicator(ProxySegmentPill, target, ProxySegmentTrack, animate);
    }

    private void MuteMic_Click(object sender, RoutedEventArgs e)
    {
        (DataContext as ViewModels.MainViewModel)?.ToggleMicMute();
    }

    private void SetVizWave_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ViewModels.MainViewModel vm) vm.ShowSpectrum = false;
    }

    private void SetVizSpectrum_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is ViewModels.MainViewModel vm) vm.ShowSpectrum = true;
    }

    private void ResetVolume_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.MainViewModel vm) return;
        vm.AppGain = 0.30f;
        vm.MicGain = 1.0f;
        Serilog.Log.Information("音量已重置为默认值 App=30% Mic=100%");
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.MainViewModel vm) return;
        vm.ResetHotkeys();
        Serilog.Log.Information("热键已重置为未设置");
    }

    private async void RepairVbCable_Click(object sender, RoutedEventArgs e)
    {
        if (_repairingVbCable || DataContext is not ViewModels.MainViewModel vm) return;
        _repairingVbCable = true;
        try
        {
            await vm.RepairVbCableAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "RepairVbCable_Click: 异常");
        }
        finally
        {
            _repairingVbCable = false;
        }
    }

    private void GuideGotIt_Click(object sender, RoutedEventArgs e)
    {
        (DataContext as ViewModels.MainViewModel)?.DismissFirstRunGuide();
        Serilog.Log.Information("首次使用引导已关闭");
    }

    private void AecDetailsToggle_Checked(object sender, RoutedEventArgs e)
    {
        MotionHelper.AnimatePanelEntrance(AecDetailsPanel);
    }

    private void AnimateTabSwitch(ActiveTab target, bool forward)
    {
        MainContentView.Visibility = target == ActiveTab.Mixer ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility    = target == ActiveTab.Settings ? Visibility.Visible : Visibility.Collapsed;
        LogsView.Visibility        = target == ActiveTab.Logs ? Visibility.Visible : Visibility.Collapsed;

        if (!MotionHelper.AnimationsEnabled) return;

        var dur = new Duration(TimeSpan.FromMilliseconds(220));
        var ease = MotionHelper.CreateSnapEase();
        double inFrom = forward ? 12 : -12;

        TranslateTransform tr = target switch
        {
            ActiveTab.Settings => SettingsTransform,
            ActiveTab.Logs     => LogsTransform,
            _                  => MainContentTransform
        };
        tr.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(inFrom, 0, dur) { EasingFunction = ease });
    }

    private void OpenConsole_Click(object sender, RoutedEventArgs e) => SwitchTab(ActiveTab.Logs);

    // ── 内嵌实时日志（InMemoryLogSink 订阅 + 清晰复制结果反馈）──
    private string FormatLogCount(int count)
    {
        string fmt = Application.Current?.TryFindResource("StrLogLinesFormat") as string ?? "{0} lines";
        return string.Format(fmt, count);
    }

    private void InitInlineLogs()
    {
        var history = InMemoryLogSink.GetHistory();
        if (history.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var (text, _) in history) sb.AppendLine(text);
            InlineLogBox.Text = sb.ToString();
            _inlineLogLines = history.Count;
            TbInlineLogStatus.Text = FormatLogCount(_inlineLogLines);
            InlineLogBox.CaretIndex = InlineLogBox.Text.Length;
            InlineLogBox.ScrollToEnd();
        }
        else
        {
            TbInlineLogStatus.Text = FormatLogCount(0);
        }
        InMemoryLogSink.OnLogEmitted += OnInlineLogEmitted;
    }

    private void OnInlineLogEmitted(string text, LogEventLevel level)
    {
        try { Dispatcher.InvokeAsync(() => AppendInlineLog(text)); } catch { }
    }

    private void AppendInlineLog(string text)
    {
        InlineLogBox.AppendText(text + "\r\n");
        _inlineLogLines++;

        if (_inlineLogLines > MaxInlineLogLines)
        {
            var lines = InlineLogBox.Text.Split('\n');
            int keep = MaxInlineLogLines * 3 / 4;
            int skip = lines.Length - keep;
            if (skip > 0)
            {
                InlineLogBox.Text = string.Join("\n", lines[skip..]);
                _inlineLogLines = InlineLogBox.Text.Length == 0 ? 0
                    : InlineLogBox.Text.Split('\n').Length - (InlineLogBox.Text.EndsWith("\n") ? 1 : 0);
            }
        }

        if (_activeTab == ActiveTab.Logs && CbInlineAutoScroll.IsChecked == true)
        {
            InlineLogBox.CaretIndex = InlineLogBox.Text.Length;
            InlineLogBox.ScrollToEnd();
        }
        TbInlineLogStatus.Text = FormatLogCount(_inlineLogLines);
    }

    private void InlineLogClear_Click(object sender, RoutedEventArgs e)
    {
        InlineLogBox.Clear();
        _inlineLogLines = 0;
        TbInlineLogStatus.Text = FormatLogCount(0);
    }

    private void InlineLogCopy_Click(object sender, RoutedEventArgs e)
    {
        var history = InMemoryLogSink.GetHistory();
        var all = string.Join("\r\n", history.Select(h => h.Text));
        if (string.IsNullOrEmpty(all))
        {
            TbInlineLogStatus.Text = FormatLogCount(0);
            return;
        }

        int attempt = 0;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += (_, _) =>
        {
            try
            {
                Clipboard.SetDataObject(all, true);
                string copied = Application.Current?.TryFindResource("StrLogCopied") as string ?? "Copied";
                TbInlineLogStatus.Text = $"{FormatLogCount(_inlineLogLines)} · {copied}";
                timer.Stop();
            }
            catch
            {
                attempt++;
                if (attempt >= 20)
                {
                    try
                    {
                        string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "voicepipe_log.txt");
                        System.IO.File.WriteAllText(tmp, all);
                        TbInlineLogStatus.Text = tmp;
                    }
                    catch { }
                    timer.Stop();
                }
            }
        };
        timer.Start();
    }

    private void ToggleTheme_Click(object sender, RoutedEventArgs e)
    {
        _isDark = !_isDark;
        UpdateResourceDictionaries();
        UpdateThemeIndicator();
        DwmHelper.ApplyTitleBarTheme(this, _isDark);

        var settings = Core.AppSettings.Current;
        settings.IsDarkTheme = _isDark;
        settings.Save();
        Serilog.Log.Information("主题切换: {Theme}", _isDark ? "暗色" : "亮色");
    }

    private void UpdateThemeIndicator()
    {
        string iconKey = _isDark ? "IconMoon" : "IconSun";
        if (Application.Current?.TryFindResource(iconKey) is Geometry g)
            ThemePath.Data = g;
        string dark = Application.Current?.TryFindResource("StrThemeDark") as string ?? "Dark";
        string light = Application.Current?.TryFindResource("StrThemeLight") as string ?? "Light";
        ThemeLabel.Text = _isDark ? dark : light;
        ThemeToggleBtn.ToolTip = ThemeLabel.Text;
    }

    private void Language_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LangSelector.SelectedItem is ComboBoxItem item && item.Tag != null)
        {
            string newLang = item.Tag.ToString()!;
            if (newLang != _currentLang)
            {
                SetLanguage(newLang);
                var settings = Core.AppSettings.Current;
                settings.Language = newLang;
                settings.Save();
                Serilog.Log.Information("语言切换: {Lang}", newLang);

                UpdateThemeIndicator();
                TbInlineLogStatus.Text = FormatLogCount(_inlineLogLines);
                (DataContext as ViewModels.MainViewModel)?.OnLanguageChanged();
                Dispatcher.InvokeAsync(() =>
                {
                    UpdateVizSegment(animate: false);
                    UpdateSettingsTabVisual(animate: false);
                    UpdateProxySegment(animate: false);
                }, System.Windows.Threading.DispatcherPriority.Loaded);
            }
        }
    }

    private void SetLanguage(string langCode)
    {
        _currentLang = langCode;
        UpdateResourceDictionaries();
    }

    private static readonly Uri EmbeddedFontsBaseUri = new("pack://application:,,,/VoicePipe;component/assets/fonts/");

    private static FontFamily BuildFontFamilyForLanguage(string langCode) => langCode switch
    {
        "zh-TW" => new FontFamily(EmbeddedFontsBaseUri, "./#Inter, Segoe UI Variable Text, Microsoft JhengHei UI, Segoe UI"),
        "ja-JP" => new FontFamily(EmbeddedFontsBaseUri, "./#Inter, Segoe UI Variable Text, Yu Gothic UI, Meiryo UI, Segoe UI"),
        "ko-KR" => new FontFamily(EmbeddedFontsBaseUri, "./#Inter, Segoe UI Variable Text, Malgun Gothic, Segoe UI"),
        "en-US" => new FontFamily(EmbeddedFontsBaseUri, "./#Inter, Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI"),
        _       => new FontFamily(EmbeddedFontsBaseUri, "./#Inter, Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
    };

    private void UpdateResourceDictionaries()
    {
        var merged = Application.Current.Resources.MergedDictionaries;

        if (_iconsDict == null || !merged.Contains(_iconsDict))
        {
            var icons = new ResourceDictionary { Source = new Uri("Themes/Icons.xaml", UriKind.Relative) };
            merged.Insert(0, icons);
            _iconsDict = icons;
        }

        var newTheme = new ResourceDictionary
        {
            Source = new Uri(_isDark ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative)
        };

        if (_themeDict != null && merged.Contains(_themeDict))
            merged[merged.IndexOf(_themeDict)] = newTheme;
        else
            merged.Add(newTheme);
        _themeDict = newTheme;

        if (_langBaseDict == null || !merged.Contains(_langBaseDict))
        {
            var baseLang = new ResourceDictionary
            {
                Source = new Uri($"Langs/{FallbackLang}.xaml", UriKind.Relative)
            };
            merged.Add(baseLang);
            _langBaseDict = baseLang;
        }

        ResourceDictionary newLang;
        try
        {
            newLang = new ResourceDictionary
            {
                Source = new Uri($"Langs/{_currentLang}.xaml", UriKind.Relative)
            };
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "加载语言字典 Langs/{Lang}.xaml 失败，回退至 {Fallback}", _currentLang, FallbackLang);
            _currentLang = FallbackLang;
            newLang = new ResourceDictionary
            {
                Source = new Uri($"Langs/{FallbackLang}.xaml", UriKind.Relative)
            };
        }

        if (_langDict != null && merged.Contains(_langDict))
            merged[merged.IndexOf(_langDict)] = newLang;
        else
            merged.Add(newLang);
        _langDict = newLang;

        Application.Current.Resources["AppFontFamily"] = BuildFontFamilyForLanguage(_currentLang);
        SetResourceReference(BackgroundProperty, "BgDeepBrush");
    }

    private void ProxyMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string mode && DataContext is ViewModels.MainViewModel vm)
            vm.ProxyMode = mode;
    }

    private void Hyperlink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = e.Uri.AbsoluteUri,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "无法打开链接: {Uri}", e.Uri?.AbsoluteUri);
        }
        e.Handled = true;
    }

    private void ToggleNoiseGate_Click(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ViewModels.MainViewModel vm) return;
        if (IsInsideCheckBox(e.OriginalSource as DependencyObject)) return;
        vm.NoiseGateExpanded = !vm.NoiseGateExpanded;
    }

    private void ToggleMonitor_Click(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ViewModels.MainViewModel vm) return;
        if (IsInsideCheckBox(e.OriginalSource as DependencyObject)) return;
        vm.MonitorExpanded = !vm.MonitorExpanded;
    }

    private static bool IsInsideCheckBox(DependencyObject? src)
    {
        while (src != null)
        {
            if (src is CheckBox) return true;
            src = GetSafeParent(src);
        }
        return false;
    }

    private void MicCombo_DropDownOpened(object sender, EventArgs e)
    {
        if (DataContext is ViewModels.MainViewModel vm)
            vm.OnMicDropDownOpened();
    }

    private void MicCombo_DropDownClosed(object sender, EventArgs e)
    {
        if (DataContext is ViewModels.MainViewModel vm)
            vm.OnMicDropDownClosed();
    }
}

using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Shell;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using ScrollBar = System.Windows.Controls.Primitives.ScrollBar;
using TextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;
using Wpf.Ui.Controls;
using ExHyperV.Services;
using ExHyperV.Tools;
using ExHyperV.ViewModels;

namespace ExHyperV.Views
{
    /// <summary>
    /// 控制台窗口：窗口管理 + RDP 内容编排集中在这一个组件（单一 master，所有状态反应只在这里，无跨组件竞争）。
    /// 三态由 <see cref="ConsoleViewModel"/> 驱动：窗口化(可调整大小，画面=VM 尺寸居中周围黑底) /
    /// 最大化("窗口全屏"，工作区) / 全屏(WindowStyle=None + 最大化铺满显示器、WM_NCHITTEST 屏蔽缩放边、关 Mica + 去 DWM 边框消白边)。
    /// 连接随 VM 运行状态走（复用 ViewModel 的状态轮询，断线/VM 重启自动重连，无额外定时器）。
    /// </summary>
    public partial class ConsoleWindow : FluentWindow
    {
        private const double TitleBarHeight = 42;   // 与 XAML ui:TitleBar 高度一致
        private const double SideBarWidth = 44;
        // 全屏热键 Ctrl+Alt+Enter，交给 mstscax 自带的 HotKeyFullScreen(此 vk 传给 FullScreenHotKeyVirtualKey)。
        // 仅 ZoomLevel=100 时有效——非 100% 缩放下 mstscax 的 UI_GoFullScreen 有 zoom!=100 即 return 的 guard，热键进不去全屏(by design，接受)。
        private const int FullScreenHotKeyVk = 0x0D;
        // Windows' enhanced transport can be advertised before guest logon services are ready.
        // Allow their startup/handshake to finish instead of silently abandoning it after 2s.
        private const int EnhancedConnectTimeoutSeconds = 30;
        private const int BasicConnectTimeoutSeconds = 5;
        // 统一控制窗口缩放热区和增强会话画面留边（DIP）。工具栏所在侧已有可拖动区域。
        // 当前以 2 DIP 验证边缘拖拽；画面留边和缩放热区使用同一宽度。
        private const double ConsoleResizeBorder = 2;
        private const double ConsoleResizeCornerLength = 12; // 沿现有边缘延长角落热区，不增加边宽或画面留白
        private bool _windowFrameHookAdded;

        private readonly ConsoleViewModel _vm;
        private readonly string _toolbarPosition;
        private FileSystemWatcher? _toolbarSettingsWatcher;
        private readonly System.Windows.Threading.DispatcherTimer _toolbarAppearanceTimer;
        private bool IsVerticalToolbar => _toolbarPosition is "Left" or "Right";
        private bool _isFullScreen;               // 供 WM_GETMINMAXINFO 判断最大化铺满显示器还是工作区
        private bool _syncingFs;                  // 防止 mstscax→VM→mstscax 全屏状态回灌
        private bool _weInitiatedDisconnect;      // 标记我方主动断开(模式切换/VM 停止)，以免被当作"非预期断开"
        private bool _reconnectPending;           // 模式切换：断开完成(OnDisconnected)后再连，避免立即连被 mstscax 拒
        private bool _enhancedConnecting;         // 本次连接是否在尝试增强会话——没连上就断 → 回退基本会话
        private bool _pendingEnhancedInset;       // 切到增强后：连上(Connected)时把窗口放大一圈，立刻露出可抓取缩放边（增强复用基本分辨率时无 RemoteSizeChange，故挂在 Connected）
        private bool _userResizing;               // 用户进入移动/缩放循环(WM_ENTER..EXITSIZEMOVE 之间)——期间 RdpArea.SizeChanged 不协商
        private int _moveSizeStartWidth;           // 进入移动/缩放循环时的窗口物理宽度；退出时据此区分纯移动与真实改大小
        private int _moveSizeStartHeight;
        private bool _windowFollowsResolution;    // 下拉改分辨率后置位：待画面真的变到新分辨率(RemoteSizeChanged)再让窗口跟随确认值；拖动会清掉(窗口归用户掌控)
        private (int Width, int Height)? _explicitResolution;
        private bool _isXrdpSession;
        private readonly System.Windows.Threading.DispatcherTimer _displayResizeTimer;
        private int _scaleReconnectWidth;
        private int _scaleReconnectHeight;
        private WindowStyle _origWindowStyle;                     // 全屏前的 WindowStyle，退出恢复
        private WindowBackdropType _origBackdrop;                 // 全屏前的背景类型(Mica)，退出恢复
        private System.Windows.Media.Brush? _origBackground;      // 全屏前的窗口底色，退出恢复
        private bool _closing;                                    // 用户经连接栏关闭：抑制断开后的自动重连（避免"复活"）
        private bool _initialLayoutReady;
        private bool _boundsCheckQueued;
        private bool _applyingWindowBounds;
        private readonly double _minimumWindowWidth;
        private readonly double _minimumWindowHeight;

        public ConsoleWindow(string vmId, string vmName)
        {
            _toolbarPosition = AutoConnectOptions.Load().ConsoleToolbarPosition;
            _vm = new ConsoleViewModel(vmId, vmName);
            this.DataContext = _vm;
            InitializeComponent();
            _minimumWindowWidth = MinWidth;
            _minimumWindowHeight = MinHeight;
            _displayResizeTimer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
            { Interval = TimeSpan.FromMilliseconds(150) };
            _displayResizeTimer.Tick += OnDisplayResizeTick;
            ConfigureToolbarPlacement();
            _toolbarAppearanceTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _toolbarAppearanceTimer.Tick += (_, _) => { _toolbarAppearanceTimer.Stop(); if (!_closing) ApplyToolbarAppearance(); };
            ApplyToolbarAppearance();
            AutoConnectOptions.Saved += OnConsoleSettingsSaved;
            // Settings can be edited in a second ExHyperV process while this connection remains open.
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AutoConnectOptions.ConfigPath)!);
                _toolbarSettingsWatcher = new FileSystemWatcher(Path.GetDirectoryName(AutoConnectOptions.ConfigPath)!, Path.GetFileName(AutoConnectOptions.ConfigPath))
                { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
                _toolbarSettingsWatcher.Changed += (_, _) => OnConsoleSettingsSaved();
                _toolbarSettingsWatcher.Created += (_, _) => OnConsoleSettingsSaved();
                _toolbarSettingsWatcher.Renamed += (_, _) => OnConsoleSettingsSaved();
                _toolbarSettingsWatcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) { AutoConnectLog.Write("Toolbar settings watch failed: " + ex.Message); }
            var connectionPresence = ConnectionPresence.Register();
            Closed += (_, _) => connectionPresence.Dispose();
            ExHyperV.Services.PasswordlessLogin.Attach(this, RdpHost, vmId, vmName, () => _vm.IsEnhancedMode);
            if (App.PerformanceMode)
            {
                WindowBackdropType = WindowBackdropType.None;
                SetResourceReference(BackgroundProperty, "ApplicationBackgroundBrush");
            }
            this.Title = vmName;

            // TitleBar 关闭按钮直调 Window.Close() 绕过 _closing；关闭时 ShutdownAndDispose 的 DoEvents
            // 会泵到排队的 UIA 关闭 Invoke，对已在关闭的窗口二次 Close → VerifyNotClosing 抛。库层拦不到，在此吞掉。
            this.Dispatcher.UnhandledException += OnDispatcherUnhandledException;

            _vm.SendCadRequested += OnSendCadRequested;
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _vm.Polled += OnVmPolled;   // 每次状态轮询：让连接与 VM 运行状态一致（含断线/VM 重启后重连）
            _vm.ResolutionChangeRequested += (w, h) =>
            {
                if (!_vm.IsEnhancedMode || w <= 0 || h <= 0) return;
                _displayResizeTimer.Stop();
                _explicitResolution = (w, h);
                SettingsService.SaveDefaultConsoleResolution(w, h); // 用户明确选择，立即保存；不等待来宾是否接受
                RequestEnhancedResolution(w, h, followWindow: true, force: true);
                RefreshEnhancedDesktopSize();
            };

            // RDP 承载控件事件（原生事件，取代旧实现的 20ms 轮询）
            RdpHost.Connected += () => Dispatcher.BeginInvoke(new Action(() =>
            {
                _enhancedConnecting = false;   // 已连上（增强成功，或本就是基本）
                if (_vm.IsEnhancedMode) _vm.ConfirmEnhancedSessionConnected();
                // 基本会话连上即应用当前缩放档（不能依赖 RemoteSizeChange——同分辨率重连时它不触发）。
                // 增强会话连接后不得修改 ZoomLevel；它与动态分辨率同时启用会导致画面尺寸异常。
                if (!_vm.IsEnhancedMode) ApplyBasicZoom();
                else LayoutRdpHost();
                if (_pendingEnhancedInset && _vm.IsEnhancedMode && !_vm.IsFullScreen)
                {
                    LayoutRdpHost();              // 增强复用基本分辨率时不触发 RemoteSizeChange，这里主动按当前分辨率把画面居中
                    EnsureEnhancedResizeBorder(); // 放大窗口露出可抓取缩放边
                    // 布局完成前禁止按中间窗口尺寸协商分辨率。
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        _pendingEnhancedInset = false;
                        if (!_explicitResolution.HasValue) QueueDisplayFit();
                    }),
                        System.Windows.Threading.DispatcherPriority.Background);
                }
                else _pendingEnhancedInset = false;
                // xrdp can negotiate on connection without a Windows login event.
                if (_isXrdpSession && _explicitResolution is { } target)
                    RequestEnhancedResolution(target.Width, target.Height, followWindow: true, force: true);
                else if (!_explicitResolution.HasValue && !_pendingEnhancedInset)
                    QueueDisplayFit();
            }));
            RdpHost.LoginCompleted += () => Dispatcher.BeginInvoke(new Action(() =>
            {
                OnEnhancedLoginCompleted();
            }));
            RdpHost.Disconnected += reason => Dispatcher.BeginInvoke(new Action(() =>
            {
                AutoConnectLog.Write($"Console disconnected: {_vm.VmName}; enhanced={_vm.IsEnhancedMode}; connecting={_enhancedConnecting}; requested={_weInitiatedDisconnect}; reason={reason}");
                ResetEnhancedResolution();
                if (_weInitiatedDisconnect)
                {
                    _weInitiatedDisconnect = false;
                    if (_reconnectPending) { _reconnectPending = false; SyncConnection(forceReconnect: false); }   // 断完 → 重连
                    return;
                }
                if (_enhancedConnecting)   // 增强会话没连上就断 → 回退基本会话（并把顶部开关切回）
                {
                    _enhancedConnecting = false;
                    if (EnhancedSessionCredentials.IsConfigured(_vm.VmId))
                    {
                        AutoConnectLog.Write("Guest enhanced session unavailable; waiting for guest readiness: " + _vm.VmName);
                        return;
                    }
                    _vm.FallbackToBasicSession();   // 触发 IsEnhancedMode 变化 → SyncConnection 以基本会话重连
                    return;
                }
                if (reason == 1)   // reason=1=本地主动断开，且非我方发起(weInit)/非增强探测 → 用户点了连接栏关闭按钮，关闭控制台（否则被轮询重连"复活"）
                {
                    if (_closing) return;   // 已在关闭流程(OnClosing 已置位):拆 mstscax 时断开会派发到这里,别再 Close() 否则 VerifyNotClosing 抛
                    _closing = true;
                    this.Close();
                    return;
                }
                // VM 停止或掉线时保留窗口并显示连接遮罩，状态轮询在 VM 恢复后重连。
                // 关闭控制台由用户点窗口关闭按钮完成（不从断开推断，避免 VM 停止误关）。
            }));
            RdpHost.FatalError += code => Dispatcher.BeginInvoke(new Action(() =>
            {
                AutoConnectLog.Write($"RDP fatal error: {_vm.VmName}; code={code}");
                System.Diagnostics.Debug.WriteLine($"[Rdp] 致命错误 code={code}");
            }));
            RdpHost.RemoteSizeChanged += (w, h) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_vm.IsEnhancedMode)
                    AutoConnectLog.Write($"Enhanced display reported: {_vm.VmName}; {w}x{h}; state={WindowState}");
                ApplyRemoteDesktopSize(w, h);
            }));
            RdpHost.FullScreenRequested += fs => Dispatcher.BeginInvoke(new Action(() =>
            {
                _syncingFs = true; _vm.IsFullScreen = fs; _syncingFs = false;   // 源自 mstscax 热键，只反映到 VM，不回灌（画面分辨率由 RdpArea.SizeChanged 协商）
            }));
            RdpHost.MinimizeRequested += () => Dispatcher.BeginInvoke(new Action(() => this.WindowState = WindowState.Minimized));
            RdpHost.CloseRequested += () => Dispatcher.BeginInvoke(new Action(() => { if (_closing) return; _closing = true; this.Close(); }));

            // 可用区域(RdpArea)变化 = 最大化/还原/全屏/退出全屏：重排画面对齐 + 增强会话按新区域重新协商分辨率填充。
            // 拖动改大小期间(_userResizing)不在此协商（避免每像素刷新 mstscax），拖完由 WM_EXITSIZEMOVE 协商一次。
            RdpArea.SizeChanged += (s, e) =>
            {
                LayoutRdpHost();
                if (_vm.IsEnhancedMode && !_userResizing && !_windowFollowsResolution
                    && !_explicitResolution.HasValue && !_pendingEnhancedInset && !_applyingWindowBounds)
                    QueueDisplayFit();
            };
            StateChanged += (_, _) =>
            {
                QueueWindowBoundsCheck();
                if (WindowState != WindowState.Minimized) QueueDisplayFit();
                else _displayResizeTimer.Stop();
            };
            DpiChanged += (_, _) => { QueueWindowBoundsCheck(); QueueDisplayFit(); };
            Activated += (_, _) => QueueWindowBoundsCheck();
        }

        // Coalesce layout notifications. The resolution helper owns confirmation and retries.
        private void QueueDisplayFit()
        {
            if (_closing || !_vm.IsEnhancedMode || WindowState == WindowState.Minimized) return;
            _explicitResolution = null;
            _windowFollowsResolution = false;
            _displayResizeTimer.Stop();
            _displayResizeTimer.Start();
        }

        private void OnDisplayResizeTick(object? sender, EventArgs e)
        {
            // Keep an already queued fit alive during a move that does not change the size.
            if (_userResizing) return;
            _displayResizeTimer.Stop();
            if (_closing || !_vm.IsEnhancedMode || _explicitResolution.HasValue
                || _pendingEnhancedInset || !CanNegotiateResolution || RdpHost.ConnectionState != 1) return;
            if (TryGetEnhancedViewport(out int width, out int height))
                RequestEnhancedResolution(width, height, followWindow: false);
        }

        private void OnConsoleSettingsSaved()
        {
            if (_closing || Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closing) return;
                _toolbarAppearanceTimer.Stop();
                _toolbarAppearanceTimer.Start();
            }));
        }

        private void ApplyToolbarAppearance()
        {
            var options = AutoConnectOptions.Load();
            ConsoleToolbarAppearance.Apply(TopTitleBar, options.ConsoleToolbarBackground);
            ConsoleToolbarAppearance.Apply(SideBar, options.ConsoleToolbarBackground);
            VmNameText.Text = options.ConsoleToolbarName.GetDisplayName(_vm.VmId, _vm.VmName);
            VmNameText.ToolTip = _vm.VmName;
        }

        private void ConfigureToolbarPlacement()
        {
            foreach (var dropdown in new[] { PowerMenuButton, ResolutionButton, DesktopScaleButton, ZoomButton, SessionModeButton })
            {
                if (dropdown.Flyout is not ContextMenu menu) continue;
                // A flyout owns a separate visual tree; never rely on walking back to the window.
                menu.SetBinding(DataContextProperty, new Binding(nameof(DataContext)) { Source = dropdown });
                if (_toolbarPosition != "Top") menu.Opened += (_, _) => menu.Placement = _toolbarPosition switch
                {
                    "Left" => PlacementMode.Right,
                    "Right" => PlacementMode.Left,
                    _ => PlacementMode.Top
                };
            }
            if (_toolbarPosition == "Top") return;

            // Reuse the same commands and menus, rather than maintaining a second toolbar.
            // Remove the TitleBar before Loaded so its native top-caption hit testing is never installed.
            TopTitleBar.CenterContent = null;
            ConsoleLayout.Children.Remove(TopTitleBar);
            // Side and bottom layouts scroll instead of using the top overflow popup.
            var strip = new StackPanel
            {
                Orientation = IsVerticalToolbar ? Orientation.Vertical : Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolbarRoot.Children.Remove(VmNameText);
            strip.Children.Add(VmNameText);
            var actions = ConsoleToolbar.Items.Cast<UIElement>().ToArray();
            ConsoleToolbar.Items.Clear();
            foreach (var action in actions) strip.Children.Add(action);
            SideToolbarHost.Content = strip;
            if (IsVerticalToolbar)
            {
                DockPanel.SetDock(SideBar, _toolbarPosition == "Left" ? Dock.Left : Dock.Right);
                SideBar.BorderThickness = _toolbarPosition == "Left" ? new Thickness(0, 0, 1, 0) : new Thickness(1, 0, 0, 0);
                SideToolbarHost.Margin = new Thickness(3, 6, 3, 0);
                SideWindowButtons.Margin = new Thickness(3, 4, 3, 6);
                DockPanel.SetDock(SideWindowButtons, Dock.Top);
                DockPanel.SetDock(ToolbarDragHandle, Dock.Bottom);
                var windowButtons = SideWindowButtons.Children.Cast<UIElement>().Reverse().ToArray();
                SideWindowButtons.Children.Clear();
                foreach (var button in windowButtons) SideWindowButtons.Children.Add(button);
                foreach (System.Windows.Controls.Control button in SideWindowButtons.Children) button.Width = 36;
                ToolbarDragHandle.Margin = new Thickness(3, 4, 3, 0);
                strip.VerticalAlignment = VerticalAlignment.Top;
                VmNameText.Width = 36;
                VmNameText.Margin = new Thickness(0, 4, 0, 10);
                VmNameText.FontSize = 8.5;
                VmNameText.TextWrapping = TextWrapping.Wrap;
                VmNameText.TextAlignment = TextAlignment.Center;
                VmNameText.ToolTip = _vm.VmName;
                PowerControls.Width = 36;
                PowerControls.Margin = new Thickness(0, 4, 0, 0);
                StartButton.Width = 36;
                RunningPowerButtons.Orientation = Orientation.Vertical;
                PrimaryPowerButton.Width = 36;
                PrimaryPowerButton.Height = 26;
                PrimaryPowerButton.CornerRadius = new CornerRadius(4, 4, 0, 0);
                PowerMenuButton.Width = 36;
                PowerMenuButton.Height = 14;
                PowerMenuButton.CornerRadius = new CornerRadius(0, 0, 4, 4);
                PowerMenuButton.Padding = new Thickness(0);
                PowerMenuButton.Template = (ControlTemplate)FindResource("VerticalToolbarDropDownTemplate");

                foreach (var child in actions)
                {
                    if (child is not System.Windows.Controls.Control control) continue;
                    control.Width = 36;
                    control.Height = 38;
                    control.FontSize = 10;
                    control.Margin = new Thickness(0, 6, 0, 0);
                    control.Padding = new Thickness(0);
                    if (control is DropDownButton dropdown)
                        dropdown.Template = (ControlTemplate)FindResource("VerticalToolbarDropDownTemplate");
                }
                ConfigureCompactMenu(ResolutionButton, nameof(ConsoleViewModel.SelectedResolution), "分辨率");
                ResolutionButton.ToolTip = Properties.ConsoleSessionText.ResolutionHint;
                ConfigureCompactMenu(DesktopScaleButton, nameof(ConsoleViewModel.SelectedDesktopScaleLabel), "桌面缩放");
                ConfigureCompactMenu(ZoomButton, nameof(ConsoleViewModel.SelectedZoom), "画面缩放");
                ConfigureCompactMenu(SessionModeButton, nameof(ConsoleViewModel.SelectedSessionMode), "会话模式");
                // Keep an explicit label in the narrow toolbar; the monitor above controls resolution.
                SessionModeButton.Icon = new SymbolIcon(SymbolRegular.ArrowSync16) { FontSize = 12 };
                SessionModeButton.Content = Properties.ConsoleSessionText.Mode;
                SessionModeButton.Height = 44;
            }
            else
            {
                DockPanel.SetDock(SideBar, Dock.Bottom);
                SideBar.Width = double.NaN;
                SideBar.Height = TitleBarHeight;
                SideBar.BorderThickness = new Thickness(0, 1, 0, 0);
                DockPanel.SetDock(ToolbarDragHandle, Dock.Left);
                ToolbarDragHandle.Width = 20;
                ToolbarDragHandle.Height = double.NaN;
                ToolbarDragHandle.Margin = new Thickness(4, 0, 0, 0);
                DockPanel.SetDock(SideWindowButtons, Dock.Right);
                SideWindowButtons.Orientation = Orientation.Horizontal;
                SideWindowButtons.Margin = new Thickness(4, 0, 8, 0);
                foreach (System.Windows.Controls.Control button in SideWindowButtons.Children)
                {
                    button.Width = 42;
                    button.Height = 32;
                    button.Margin = new Thickness(2, 0, 2, 0);
                    button.VerticalAlignment = VerticalAlignment.Center;
                }
                SideToolbarHost.Margin = new Thickness(0);
                ToolbarScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                ToolbarScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
                ToolbarScroll.PanningMode = PanningMode.HorizontalOnly;
                ToolbarScroll.PreviewMouseWheel += (_, e) =>
                {
                    if (ToolbarScroll.ScrollableWidth <= 0) return;
                    ToolbarScroll.ScrollToHorizontalOffset(ToolbarScroll.HorizontalOffset - e.Delta);
                    e.Handled = true;
                };
            }
            SideBar.SetBinding(VisibilityProperty, new Binding(nameof(ConsoleViewModel.IsFullScreen))
            {
                Converter = (IValueConverter)FindResource("BoolToVis"), ConverterParameter = "Invert"
            });
            StateChanged += (_, _) => SideMaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
            Loaded += (_, _) =>
            {
                var chrome = WindowChrome.GetWindowChrome(this);
                if (chrome == null || chrome.IsFrozen) return;
                // FluentWindow owns this Freezable; replacing it after Loaded can invalidate its context.
                chrome.SetCurrentValue(WindowChrome.CaptionHeightProperty, 0d);
                chrome.SetCurrentValue(WindowChrome.UseAeroCaptionButtonsProperty, false);
            };
        }

        private static void ConfigureCompactMenu(DropDownButton button, string property, string label)
        {
            button.Content = null;
            button.SetBinding(ToolTipProperty, new Binding(property) { StringFormat = label + "：{0}" });
            System.Windows.Automation.AutomationProperties.SetName(button, label);
        }

        private void OnMinimizeClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
        private void OnMaximizeClick(object sender, RoutedEventArgs e)
        {
            if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
            else SystemCommands.MaximizeWindow(this);
        }
        private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

        // HWND 就绪后挂钩 WndProc（全屏铺满显示器 + 拖动结束协商分辨率）。
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            SetOpaqueCompositionBackground();
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WndProc);
        }

        // 晚于 TitleBar.Loaded 注册，避免其普通边缘判定覆盖四角的斜向判定。
        protected override void OnContentRendered(EventArgs e)
        {
            base.OnContentRendered(e);
            SetOpaqueCompositionBackground();
            if (_windowFrameHookAdded) return;
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            if (source == null) return;
            source.AddHook(WindowFrameHook);
            _windowFrameHookAdded = true;
            AutoConnectLog.Write($"Console toolbar position={_toolbarPosition}; window={ActualWidth:F0}x{ActualHeight:F0}; content={RdpArea.ActualWidth:F0}x{RdpArea.ActualHeight:F0}");
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() =>
            {
                if (_closing) return;
                // Startup WindowState is applied by ContentRendered subscribers. Wait until
                // that layout settles before sending the very first RDP desktop dimensions.
                EnsureWindowInWorkArea();
                _initialLayoutReady = true;
                SyncConnection(forceReconnect: false);
                QueueDisplayFit();
            }));
        }

        private IntPtr WindowFrameHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_NCHITTEST && !_vm.IsFullScreen && _toolbarPosition != "Top"
                && IsToolbarDragPoint(new System.Windows.Point(
                    (short)(lParam.ToInt64() & 0xFFFF), (short)((lParam.ToInt64() >> 16) & 0xFFFF))))
            {
                handled = true;
                return (IntPtr)HTCAPTION;
            }

            // None 表示整个窗口都是自绘客户区，WindowChrome 在这里也不修改矩形，
            // 但默认返回 WVR_REDRAW，导致缩放时整块 WPF 外壳失效，而 RDP 子窗口仍在。
            // 返回 0 保留旧客户区像素；WM_SIZE/WPF 布局及正常绘制继续处理。
            // 最大化/全屏/销毁及保留系统边框的情况仍完全交给 WindowChrome。
            if (msg == WM_NCCALCSIZE && wParam != IntPtr.Zero && !_closing
                && !_vm.IsFullScreen && WindowState == WindowState.Normal
                && WindowChrome.GetWindowChrome(this)?.NonClientFrameEdges == NonClientFrameEdges.None)
            {
                handled = true;
                return IntPtr.Zero;
            }

            if (msg != WM_NCHITTEST || _closing || _vm.IsFullScreen
                || WindowState != WindowState.Normal
                || (ResizeMode != ResizeMode.CanResize && ResizeMode != ResizeMode.CanResizeWithGrip))
                return IntPtr.Zero;
            if (!GetWindowRect(hwnd, out RECT rect)) return IntPtr.Zero;

            long position = lParam.ToInt64();
            int x = (short)(position & 0xFFFF) - rect.Left;
            int y = (short)((position >> 16) & 0xFFFF) - rect.Top;
            int hit = GetResizeCornerHit(x, y, rect.Right - rect.Left, rect.Bottom - rect.Top, GetDpiScale());
            if (hit == 0) return IntPtr.Zero; // 普通边缘、标题栏和客户区继续走原来的判定。
            handled = true;
            return (IntPtr)hit;
        }

        private static int GetResizeCornerHit(int x, int y, int width, int height, double dpiScale)
        {
            if (width <= 0 || height <= 0 || x < 0 || y < 0 || x >= width || y >= height
                || !double.IsFinite(dpiScale) || dpiScale <= 0) return 0;
            double border = Math.Ceiling(ConsoleResizeBorder * dpiScale);
            double cornerX = Math.Min(width / 2.0, Math.Ceiling(ConsoleResizeCornerLength * dpiScale));
            double cornerY = Math.Min(height / 2.0, Math.Ceiling(ConsoleResizeCornerLength * dpiScale));
            bool left = x < border, right = x >= width - border;
            bool top = y < border, bottom = y >= height - border;
            // L 形：只在 2 DIP 边缘内改为斜向拖拽，不把角落内部的 RDP 画面变成拖拽区。
            if ((left && y < cornerY) || (top && x < cornerX)) return HTTOPLEFT;
            if ((right && y < cornerY) || (top && x >= width - cornerX)) return HTTOPRIGHT;
            if ((left && y >= height - cornerY) || (bottom && x < cornerX)) return HTBOTTOMLEFT;
            if ((right && y >= height - cornerY) || (bottom && x >= width - cornerX)) return HTBOTTOMRIGHT;
            return 0;
        }

        // FluentWindow 会在背景类型变化时重建 WindowChrome；每次都应用同一个边宽，
        // 避免进入/退出全屏后又恢复库默认的 4 DIP。其余标题栏配置保持不变。
        protected override void SetWindowChrome()
        {
            base.SetWindowChrome();
            var chrome = WindowChrome.GetWindowChrome(this);
            if (chrome != null)
            {
                if (chrome.IsFrozen) chrome = (WindowChrome)chrome.Clone();
                chrome.ResizeBorderThickness = new Thickness(ConsoleResizeBorder);
                // FluentWindow 的 None 仍使用非零玻璃边距，会令 WPF 合成底色透明。
                // 原生 RDP 子窗口需要真正不透明的宿主，不让拖动时露出玻璃背景。
                chrome.GlassFrameThickness = new Thickness(0);
                WindowChrome.SetWindowChrome(this, chrome);
            }
            SetOpaqueCompositionBackground();
        }

        private void SetOpaqueCompositionBackground()
        {
            if (PresentationSource.FromVisual(this) is HwndSource source && source.CompositionTarget != null)
                source.CompositionTarget.BackgroundColor = System.Windows.Media.Colors.Black;
        }

        private bool IsToolbarDragPoint(System.Windows.Point screenPoint)
        {
            if (_closing || !SideBar.IsVisible || SideBar.ActualWidth <= 0 || SideBar.ActualHeight <= 0)
                return false;
            if (WindowState == WindowState.Normal)
            {
                var windowPoint = PointFromScreen(screenPoint);
                var resize = WindowChrome.GetWindowChrome(this)?.ResizeBorderThickness
                    ?? SystemParameters.WindowResizeBorderThickness;
                if (windowPoint.X < resize.Left || windowPoint.Y < resize.Top
                    || windowPoint.X >= ActualWidth - resize.Right || windowPoint.Y >= ActualHeight - resize.Bottom)
                    return false;
            }
            var point = SideBar.PointFromScreen(screenPoint);
            if (!new Rect(0, 0, SideBar.ActualWidth, SideBar.ActualHeight).Contains(point))
                return false;
            // Visual hit testing includes disabled buttons: even those must not become drag handles.
            var hit = System.Windows.Media.VisualTreeHelper.HitTest(SideBar, point)?.VisualHit;
            for (DependencyObject? current = hit; current != null; current = System.Windows.Media.VisualTreeHelper.GetParent(current))
            {
                if (current is ButtonBase or Thumb or ScrollBar
                    or Selector or TextBoxBase)
                    return false;
                if (ReferenceEquals(current, SideBar)) return true;
            }
            return false;
        }

        // 状态轮询回调：让连接跟随 VM 运行状态。VM 停止时保持窗口等待，VM 一恢复即重连——复用既有 2s 轮询，无需额外定时器。
        // SyncConnection 会访问 RdpHost，必须在 UI 线程执行。
        private void OnVmPolled() => Dispatcher.BeginInvoke(new Action(() => SyncConnection(forceReconnect: false)));

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(ConsoleViewModel.VmName):
                    ApplyToolbarAppearance();
                    break;

                case nameof(ConsoleViewModel.DesktopScalePercent):
                    if (_vm.IsEnhancedMode && _vm.SupportsDesktopScale)
                    {
                        _scaleReconnectWidth = _vm.CurrentWidth;
                        _scaleReconnectHeight = _vm.CurrentHeight;
                        SyncConnection(forceReconnect: true);
                    }
                    break;

                case nameof(ConsoleViewModel.IsEnhancedMode):
                    // 切换前仍处于基本会话，此时重置 ZoomLevel 不会影响增强会话连接。
                    // 必须早于进入增强——增强靠动态分辨率，不能带基本会话残留的缩放；且一旦进了增强再 mid-session 设
                    // ZoomLevel 与动态分辨率互斥，只能在断开重连前重置。
                    // 仅在已连接的基本会话切换到增强会话时重置缩放。
                    if (_vm.IsEnhancedMode && RdpHost.ConnectionState != 0) RdpHost.SetZoomLevel(100);
                    _pendingEnhancedInset = _vm.IsEnhancedMode;      // 进入增强：连上后放大窗口露出可抓取边
                    SyncConnection(forceReconnect: true);            // 换 PCB，须断后重连
                    if (!_vm.IsFullScreen) ApplyWindowedLayout();
                    break;

                case nameof(ConsoleViewModel.IsFullScreen):
                    if (_vm.IsFullScreen) EnterFullScreen(); else ExitFullScreen();  // 窗口
                    // 进全屏：必须在 mstscax 进入全屏(SetFullScreen)之前把缩放归 100。连接栏的布局只在"进全屏那一刻"计算，
                    // 若此刻 ZoomLevel≠100，连接栏会按缩放态布局而消失、退不出去；事后再设 100 也救不回。退全屏不在此动(由 ApplyBasicZoom 还原档)。
                    if (_vm.IsFullScreen && !_vm.IsEnhancedMode) RdpHost.SetZoomLevel(100);
                    if (!_syncingFs) RdpHost.SetFullScreen(_vm.IsFullScreen);        // 按钮发起的才回灌 mstscax
                    if (!_vm.IsEnhancedMode) ApplyBasicZoom();                       // 基本会话：进全屏布局(缩放已 100)、退全屏还原缩放档（同 VMConnect）
                    else LayoutRdpHost();                                            // 增强：全屏铺满 / 窗口化缩到 VM 居中
                    break;

                case nameof(ConsoleViewModel.CurrentWidth):
                case nameof(ConsoleViewModel.CurrentHeight):
                    if (!_vm.IsEnhancedMode) ApplyBasicZoom();   // 基本会话：窗口跟随 VM 分辨率 × 当前缩放档（增强靠下拉/拖动两条专属路径）
                    break;

                case nameof(ConsoleViewModel.SelectedZoom):
                    ApplyBasicZoom();   // 基本会话缩放档变更 → 调整窗口尺寸(显式比例放大窗口) + 重排画面
                    break;
            }
        }

        // 让 RDP 连接与 VM 运行状态一致。forceReconnect=true 时即使已连也先断（会话模式切换换 PCB 用）。
        private void SyncConnection(bool forceReconnect)
        {
            if (_closing || !_initialLayoutReady) return;
            if (forceReconnect) ResetEnhancedResolution();
            if (forceReconnect && RdpHost.ConnectionState != 0)
            {
                // 已连接要换 PCB（模式切换）：先断，等 OnDisconnected 断完再连——立即连会被 mstscax 拒、拖到轮询。
                _weInitiatedDisconnect = true;
                _reconnectPending = true;
                RdpHost.Disconnect();
                return;
            }

            if (_vm.IsRunning)
            {
                if (RdpHost.ConnectionState == 0)   // 该连而未连（force+已连的已在上面断开并挂起重连）
                {
                    ResetEnhancedResolution();
                    _enhancedConnecting = _vm.IsEnhancedMode;   // 记下本次是否在尝试增强（失败则回退基本）
                    uint desktopScale = GetSessionDesktopScale();
                    int initialWidth = _vm.IsEnhancedMode ? (_scaleReconnectWidth > 0 ? _scaleReconnectWidth : _vm.InitialEnhancedWidth) : _vm.CurrentWidth;
                    int initialHeight = _vm.IsEnhancedMode ? (_scaleReconnectHeight > 0 ? _scaleReconnectHeight : _vm.InitialEnhancedHeight) : _vm.CurrentHeight;
                    _scaleReconnectWidth = _scaleReconnectHeight = 0;
                    if (_vm.IsEnhancedMode && _explicitResolution is { } target)
                        (initialWidth, initialHeight) = target;
                    else if (_vm.IsEnhancedMode && (_vm.IsFullScreen || WindowState == WindowState.Maximized)
                        && TryGetEnhancedViewport(out int viewportWidth, out int viewportHeight))
                        (initialWidth, initialHeight) = (viewportWidth, viewportHeight);
                    if (_vm.IsEnhancedMode)
                        AutoConnectLog.Write($"Enhanced display initial request: {_vm.VmName}; {initialWidth}x{initialHeight}; state={WindowState}");
                    var settings = BuildHyperVSettings(_vm.VmId, _vm.VmName, _vm.IsEnhancedMode, initialWidth, initialHeight, desktopScale);
                    _isXrdpSession = settings.GuestVmId != null;
                    RdpHost.Connect(settings);
                }
            }
            else if (RdpHost.ConnectionState != 0)   // VM 停了但还连着 → 断（保持窗口，等轮询到 VM 重启再连）
            {
                ResetEnhancedResolution();
                _weInitiatedDisconnect = true;
                RdpHost.Disconnect();
            }
        }

        private uint GetSessionDesktopScale() => EnhancedSessionDisplayOptions.ResolvePercent(
            _vm.DesktopScalePercent, GetDpiScale());

        // Hyper-V 控制台连接配方（消费层组装；增强沿用当前分辨率作初始尺寸，避免切换跳变）。
        private static RdpConnectionSettings BuildHyperVSettings(string vmId, string vmName, bool enhanced, int reuseWidth, int reuseHeight, uint desktopScale)
        {
            var id = (vmId ?? string.Empty).Trim().ToUpperInvariant();
            var options = ExHyperV.Services.AutoConnectOptions.Load();
            var settings = new RdpConnectionSettings
            {
                Server = "localhost",
                FitRemoteDesktop = enhanced,
                ConnectionBarText = vmName,
                Port = 2179,
                AuthenticationLevel = 0,
                AuthenticationServiceClass = "Microsoft Virtual Console Service",
                NetworkLevelAuthentication = true,
                NegotiateSecurityLayer = false,
                DisableCredentialsDelegation = true,
                RedirectClipboard = enhanced && options.RedirectClipboard,
                RedirectDrives = enhanced && options.RedirectDrives,
                FullScreenHotKeyVirtualKey = FullScreenHotKeyVk,   // mstscax 自带全屏热键(Ctrl+Alt+Enter)；非 100% 缩放下其 guard 会挡住、无热键全屏(接受)
                ConnectionTimeoutSeconds = enhanced ? EnhancedConnectTimeoutSeconds : BasicConnectTimeoutSeconds,
                DesktopWidth = enhanced ? reuseWidth : 0,
                DesktopHeight = enhanced ? reuseHeight : 0,
                DesktopScaleFactor = enhanced ? desktopScale : 100,
                DeviceScaleFactor = 100,
                PreConnectionBlob = enhanced ? $"{id};EnhancedMode=1" : id,
            };
            if (enhanced) ExHyperV.Services.EnhancedSessionCredentials.Apply(settings, id, vmName);
            return settings;
        }

        // ── 全屏 / 窗口尺寸 ─────────────────────────────────────────────────
        public void ApplyStartupWindowMode(string mode)
        {
            _vm.IsFullScreen = mode == "FullScreen";
            if (mode != "FullScreen") WindowState = mode switch
            {
                "Maximized" => WindowState.Maximized,
                "Minimized" => WindowState.Minimized,
                _ => WindowState.Normal
            };
            ExHyperV.Services.AutoConnectLog.Write($"Window state verified: {WindowState}; full-screen={_vm.IsFullScreen}");
            QueueDisplayFit();
        }
        private void EnterFullScreen()
        {
            _isFullScreen = true;
            // WPF 原生全屏：WindowStyle=None + 最大化（WM_GETMINMAXINFO 把尺寸顶到整个显示器 rcMonitor、隐藏任务栏）。
            // 保留 WindowChrome 的标题栏配置；全屏四周缩放边由 WndProc 的 WM_NCHITTEST 统一返回 HTCLIENT 屏蔽。
            // 关 Mica + 底色置黑 + 去 DWM 边框色 → 消除边缘白/灰。
            _origWindowStyle = this.WindowStyle;
            _origBackdrop = this.WindowBackdropType;
            _origBackground = this.Background;
            this.WindowBackdropType = WindowBackdropType.None;
            this.Background = System.Windows.Media.Brushes.Black;
            this.WindowStyle = WindowStyle.None;
            if (this.WindowState == WindowState.Maximized) this.WindowState = WindowState.Normal;
            this.WindowState = WindowState.Maximized;
            var hwnd = new WindowInteropHelper(this).Handle;
            uint noBorder = DWMWA_COLOR_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref noBorder, sizeof(uint));
        }

        private void ExitFullScreen()
        {
            _isFullScreen = false;
            var hwnd = new WindowInteropHelper(this).Handle;
            uint defBorder = DWMWA_COLOR_DEFAULT;
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref defBorder, sizeof(uint));   // 恢复 DWM 边框色
            this.WindowStyle = _origWindowStyle;
            this.WindowState = WindowState.Normal;
            this.Background = _origBackground;
            this.WindowBackdropType = _origBackdrop;
            ApplyWindowedLayout();
        }

        private void ApplyWindowedLayout()
        {
            if (_vm.IsFullScreen) return;
            this.ResizeMode = ResizeMode.CanResize;   // 窗口化恒可调整大小（原生双击最大化/拖动/贴边依赖于此）
            // 基本：窗口=VM 分辨率。增强：窗口尺寸不在此处动——初次进入由 Connected(EnsureEnhancedResizeBorder) 放大留边；
            // 退出全屏由 WPF 还原到全屏前尺寸、再经 RdpArea.SizeChanged 重新协商分辨率恢复留边。
            if (!_vm.IsEnhancedMode) FitToResolution(_vm.CurrentWidth, _vm.CurrentHeight);
        }

        /// <summary>窗口尺寸设为正好容纳 VM 分辨率（直接设 Width/Height，不用 SizeToContent——后者与最大化/全屏冲突）。</summary>
        private void FitToResolution(int pixelWidth, int pixelHeight)
        {
            if (pixelWidth <= 0 || pixelHeight <= 0) return;
            if (this.WindowState == WindowState.Maximized) return;   // 最大化时别把窗口顶回分辨率尺寸
            var src = PresentationSource.FromVisual(this);
            if (src?.CompositionTarget == null) return;
            double dpiX = GetDpiScale(), dpiY = dpiX;   // Win32 取真实 DPI，避开 TransformToDevice 首帧滞后成 100%
            double scrW = pixelWidth / dpiX, scrH = pixelHeight / dpiY;   // 画面 DIP 尺寸
            if (!_vm.IsEnhancedMode)   // 基本会话：钳到工作区并保宽高比——任一边超出承载区域就按比例缩小，画面由 SmartSizing 缩放铺满，不冲出壳子
            {
                var wa = SystemParameters.WorkArea;
                var overhead = GetWindowOverhead();
                double availableW = Math.Max(1, wa.Width - overhead.Width);
                double availableH = Math.Max(1, wa.Height - overhead.Height);
                double scale = Math.Min(1.0, Math.Min(availableW / scrW, availableH / scrH));
                scrW *= scale; scrH *= scale;
            }
            if (_vm.IsEnhancedMode)
            {
                // RdpArea 包含画面和可拖动边；窗口尺寸还需补偿 DWM/WPF 外壳。
                var border = EnhancedResizeInsets;
                SetWindowForRdpArea(scrW + border.Left + border.Right, scrH + border.Top + border.Bottom);
            }
            else
            {
                SetWindowForRdpArea(scrW, scrH);
            }
            QueueWindowBoundsCheck();
        }

        /// <summary>摆放 RDP 承载控件：全屏/增强铺满或贴合；基本会话按所选缩放档把画面缩放居中。
        /// 显式比例的"放大"由 ApplyBasicZoom 改窗口尺寸实现；此处只把画面缩到画面区内（mstscax 是 airspace、无法滚动，故不溢出）。</summary>
        private void LayoutRdpHost()
        {
            bool filled = _vm.IsFullScreen || WindowState == WindowState.Maximized;
            var border = _vm.IsEnhancedMode && !filled ? EnhancedResizeInsets : new Thickness(0);
            var content = GetRdpContentSize(border);
            // 用实际布局约束守住边缘，不能只在请求分辨率时扣除。
            // 先于尺寸有效性检查设置，连接前、拖动中以及远端拒绝改分辨率时同样有效。
            RdpHost.Margin = border;
            RdpHost.MaxWidth = _vm.IsEnhancedMode ? content.Width : double.PositiveInfinity;
            RdpHost.MaxHeight = _vm.IsEnhancedMode ? content.Height : double.PositiveInfinity;
            if (_vm.IsEnhancedMode)
            {
                // 原生承载区固定铺满内框；画面比例和黑边在同一原生黑底容器内处理。
                // 拖动时不再将整块 HWND 在 WPF 黑底上反复居中移动。
                RdpHost.ConfigureDesktopPresentation(_enhancedDesktopConfirmed, _vm.CurrentWidth, _vm.CurrentHeight,
                    topAlignedWhenFits: !filled);
                RdpHost.HorizontalAlignment = HorizontalAlignment.Stretch;
                RdpHost.VerticalAlignment = VerticalAlignment.Stretch;
                RdpHost.Width = double.NaN;
                RdpHost.Height = double.NaN;
                return;
            }
            int vmW = _vm.CurrentWidth, vmH = _vm.CurrentHeight;
            if (vmW <= 0 || vmH <= 0) return;
            var src = PresentationSource.FromVisual(this);
            if (src?.CompositionTarget == null) return;
            double dpiX = GetDpiScale(), dpiY = dpiX;   // Win32 取真实 DPI，避开 TransformToDevice 首帧滞后成 100%
            if (!_vm.IsEnhancedMode)
            {
                // 基本会话：缩放走 mstscax 原生 ZoomLevel，此处按"实际能装下的有效比例"热设 + 把承载控件摆成对应尺寸居中。
                // 有效比例 = 缩放档≤100% 取 min(档, 画面区能装下的比例)、>100% 放大档取档本身：
                //   · ≤100%(含自适应)：用户要看「整幅画面」，承载区域比画面小时收缩到刚好放下——不溢出、不出滚动条
                //   · >100%：允许画面溢出并使用控件内滚动条。
                // 基本会话使用 ZoomLevel 缩放，因此关闭与其互斥的 SmartSizing。
                int areaW = (int)Math.Round(RdpArea.ActualWidth * dpiX);
                int areaH = (int)Math.Round(RdpArea.ActualHeight * dpiY);
                int userZoom = BasicZoomPercent();
                int fitZoom = Math.Max(1, (int)Math.Floor(Math.Min(
                    areaW * 100.0 / vmW,
                    areaH * 100.0 / vmH)));
                int effectiveZoom = userZoom <= 100 ? Math.Min(userZoom, fitZoom) : userZoom;
                double sc = effectiveZoom / 100.0;
                // ZoomLevel 只能表达整数百分比。向下取可容纳比例，保证 OCX 的真实画面不会比承载区域大 1~2px 而冒出滚动条。
                RdpHost.SetZoomLevel((uint)effectiveZoom);   // MsRdpAxHost 内缓存去重，仅真变时穿透 OCX
                RdpHost.SetSmartSizing(false);
                RdpHost.HorizontalAlignment = HorizontalAlignment.Center;
                RdpHost.VerticalAlignment = VerticalAlignment.Center;
                RdpHost.Width = Math.Min(areaW, vmW * sc) / dpiX;
                RdpHost.Height = Math.Min(areaH, vmH * sc) / dpiY;
                return;
            }
        }

        /// <summary>基本会话缩放：显式比例 → 把窗口缩放到 原生×比例（FitToResolution 内部钳到工作区）；
        /// 适应窗口/最大化/全屏 → 不动窗口、仅按当前画面区重排。放大靠撑大窗口实现——mstscax 是 airspace、无法用 ScrollViewer 滚动。</summary>
        private void ApplyBasicZoom()
        {
            if (_vm.IsEnhancedMode) return;
            int pct = BasicZoomPercent();
            // ZoomLevel 不在此设——改由 LayoutRdpHost 按"实际能装下的有效比例"热设（窗口装不下时收缩、不溢出）。此处只把窗口撑到 原生×档。
            if (!_vm.IsFullScreen && this.WindowState == WindowState.Normal
                && _vm.CurrentWidth > 0 && _vm.CurrentHeight > 0)
            {
                // 调整窗口后由 SizeChanged 触发 LayoutRdpHost 重排。
                FitToResolution(_vm.CurrentWidth * pct / 100, _vm.CurrentHeight * pct / 100);
            }
            LayoutRdpHost();
        }

        /// <summary>当前基本会话缩放百分比(25–500)："自动"/空 → 后台算"不超屏的最大档"(见 AutoZoomPercent)；"N%" → N；兜底 100。
        /// 进入全屏前临时重置为 100，使 mstscax 正确布局连接栏，随后恢复所选档位。
        /// Ctrl+Alt+Enter 可退出全屏。</summary>
        private int BasicZoomPercent()
        {
            string z = _vm.SelectedZoom;
            if (string.IsNullOrEmpty(z) || z == Properties.Resources.ConsoleWindow_ZoomAuto)
                return AutoZoomPercent();
            return int.TryParse(z.TrimEnd('%', ' '), out int p) ? ClampZoom(p) : 100;
        }

        // 自动缩放选择能完整放入工作区的最大档位，不逐档修改 UI。
        // 结果取自 ZoomOptions；分辨率未知时使用 100，最小档仍超出时使用 25。
        private static readonly int[] AutoZoomCandidates = { 500, 400, 300, 200, 150, 125, 100, 75, 50, 25 };
        private int AutoZoomPercent()
        {
            int vmW = _vm.CurrentWidth, vmH = _vm.CurrentHeight;
            if (vmW <= 0 || vmH <= 0) return 100;
            var src = PresentationSource.FromVisual(this);
            double dpiX = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            double dpiY = src?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
            var wa = SystemParameters.WorkArea;   // 工作区(DIP)，即时读、不触发布局
            var overhead = GetWindowOverhead();
            double availableW = Math.Max(1, wa.Width - overhead.Width);
            double availableH = Math.Max(1, wa.Height - overhead.Height);
            foreach (int p in AutoZoomCandidates)
            {
                double winW = vmW * (p / 100.0) / dpiX;
                double winH = vmH * (p / 100.0) / dpiY;
                if (winW <= availableW && winH <= availableH) return p;
            }
            return 25;
        }

        private static int ClampZoom(int pct) => Math.Max(25, Math.Min(500, pct));   // 实测 mstscax 支持 >200，上限放到 500

        /// <summary>增强会话进入时：按照 ConsoleResizeBorder 统一设置画面边宽——
        /// 画面分辨率保持不变（避免来宾端把非标准分辨率吸附回标准值），靠窗口比画面大一圈来露出可抓取的缩放边。</summary>
        private void EnsureEnhancedResizeBorder()
        {
            if (this.WindowState == WindowState.Maximized) return;
            if (_vm.CurrentWidth <= 0 || _vm.CurrentHeight <= 0) return;
            var src = PresentationSource.FromVisual(this);
            if (src?.CompositionTarget == null) return;
            double dpiX = GetDpiScale(), dpiY = dpiX;   // Win32 取真实 DPI，避开 TransformToDevice 首帧滞后成 100%
            var border = EnhancedResizeInsets;
            // Window 到 RdpArea 之间的标题栏/DWM/WPF 外壳使用当前平台的实际测量值，不假定固定为 42px/0px。
            SetWindowForRdpArea(
                _vm.CurrentWidth / dpiX + border.Left + border.Right,
                _vm.CurrentHeight / dpiY + border.Top + border.Bottom);
        }

        /// <summary>当前窗口尺寸中不属于 RdpArea 的部分（标题栏、DWM/WPF 边框等，单位 DIP）。</summary>
        private Size GetWindowOverhead()
        {
            if (this.ActualWidth > 0 && this.ActualHeight > 0
                && RdpArea.ActualWidth > 0 && RdpArea.ActualHeight > 0)
            {
                return new Size(
                    Math.Max(0, this.ActualWidth - RdpArea.ActualWidth),
                    Math.Max(0, this.ActualHeight - RdpArea.ActualHeight));
            }

            // 首次布局完成后再使用远端尺寸校正。
            if (_vm.IsFullScreen) return new Size(0, 0);
            return IsVerticalToolbar ? new Size(SideBarWidth, 0) : new Size(0, TitleBarHeight);
        }

        /// <summary>按 RdpArea 的目标尺寸反推窗口尺寸，自动适配不同系统上的窗口外壳宽度。</summary>
        private void SetWindowForRdpArea(double targetWidth, double targetHeight)
        {
            var overhead = GetWindowOverhead();
            double width = targetWidth + overhead.Width, height = targetHeight + overhead.Height;
            if (TryGetMonitorWorkArea(out var workArea))
            {
                double dpi = GetDpiScale();
                double availableWidth = workArea.Width / dpi, availableHeight = workArea.Height / dpi;
                MinWidth = Math.Min(_minimumWindowWidth, availableWidth);
                MinHeight = Math.Min(_minimumWindowHeight, availableHeight);
                width = Math.Min(width, availableWidth);
                height = Math.Min(height, availableHeight);
            }
            this.Width = width;
            this.Height = height;
            QueueWindowBoundsCheck();
        }

        // Reactivating an existing console must also recover an inaccessible side toolbar.
        public void RestoreIntoView()
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            EnsureWindowInWorkArea();
            QueueWindowBoundsCheck();
        }

        private bool TryGetMonitorWorkArea(out System.Drawing.Rectangle area)
        {
            area = default;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return false;
            var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return false;
            area = System.Drawing.Rectangle.FromLTRB(info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom);
            return area.Width > 0 && area.Height > 0;
        }

        private void QueueWindowBoundsCheck()
        {
            if (_closing || _boundsCheckQueued || _vm.IsFullScreen || WindowState != WindowState.Normal) return;
            _boundsCheckQueued = true;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() =>
            {
                _boundsCheckQueued = false;
                EnsureWindowInWorkArea();
            }));
        }

        private void EnsureWindowInWorkArea()
        {
            if (_closing || _applyingWindowBounds || _userResizing || _vm.IsFullScreen || WindowState != WindowState.Normal) return;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (!GetWindowRect(hwnd, out RECT rect) || !TryGetMonitorWorkArea(out var workArea)) return;
            var current = System.Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            var target = ConsoleWindowBounds.Constrain(current, workArea);
            if (target == current) return;
            _applyingWindowBounds = true;
            try
            {
                double dpi = GetDpiScale();
                MinWidth = Math.Min(_minimumWindowWidth, workArea.Width / dpi);
                MinHeight = Math.Min(_minimumWindowHeight, workArea.Height / dpi);
                Width = target.Width / dpi;
                Height = target.Height / dpi;
                // Keep physical monitor coordinates out of WPF's virtualized Left/Top space.
                // This remains correct on monitors with different DPI and negative origins.
                if (SetWindowPos(hwnd, IntPtr.Zero, target.Left, target.Top, target.Width, target.Height, 0x0014))
                    AutoConnectLog.Write($"Console window recovered into work area: {_vm.VmName}; {target}; toolbar={_toolbarPosition}");
            }
            finally { _applyingWindowBounds = false; }
            if (!_explicitResolution.HasValue) QueueDisplayFit();
        }

        // Native RDP covers WPF hit testing. Only the edge occupied by the toolbar needs no inset.
        private Thickness EnhancedResizeInsets => new(
            _toolbarPosition == "Left" ? 0 : ConsoleResizeBorder,
            _toolbarPosition == "Top" ? 0 : ConsoleResizeBorder,
            _toolbarPosition == "Right" ? 0 : ConsoleResizeBorder,
            _toolbarPosition == "Bottom" ? 0 : ConsoleResizeBorder);

        private Size GetRdpContentSize(Thickness border) => new(
            Math.Max(0, RdpArea.ActualWidth - border.Left - border.Right),
            Math.Max(0, RdpArea.ActualHeight - border.Top - border.Bottom));

        private bool TryGetEnhancedViewport(out int px, out int py)
        {
            px = py = 0;
            if (WindowState == WindowState.Minimized) return false;
            var src = PresentationSource.FromVisual(this);
            if (src?.CompositionTarget == null) return false;
            double dpiX = GetDpiScale(), dpiY = dpiX;   // Win32 取真实 DPI，避开 TransformToDevice 首帧滞后成 100%
            // 最大化和全屏时铺满画面，普通窗口使用与原生承载区相同的可拖动边。
            bool filled = _vm.IsFullScreen || this.WindowState == WindowState.Maximized;
            var content = GetRdpContentSize(filled ? new Thickness(0) : EnhancedResizeInsets);
            px = (int)Math.Floor(content.Width * dpiX);
            py = (int)Math.Floor(content.Height * dpiY);
            return px >= 200 && py >= 200;
        }

        // ── CAD / 关闭 ──────────────────────────────────────────────────────
        private void OnSendCadRequested(object? sender, EventArgs e)
        {
            // CAD 按钮仅基本会话显示（增强会话 RDP 无法程序化发 SAS、按钮已隐藏）→ 这里只走基本会话的 WMI 硬件键盘。
            _ = VmInputService.SendCtrlAltDelAsync(_vm.VmId);
        }

        private void OnConsolePickerClick(object sender, RoutedEventArgs e)
        {
            // Keyboard/UIA activation also raises Click. Keep the overflow host alive
            // while DropDownButton opens its nested menu; leaf actions still close it.
            e.Handled = true;
        }

        private void OnConsoleToolbarIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            // Popups have their own HWND; explicitly close overflow when entering fullscreen.
            if (sender is System.Windows.Controls.ToolBar toolbar && !toolbar.IsVisible)
                toolbar.IsOverflowOpen = false;
        }

        // 标题栏虚拟机名称：文字会接住鼠标，需显式 DragMove 才能拖窗口（穿透在 ui:TitleBar 里拖不动，对齐 1.4.3）。
        private void OnHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (e.ClickCount == 2) OnMaximizeClick(sender, e);
            else this.DragMove();
        }

        // 三重限定只吞"关闭中、Window 抛的 VerifyNotClosing/InternalClose"这一冗余关闭异常，不误伤其它。
        private void OnDispatcherUnhandledException(object? sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            var site = e.Exception.TargetSite;
            if (_closing
                && e.Exception is InvalidOperationException
                && site?.DeclaringType == typeof(System.Windows.Window)
                && (site?.Name == "VerifyNotClosing" || site?.Name == "InternalClose"))
            {
                e.Handled = true;
            }
        }

        private bool _rdpTornDown;   // OnClosing 与 OnClosed 共用的幂等保护。

        // 在 OnClosing(窗口销毁前、UI 线程仍能泵消息)拆除 RdpHost；拖到 OnClosed(WmDestroy 期)再 Dispose mstscax
        // 会因 InPlaceDeactivate 泵不到消息而死锁。细节见 RdpClientHost.ShutdownAndDispose。
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            if (e.Cancel || _rdpTornDown) return;
            // 分辨率偏好已在用户从下拉框明确选择时保存；关闭时不采信来宾回报值，
            // 避免登录界面的固定分辨率或来宾拒绝请求后再次污染偏好。
            _rdpTornDown = true;
            _closing = true;            // 抑制断开后的自动重连
            ResetEnhancedResolution();
            RdpHost.ShutdownAndDispose();
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            _closing = true;
            AutoConnectOptions.Saved -= OnConsoleSettingsSaved;
            _toolbarSettingsWatcher?.Dispose();
            _toolbarAppearanceTimer.Stop();
            ResetEnhancedResolution();
            if (!_rdpTornDown) { _rdpTornDown = true; RdpHost.ShutdownAndDispose(); }
            _vm.SendCadRequested -= OnSendCadRequested;
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.Polled -= OnVmPolled;
            _vm.Dispose();
            _displayResizeTimer.Tick -= OnDisplayResizeTick;

            // 延到 idle 再摘钩：兜住关闭 Invoke 排在 OnClosed 之后才跑的时序，之后解绑不泄漏本窗口。
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                new Action(() => Dispatcher.UnhandledException -= OnDispatcherUnhandledException));
        }

        // ── WndProc：WM_GETMINMAXINFO（全屏铺满整个显示器）+ WM_EXITSIZEMOVE（拖动结束 → 增强会话协商分辨率）──
        private const int WM_GETMINMAXINFO = 0x0024;
        private const int WM_NCCALCSIZE = 0x0083;
        private const int WM_NCHITTEST = 0x0084;
        private const int HTCLIENT = 1;
        private const int HTCAPTION = 2;
        private const int HTTOPLEFT = 13;
        private const int HTTOPRIGHT = 14;
        private const int HTBOTTOMLEFT = 16;
        private const int HTBOTTOMRIGHT = 17;
        private const int WM_ENTERSIZEMOVE = 0x0231;
        private const int WM_EXITSIZEMOVE = 0x0232;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_SETTINGCHANGE = 0x001A;
        private const int MONITOR_DEFAULTTONEAREST = 0x00000002;
        private const int DWMWA_BORDER_COLOR = 34;          // Win11：窗口边框颜色（全屏置 None 去白边）
        private const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;   // 不画边框
        private const uint DWMWA_COLOR_DEFAULT = 0xFFFFFFFF;

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_DISPLAYCHANGE || (msg == WM_SETTINGCHANGE && wParam.ToInt64() == 0x002F))
                QueueWindowBoundsCheck();
            if (msg == WM_NCHITTEST && _vm.IsFullScreen)
            {
                handled = true;
                return (IntPtr)HTCLIENT;   // 全屏：整窗算客户区，屏蔽缩放边 → 四周不可拖（TitleBar 全屏折叠、不竞争，本钩子结果即生效）
            }
            if (msg == WM_GETMINMAXINFO && _isFullScreen)
            {
                IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                if (monitor != IntPtr.Zero)
                {
                    var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                    if (GetMonitorInfo(monitor, ref mi))
                    {
                        // 最大化窗口客户区会被系统按边框(SM_CXSIZEFRAME+SM_CXPADDEDBORDER)内缩 ~8px/边，
                        // 致 RdpArea 比显示器小一圈、画面被 SmartSizing 缩糊/留缝。把窗口外扩这一圈、左上角负偏移 →
                        // 边框落到屏外、客户区正好=整显示器。
                        int fx = GetSystemMetrics(SM_CXSIZEFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER);
                        int fy = GetSystemMetrics(SM_CYSIZEFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER);
                        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                        mmi.ptMaxPosition.X = -fx;
                        mmi.ptMaxPosition.Y = -fy;
                        mmi.ptMaxSize.X = (mi.rcMonitor.Right - mi.rcMonitor.Left) + 2 * fx;   // 整个显示器 + 两边边框
                        mmi.ptMaxSize.Y = (mi.rcMonitor.Bottom - mi.rcMonitor.Top) + 2 * fy;
                        Marshal.StructureToPtr(mmi, lParam, true);
                        handled = true;
                    }
                }
            }
            else if (msg == WM_ENTERSIZEMOVE)
            {
                _userResizing = true;    // 用户开始移动或改大小：期间不在 SizeChanged 协商
                if (GetWindowRect(hwnd, out RECT startRect))
                {
                    _moveSizeStartWidth = startRect.Right - startRect.Left;
                    _moveSizeStartHeight = startRect.Bottom - startRect.Top;
                }
                else
                {
                    _moveSizeStartWidth = _moveSizeStartHeight = 0;
                }
                _windowFollowsResolution = false;   // 拖动发起的协商不让窗口跟随(用户在掌控窗口尺寸)
            }
            else if (msg == WM_EXITSIZEMOVE)
            {
                _userResizing = false;
                QueueWindowBoundsCheck();
                bool sizeChanged = GetWindowRect(hwnd, out RECT endRect)
                    && (_moveSizeStartWidth <= 0
                        || endRect.Right - endRect.Left != _moveSizeStartWidth
                        || endRect.Bottom - endRect.Top != _moveSizeStartHeight);
                if (sizeChanged && _vm.IsEnhancedMode && !_vm.IsFullScreen)
                    QueueDisplayFit();   // 只有真的拖边改大小才协商；拖标题栏移动窗口不改变分辨率
                _moveSizeStartWidth = _moveSizeStartHeight = 0;
            }
            return IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO { public POINT ptReserved; public POINT ptMaxSize; public POINT ptMaxPosition; public POINT ptMinTrackSize; public POINT ptMaxTrackSize; }
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public int dwFlags; }

        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int dwFlags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
        private const int SM_CXSIZEFRAME = 32, SM_CYSIZEFRAME = 33, SM_CXPADDEDBORDER = 92;   // 最大化全屏纠正客户区内缩用
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);   // 顶边缩放命中测试取窗口顶坐标
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref uint value, int size);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

        // GetDpiForWindow 可在首帧取得窗口所在显示器的 DPI，避免 WPF 转换矩阵尚未更新。
        private double GetDpiScale()
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    uint dpi = GetDpiForWindow(hwnd);
                    if (dpi >= 48) return dpi / 96.0;
                }
            }
            catch { }
            var src = PresentationSource.FromVisual(this);
            return src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        }
    }
}

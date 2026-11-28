using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Notifier
{
    /// <summary>
    /// 控制中心：系统音量 / 亮度 + SMTC 媒体控制。
    /// 设置项已迁出到独立的 PreferencesWindow（托盘「设置」打开），这里保持原功能定位。
    /// </summary>
    public partial class SettingWindow : Window
    {
        public event Action<bool>? ReportFocusState;
        public event Action? WindowClosed;

        internal bool _isClosing;
        private bool _allowDeactivate;

        /// <summary>应用退出时置 true，允许窗口真正关闭（否则一律只隐藏）。</summary>
        internal bool _allowRealClose;
        private bool _reallyClosed;

        /// <summary>窗口是否已被真正销毁（复用模式下通常始终为 false）。</summary>
        public bool IsReallyClosed => _reallyClosed;

        /// <summary>面板是否处于显示状态。隐藏时不再刷新 UI、不再轮询系统音量。</summary>
        // 初值必须是"未显示"：OnAppShown 用 wasHidden 判断是否需要播入场动画。
        private bool _visible;

        // 启动后的空闲预热状态：预热期间 Show/Hide 不播动画、不参与焦点判定
        private bool _warmup;
        private bool _warmedUp;

        // 复用进程内共享实例：避免每次打开面板都重建 NAudio 音频端点（枚举设备 + COM 初始化）
        private SystemSettingsManager _settings => SystemSettingsManager.Shared;
        private bool _isInitializing;

        // 滑块拖动的去抖：亮度走 WMI、音量走音频端点，都是毫秒级的同步调用，
        // 拖动时每变一个像素就调一次会让 UI 明显掉帧，这里合并成"停下 100ms 后应用最新值"。
        private CancellationTokenSource? _volumeDebounce;
        private CancellationTokenSource? _brightnessDebounce;
        private float _pendingVolume;
        private int _pendingBrightness;

        public SettingWindow()
        {
            InitializeComponent();
            SetupRootTransform();
            PlayPauseIcon.Text = "\u25B6";

            try
            {
                if (App.setting != null && !double.IsNaN(App.setting.opacity))
                    Opacity = App.setting.opacity;
            }
            catch { }

            // 阴影默认与原来 XAML 中的 "#00000040" 一致，但改为从设置读取，可被改色控制
            ApplyAppearance();

            LoadCurrentSettings();
            this.Opened += OnFirstLoaded;

            if (App.setting != null)
                App.setting.SettingChanged += OnSettingChangedExternal;
            ThemeManager.ThemeChanged += OnThemeChanged;

            this.Closed += (_, __) =>
            {
                if (App.setting != null)
                    App.setting.SettingChanged -= OnSettingChangedExternal;
                ThemeManager.ThemeChanged -= OnThemeChanged;
            };

            // 兜底：窗口若没走 RequestClose 路径（被系统或其它途径关闭），
            // 也要释放 SMTC 订阅并通知 App 做收尾，否则面板状态永远停留在"已打开"。
            this.Closed += (_, __) =>
            {
                _reallyClosed = true;
                _visible = false;
                try { SystemSettingsManager.Shared.VolumeChanged -= OnSystemVolumeChanged; } catch { }
                try { SystemSettingsManager.Shared.SetVolumeMonitoring(false); } catch { }

                if (_isClosing) return;
                _isClosing = true;
                CleanupSMTC();
                WindowClosed?.Invoke();
            };

            // 系统音量被别的程序改动时同步滑块（回调在音频 STA 线程，内部会切回 UI 线程）
            try { SystemSettingsManager.Shared.VolumeChanged += OnSystemVolumeChanged; } catch { }

            // 面板改为"收起"而不是"销毁"：Alt+F4 / 失焦关闭都只是隐藏，
            // 下次点托盘直接 Show，不用再重建控件树、重新初始化 SMTC。
            this.Closing += (_, e) =>
            {
                if (_allowRealClose || App.IsExiting)
                {
                    _reallyClosed = true;
                    return;
                }

                e.Cancel = true;
                _ = RequestCloseAsync();
            };

            this.Activated += (_, __) =>
            {
                if (_allowDeactivate)
                    ReportFocusState?.Invoke(true);
            };
            this.Deactivated += (_, __) =>
            {
                if (!_allowDeactivate) return;
                Dispatcher.UIThread.Post(() => ReportFocusState?.Invoke(false));
            };
        }

        /// <summary>阴影 / 圆角 / 动画时长沿用设置（控制中心外观本身保持原样）。</summary>
        private void ApplyAppearance()
        {
            try
            {
                var s = App.setting;
                if (s == null || OuterBorder == null) return;

                OuterBorder.BoxShadow = ThemeManager.BuildPopupShadow(s.PopupShadowHex, 24, 0);

                _showDurationMs = Math.Max(0, s.PanelEnterMs);
                _hideDurationMs = Math.Max(0, s.PanelExitMs);
                _slideFromX = s.PanelSlideX;

                if (!double.IsNaN(s.opacity))
                    Opacity = s.opacity;
            }
            catch { }
        }

        private void OnSettingChangedExternal(Settings_Manager.SettingType type)
        {
            if (type == Settings_Manager.SettingType.Theme ||
                type == Settings_Manager.SettingType.Animation ||
                type == Settings_Manager.SettingType.Opacity ||
                type == Settings_Manager.SettingType.Reset)
            {
                ApplyAppearance();
            }
        }

        private void OnThemeChanged() => ApplyAppearance();

        private void LoadCurrentSettings()
        {
            _isInitializing = true;
            try
            {
                float vol = _settings.GetSystemVolume();
                // -1 表示音频端点还没就绪（STA 线程还在初始化）。
                // 旧实现会把 0 直接写进滑块，于是面板一打开音量就"跳到 0"，
                // 等端点就绪再跳回来 —— 现在这种情况保持滑块原值。
                if (vol >= 0)
                    VolumeSlider.Value = vol * 100.0;

                // 亮度读取（硬件路径要走一次 WMI 查询，几十毫秒）放后台，不拖慢窗口弹出动画
                _ = Task.Run(() =>
                {
                    int brightnessPercent;
                    if (_settings.BrightnessCapability == BrightnessCapability.Hardware)
                    {
                        brightnessPercent = _settings.GetScreenBrightness();
                    }
                    else
                    {
                        int sim = _settings.GetSimulatedBrightness();
                        brightnessPercent = sim >= 0 ? sim : 100;
                    }

                    var value = Math.Clamp(brightnessPercent, 0, 100);
                    Dispatcher.UIThread.Post(() =>
                    {
                        _isInitializing = true;
                        BrightnessSlider.Value = value;
                        _isInitializing = false;
                    });
                });
            }
            finally
            {
                _isInitializing = false;
            }
        }

        private bool _interactionWired;

        /// <summary>事件订阅与 SMTC 初始化只做一次；首次显示或预热阶段都可以调用。</summary>
        private void WireInteractionOnce()
        {
            if (_interactionWired) return;
            _interactionWired = true;

            VolumeSlider.ValueChanged += (_, _) => ScheduleVolumeApply();
            BrightnessSlider.ValueChanged += (_, _) => ScheduleBrightnessApply();

            InitializeSMTC();
            BtnPrevious.Click += OnPreviousClicked;
            BtnPlayPause.Click += OnPlayPauseClicked;
            BtnNext.Click += OnNextClicked;
        }

        private void OnFirstLoaded(object? sender, EventArgs e)
        {
            // 预热阶段：只把事件和 SMTC 接好，不播动画、不抢焦点
            if (_warmup)
            {
                _allowDeactivate = false;
                WireInteractionOnce();
                return;
            }

            // 入场动画统一由 OnAppShown 负责（它会在 Show() 之前摆好起始态）。
            // 这里以前也播一遍，导致 Opened 和 OnAppShown 各滑一次 —— 看起来像播了两遍。
            PositionWindow();
            _allowDeactivate = true;
            WireInteractionOnce();
        }

        private void ScheduleVolumeApply()
        {
            if (_isInitializing) return;

            _pendingVolume = (float)(VolumeSlider.Value / 100.0);
            Debounce(ref _volumeDebounce, 80, () => _settings.SetSystemVolume(_pendingVolume));
        }

        private void ScheduleBrightnessApply()
        {
            if (_isInitializing) return;

            _pendingBrightness = (int)Math.Clamp(BrightnessSlider.Value, 0, 100);
            Debounce(ref _brightnessDebounce, 120, ApplyPendingBrightness);
        }

        private void ApplyPendingBrightness()
        {
            int percent = _pendingBrightness;
            if (_settings.BrightnessCapability == BrightnessCapability.Hardware)
            {
                _settings.TrySetScreenBrightness(percent);
            }
            else
            {
                _settings.SetSimulatedBrightness(Math.Max(5, percent));
            }
        }

        /// <summary>合并短时间内的连续调用，只执行最后一次（尾部去抖）。</summary>
        private static void Debounce(ref CancellationTokenSource? cts, int delayMs, Action action)
        {
            // 先取消上一轮，再替换。旧的 CTS 在取消后即可释放。
            var previous = cts;
            var source = new CancellationTokenSource();
            cts = source;
            var token = source.Token;

            if (previous != null)
            {
                try { previous.Cancel(); } catch { }
            }

            _ = Task.Run(async () =>
            {
                try { await Task.Delay(delayMs, token); }
                catch
                {
                    // 被后一轮取代（取消/释放）就静默退出
                    return;
                }

                if (token.IsCancellationRequested) return;

                try { action(); }
                catch (Exception ex) { Logger.Error("应用设置失败", ex); }
            });
        }

        /// <summary>系统音量/静音被外部改变（音频 STA 线程回调）。</summary>
        private void OnSystemVolumeChanged(float volume, bool muted)
        {
            if (volume < 0) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (!_visible) return;

                try
                {
                    // 抑制回环：程序化改滑块不该再触发一次写音量
                    _isInitializing = true;
                    VolumeSlider.Value = volume * 100.0;
                }
                catch { }
                finally
                {
                    _isInitializing = false;
                }
            });
        }

        /// <summary>面板重新显示：恢复刷新、打开系统音量轮询。</summary>
        /// <param name="animationDelayMs">延迟多少毫秒再开始滑入（用于两个面板错峰）。</param>
        public void OnAppShown(int animationDelayMs = 0)
        {
            bool wasHidden = !_visible;
            _visible = true;
            _allowDeactivate = true;

            try { SystemSettingsManager.Shared.SetVolumeMonitoring(true); } catch { }

            // 复用实例后不会再触发"第一次"显示，入场动画在这里统一负责
            if (wasHidden)
            {
                // 顺序：先摆起始状态 → 再 Show → 再读数据 → 最后启动动画。
                // App 以前先 Show 再调这里，窗口会先以"上一次的终态"露一帧再跳回起点重播，
                // 看起来就是入场动画播了两遍。
                RootGrid.Opacity = 0;
                _rootTranslate.X = _slideFromX;

                if (!IsVisible) Show();
                // Show 之后再定位：启动预热也可能 Show 一次并把窗口摆到屏幕外
                try { PositionWindow(); } catch { }

                // 音量/亮度读取放在动画之前完成；SMTC 的异步刷新则等动画结束，
                // 避免媒体信息更新和滑入动画抢同一帧。
                try { LoadCurrentSettings(); } catch { }

                _ = PlayShowAsync(animationDelayMs);
            }
        }

        private async Task PlayShowAsync(int delayMs)
        {
            if (delayMs > 0)
                await Task.Delay(delayMs);

            if (_isClosing || !_visible) return;

            await UiTween.WaitForNextFrameAsync(this);

            if (_isClosing || !_visible) return;
            await AnimateShowAsync();

            if (_isClosing || !_visible) return;
            // 收起期间媒体信息/会话可能已经变了，动画结束后补一次刷新
            try { RefreshMediaNow(); } catch { }
        }

        /// <summary>
        /// 启动空闲时预热控制中心：提前完成 XAML 解析、控件树构建和窗口表面创建，
        /// 让第一次点托盘时的滑入动画不再被这些一次性工作拖慢。
        /// </summary>
        internal async void WarmUp()
        {
            if (_warmedUp || _isClosing || IsVisible) return;
            _warmedUp = true;
            _warmup = true;

            try
            {
                Opacity = 0;
                Position = new PixelPoint(-32000, -32000);
                Show();
            }
            catch
            {
                _warmup = false;
                return;
            }

            // 留出两帧让合成器建好表面，再隐藏（Background 优先级可能长期不执行）
            try { await Task.Delay(80); } catch { }
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    try
                    {
                        // 预热期间用户已经点开了面板：交给 OnAppShown 的动画接管，不要再隐藏
                        if (_allowDeactivate) return;
                        Hide();
                        OnAppHidden();
                    }
                    finally
                    {
                        _warmup = false;
                        try
                        {
                            var target = App.setting?.opacity ?? 1;
                            Opacity = double.IsNaN(target) ? 1 : target;
                        }
                        catch { Opacity = 1; }
                    }
                });
            }
            catch
            {
                _warmup = false;
            }
        }

        /// <summary>面板收起：停止一切后台刷新，常驻开销归零。</summary>
        public void OnAppHidden()
        {
            _visible = false;
            try { SystemSettingsManager.Shared.SetVolumeMonitoring(false); } catch { }
        }

        internal void RequestClose()
        {
            if (_isClosing) return;
            _isClosing = true;
            _ = RequestCloseAsync();
        }

        private void SafeClose()
        {
            // 隐藏而不是 Close：控件树、SMTC 订阅、音量轮询全部保留，
            // 下次打开是"唤醒"而不是"重建"。
            _visible = false;
            try { SystemSettingsManager.Shared.SetVolumeMonitoring(false); } catch { }
            WindowClosed?.Invoke();
            Hide();
        }

        private async Task RequestCloseAsync()
        {
            try { await AnimateHideAsync(); } catch { }
            finally
            {
                SafeClose();
                _isClosing = false;
            }
        }

        // ===== 面板进出场动画参数 =====
        // 时间驱动替换"固定帧数 + Task.Delay"，时长与位移从设置读取并缓存成字段。
        private double _slideFromX = -420;
        private int _showDurationMs = 240;
        private int _hideDurationMs = 200;

        // 只保留位移，去掉 0.97 → 1 的缩放：
        // 缩放会让文字/图标每帧重新栅格化，是透明窗口滑入卡顿的主要来源。
        private readonly TranslateTransform _rootTranslate = new();

        private void SetupRootTransform()
        {
            try
            {
                RootGrid.RenderTransform = _rootTranslate;
                RootGrid.RenderTransformOrigin = new RelativePoint(0, 0.5, RelativeUnit.Relative);
            }
            catch { }
        }

        private Task AnimateShowAsync()
        {
            try
            {
                return UiTween.RunAsync(_showDurationMs, t =>
                {
                    double e = Easing.OutCubic(t);

                    RootGrid.Opacity = Math.Min(1, Easing.OutQuad(t / 0.7));
                    _rootTranslate.X = _slideFromX * (1 - e);
                }, this);
            }
            catch
            {
                RootGrid.Opacity = 1;
                _rootTranslate.X = 0;
                return Task.CompletedTask;
            }
        }

        private Task AnimateHideAsync()
        {
            try
            {
                double fromOpacity = RootGrid.Opacity;
                double fromX = _rootTranslate.X;

                return UiTween.RunAsync(_hideDurationMs, t =>
                {
                    double e = Easing.InCubic(t);
                    RootGrid.Opacity = fromOpacity * (1 - Easing.InQuad(t));
                    _rootTranslate.X = fromX + (_slideFromX - fromX) * e;
                }, this);
            }
            catch
            {
                RootGrid.Opacity = 0;
                return Task.CompletedTask;
            }
        }

        private void PositionWindow()
        {
            var screen = Screens.Primary;
            if (screen == null) return;

            var workArea = screen.WorkingArea;
            var top = workArea.Y + (workArea.Height / 2) + 15;
            var left = workArea.X + 15;

            Position = new PixelPoint((int)Math.Round((double)left, 0, MidpointRounding.AwayFromZero), (int)Math.Round((double)top, 0, MidpointRounding.AwayFromZero));
        }
    }
}

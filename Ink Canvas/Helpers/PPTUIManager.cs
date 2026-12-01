using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Ink_Canvas.Helpers
{
    /// <summary>
    /// PPT UI管理器 - 统一管理PPT相关的UI更新和样式设置
    /// </summary>
    public class PPTUIManager
    {
        #region Properties
        public bool ShowPPTButton { get; set; } = true;
        public int PPTButtonsDisplayOption { get; set; } = 2222;
        public int PPTSButtonsOption { get; set; } = 221;
        public int PPTBButtonsOption { get; set; } = 121;
        public int PPTLSButtonPosition { get; set; } = 0;
        public int PPTRSButtonPosition { get; set; } = 0;
        public int PPTLBButtonPosition { get; set; } = 0;
        public int PPTRBButtonPosition { get; set; } = 0;
        public bool EnablePPTButtonPageClickable { get; set; } = true;

        // ── LTSC P1c 外观增强（2026-11-11）────────────────────────────
        public double PageNumberFontSize { get; set; } = 17;
        public double PageTotalFontSize { get; set; } = 10;
        public bool NavBarAutoHide { get; set; } = false;
        public double NavBarAutoHideDelaySeconds { get; set; } = 3.0;
        public double NavBarAutoHideOpacity { get; set; } = 0.08;
        public bool ButtonPressFeedback { get; set; } = true;
        public double ButtonPressFeedbackOpacity { get; set; } = 0.35;

        /// <summary>
        /// 外观设置变化通知。设置页改完立刻触发，让主窗口重新读配置并下发到四条导航栏。
        /// 没有这条的话，改完要等下一次进入放映才看得到效果——用户会以为没生效。
        /// </summary>
        public static event Action AppearanceChanged;

        /// <summary>设置页调用：声明外观已变，请主窗口立刻刷新。</summary>
        public static void NotifyAppearanceChanged()
        {
            try { AppearanceChanged?.Invoke(); }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"通知翻页栏外观变化失败: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        /// <summary>
        /// 按「使用全局设置」把四条翻页栏的有效值解析进本管理器的字段。
        ///
        /// LTSC（2026-12-01）：这个解析原来只存在于 MW_Settings.UpdatePPTUIManagerSettings()，
        /// 而那个方法全仓只有两个调用点，都在设置页的处理器里，且守卫是
        /// `if (_pptUIManager != null && IsInPPTPresentationMode)` —— 不在放映就不执行。
        /// **进放映这条路从来没人调它。**
        ///
        /// 于是默认 PPTxxUseGlobalSettings = true 的用户，改「全局透明度/位置/缩放」时：
        ///   · 预览窗口对（PPTPageFlipPreviewOverlayWindow 自己有正确的全局展开）
        ///   · 实际翻页栏不对（读到的是位置自己的原始字段，停在旧值）
        /// 班测感受就是「设置改了、预览也变了，放映时却没变」。
        ///
        /// 现在收敛成单点：进放映前、设置页改完，都先过这里。
        /// 让「有效值」只有一个来源，而不是两处各算一遍。
        /// </summary>
        public void ResolveAppearanceFromSettings()
        {
            try
            {
                var ppt = MainWindow.Settings?.PowerPointSettings;
                if (ppt == null) return;

                // 偏移按位置类型区分：侧边用全局侧边偏移，底部用全局底部偏移。
                PPTLSButtonPosition = ppt.PPTLSUseGlobalSettings ? ppt.PPTGlobalSideButtonPosition : ppt.PPTLSButtonPosition;
                PPTRSButtonPosition = ppt.PPTRSUseGlobalSettings ? ppt.PPTGlobalSideButtonPosition : ppt.PPTRSButtonPosition;
                PPTLBButtonPosition = ppt.PPTLBUseGlobalSettings ? ppt.PPTGlobalBottomButtonPosition : ppt.PPTLBButtonPosition;
                PPTRBButtonPosition = ppt.PPTRBUseGlobalSettings ? ppt.PPTGlobalBottomButtonPosition : ppt.PPTRBButtonPosition;

                PPTLSButtonOpacity = ppt.PPTLSUseGlobalSettings ? ppt.PPTGlobalButtonOpacity : ppt.PPTLSButtonOpacity;
                PPTRSButtonOpacity = ppt.PPTRSUseGlobalSettings ? ppt.PPTGlobalButtonOpacity : ppt.PPTRSButtonOpacity;
                PPTLBButtonOpacity = ppt.PPTLBUseGlobalSettings ? ppt.PPTGlobalButtonOpacity : ppt.PPTLBButtonOpacity;
                PPTRBButtonOpacity = ppt.PPTRBUseGlobalSettings ? ppt.PPTGlobalButtonOpacity : ppt.PPTRBButtonOpacity;

                PPTLSButtonScale = ppt.PPTLSUseGlobalSettings ? ppt.PPTNavBarScale : ppt.PPTLSButtonScale;
                PPTRSButtonScale = ppt.PPTRSUseGlobalSettings ? ppt.PPTNavBarScale : ppt.PPTRSButtonScale;
                PPTLBButtonScale = ppt.PPTLBUseGlobalSettings ? ppt.PPTNavBarScale : ppt.PPTLBButtonScale;
                PPTRBButtonScale = ppt.PPTRBUseGlobalSettings ? ppt.PPTNavBarScale : ppt.PPTRBButtonScale;

                PPTNavBarScale = ppt.PPTNavBarScale;

                // 显示页码：跟随全局时用全局值覆盖位置字段，
                // 保证下游（SetPageButtonVisibility）读哪个都不会拿到过期值。
                if (ppt.PPTLSUseGlobalSettings) ppt.PPTLSShowPageNumber = ppt.PPTGlobalShowPageNumber;
                if (ppt.PPTRSUseGlobalSettings) ppt.PPTRSShowPageNumber = ppt.PPTGlobalShowPageNumber;
                if (ppt.PPTLBUseGlobalSettings) ppt.PPTLBShowPageNumber = ppt.PPTGlobalShowPageNumber;
                if (ppt.PPTRBUseGlobalSettings) ppt.PPTRBShowPageNumber = ppt.PPTGlobalShowPageNumber;

                // 显示选项：UseGlobalSettings 的位由 PPTGlobalButtonEnabled 决定。
                // display option 位序：0=LB, 1=RB, 2=LS, 3=RS。
                string str = ppt.PPTButtonsDisplayOption.ToString("D4");
                if (str.Length < 4) str = "2222";
                char[] c = str.ToCharArray();
                if (ppt.PPTLBUseGlobalSettings) c[0] = ppt.PPTGlobalButtonEnabled ? '2' : '1';
                if (ppt.PPTRBUseGlobalSettings) c[1] = ppt.PPTGlobalButtonEnabled ? '2' : '1';
                if (ppt.PPTLSUseGlobalSettings) c[2] = ppt.PPTGlobalButtonEnabled ? '2' : '1';
                if (ppt.PPTRSUseGlobalSettings) c[3] = ppt.PPTGlobalButtonEnabled ? '2' : '1';
                PPTButtonsDisplayOption = int.Parse(new string(c));
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"解析翻页栏全局设置失败: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        /// <summary>
        /// 把外观设置下发到四条导航栏。设置页改动后调用，放映开始时也调一次。
        /// </summary>
        public void ApplyAppearanceToAllBars()
        {
            // LTSC P5：这条路径有两个来源——
            //   ① 主窗口初始化 / 进入放映（本来就在 UI 线程）
            //   ② 设置页改完外观后通过静态事件 AppearanceChanged 回调（**设置窗口是独立线程**）
            // ② 会直接碰 WPF 元素，抛「调用线程无法访问此对象，因为另一个线程拥有该对象」。
            // 这里统一转回主窗口 UI 线程执行，两条来源都不用各自小心。
            if (!_dispatcher.CheckAccess())
            {
                _dispatcher.InvokeAsync(ApplyAppearanceToAllBars);
                return;
            }

            // 先解析全局/独立，再往控件上下发 —— 否则下发的是上一次的旧值。
            ResolveAppearanceFromSettings();

            var bars = new[]
            {
                _mainWindow.LeftBottomPanelForPPTNavigation,
                _mainWindow.RightBottomPanelForPPTNavigation,
                _mainWindow.LeftSidePanelForPPTNavigation,
                _mainWindow.RightSidePanelForPPTNavigation,
            };
            foreach (var bar in bars)
            {
                if (bar == null) continue;
                try
                {
                    bar.SetPageNumberFontSize(PageNumberFontSize, PageTotalFontSize);
                    bar.SetPressFeedback(ButtonPressFeedback, ButtonPressFeedbackOpacity);
                    bar.SetAutoHide(NavBarAutoHide, NavBarAutoHideDelaySeconds, NavBarAutoHideOpacity);
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"下发翻页栏外观设置失败: {ex.Message}", LogHelper.LogType.Warning);
                }
            }
        }
        public bool EnablePPTButtonLongPressPageTurn { get; set; } = true;
        public double PPTLSButtonOpacity { get; set; } = 0.5;
        public double PPTRSButtonOpacity { get; set; } = 0.5;
        public double PPTLBButtonOpacity { get; set; } = 0.5;
        public double PPTRBButtonOpacity { get; set; } = 0.5;
        public double PPTNavBarScale { get; set; } = 1.0;
        public double PPTLSButtonScale { get; set; } = 1.0;
        public double PPTRSButtonScale { get; set; } = 1.0;
        public double PPTLBButtonScale { get; set; } = 1.0;
        public double PPTRBButtonScale { get; set; } = 1.0;
        #endregion

        #region Private Fields
        private readonly MainWindow _mainWindow;
        private readonly Dispatcher _dispatcher;
        #endregion

        #region Constructor
        public PPTUIManager(MainWindow mainWindow)
        {
            _mainWindow = mainWindow ?? throw new ArgumentNullException(nameof(mainWindow));
            _dispatcher = _mainWindow.Dispatcher;
        }
        #endregion

        #region Public Methods
        /// <summary>
        /// 更新PPT连接状态UI
        /// </summary>
        public void UpdateConnectionStatus(bool isConnected)
        {
            _dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (isConnected)
                    {
                        _mainWindow.ArePPTControlsVisible = true;
                        // Old UI removed:                         _mainWindow.BtnPPTSlideShow.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        _mainWindow.ArePPTControlsVisible = false;
                        // Old UI removed:                         _mainWindow.BtnPPTSlideShow.Visibility = Visibility.Collapsed;
                        _mainWindow.IsInPPTPresentationMode = false;
                        _mainWindow.UpdateToolbarComponentVisibility();
                        HideAllNavigationPanels();
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"更新PPT连接状态UI失败: {ex}", LogHelper.LogType.Error);
                }
            });
        }

        /// <summary>
        /// 更新幻灯片放映状态UI
        /// </summary>
        public void UpdateSlideShowStatus(bool isInSlideShow, int currentSlide = 0, int totalSlides = 0)
        {
            _dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (isInSlideShow)
                    {
                        bool wasInSlideShow = _mainWindow.IsInPPTPresentationMode;

                        // Old UI removed:                         _mainWindow.BtnPPTSlideShow.Visibility = Visibility.Collapsed;
                        _mainWindow.IsInPPTPresentationMode = true;
                        _mainWindow.UpdateToolbarComponentVisibility();

                        // 同步页码到所有翻页条 + 兼容旧绑定的隐藏 placeholder
                        SetPageNumberOnAllBars(currentSlide, totalSlides);

                        UpdateNavigationPanelsVisibility();
                        UpdateNavigationButtonStyles();
                        _mainWindow.UpdatePPTQuickPanelVisibility();
                        if (!wasInSlideShow)
                        {
                            _mainWindow.ShowPPTModePromptNotification();
                        }
                        {
                            // LTSC D-17：进放映【无条件】铺满整屏。
                            //
                            // 原来这段被 IsEnableAvoidFullScreenHelper 闸着，那个开关默认关，
                            // 所以进放映时窗口根本不移动，一直停在启动时的 1050。
                            // 而放映时任务栏被隐藏、屏幕实际是 1080，于是底部露出 30px 空带，
                            // 翻页组件悬在那条空带上方 —— 就是用户看到的那条透明条。
                            //
                            // "避免全屏辅助" 和 "放映时铺满屏幕" 是两件事，不该共用一个开关。
                            AvoidFullScreenHelper.SetBoardMode(true);
                            _dispatcher.BeginInvoke(new Action(() =>
                            {
                                var bounds = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
                                //
                                // 上一轮我误用了 WorkingArea(1050)，结果放映时任务栏被隐藏、
                                // ICC 只铺到 1050，底下露出 30px 空带，翻页组件离屏幕底边悬空。
                                // 放映是独占全屏场景，任务栏不在，就必须铺满 1080。
                                // 非放映场景（桌面/白板）才用 WorkingArea，那条另算。
                                MainWindow.MoveWindow(new WindowInteropHelper(_mainWindow).Handle,
                                    bounds.X, bounds.Y, bounds.Width, bounds.Height, true);

                                // MoveWindow 触发的 WM_WINDOWPOSCHANGING + 重绘会打断面板的 ShowWithFadeIn 动画，
                                // 在窗口尺寸最终确定后重新评估一次翻页面板的可见性。
                                UpdateNavigationPanelsVisibility();
                                UpdateNavigationButtonStyles();
                            }), DispatcherPriority.ApplicationIdle);

                            _mainWindow.isFullScreenApplied = true; // 标记已应用全屏处理
                            // LTSC D-14：进放映后重新评估悬浮窗空闲淡出。
                            // 定时器只在条件满足时才启动，条件从「不满足→满足」这一刻
                            // 必须有人叫一声，否则表永远不走（这是第一版的 bug）。
                            _mainWindow.ReArmFloatingBarIdleFade();
                        }
                    }
                    else
                    {
                        // Old UI removed:                         _mainWindow.BtnPPTSlideShow.Visibility = Visibility.Visible;
                        _mainWindow.IsInPPTPresentationMode = false;
                        _mainWindow.UpdateToolbarComponentVisibility();
                        HideAllNavigationPanels();
                        _mainWindow.UpdatePPTQuickPanelVisibility();
                        if (MainWindow.Settings.Advanced.IsEnableAvoidFullScreenHelper)
                        {
                            // 恢复为非画板模式，重新启用全屏限制
                            AvoidFullScreenHelper.SetBoardMode(false);

                            _dispatcher.BeginInvoke(new Action(() =>
                            {
                                // 退出PPT放映模式，恢复到工作区域大小
                                var workingArea = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
                                MainWindow.MoveWindow(new WindowInteropHelper(_mainWindow).Handle,
                                    workingArea.X, workingArea.Y,
                                    workingArea.Width, workingArea.Height, true);
                            }), DispatcherPriority.ApplicationIdle);

                            _mainWindow.isFullScreenApplied = false; // 标记全屏处理已还原
                            // LTSC D-14：退出放映后条件不再满足，恢复清晰并停表
                            _mainWindow.ReArmFloatingBarIdleFade();
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"更新幻灯片放映状态UI失败: {ex}", LogHelper.LogType.Error);
                }
            });
        }

        /// <summary>
        /// 更新当前页码显示
        /// </summary>
        public void UpdateCurrentSlideNumber(int currentSlide, int totalSlides)
        {
            _dispatcher.InvokeAsync(() =>
            {
                try
                {
                    SetPageNumberOnAllBars(currentSlide, totalSlides);
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"更新页码显示失败: {ex}", LogHelper.LogType.Error);
                }
            });
        }

        private void SetPageNumberOnAllBars(int currentSlide, int totalSlides)
        {
            var bars = new[]
            {
                _mainWindow.LeftBottomPanelForPPTNavigation,
                _mainWindow.RightBottomPanelForPPTNavigation,
                _mainWindow.LeftSidePanelForPPTNavigation,
                _mainWindow.RightSidePanelForPPTNavigation,
            };
            foreach (var bar in bars)
            {
                if (bar == null) continue;
                bar.CurrentSlide = currentSlide;
                bar.TotalSlides = totalSlides;
            }
            // 兼容旧绑定（其它界面通过 ElementName 引用 PPTBtnPageNow / PPTBtnPageTotal）
            if (currentSlide > 0 && totalSlides > 0)
            {
                _mainWindow.PPTBtnPageNow.Text = currentSlide.ToString();
                _mainWindow.PPTBtnPageTotal.Text = $"/ {totalSlides}";
            }
            else
            {
                _mainWindow.PPTBtnPageNow.Text = "?";
                _mainWindow.PPTBtnPageTotal.Text = "/ ?";
            }
        }

        /// <summary>
        /// 处理PPT放映状态变化
        /// </summary>
        public void OnSlideShowStateChanged(bool isInSlideShow)
        {
            _dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (!isInSlideShow)
                    {
                        // 如果不在放映模式，隐藏所有导航面板
                        HideAllNavigationPanels();
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"处理PPT放映状态变化失败: {ex}", LogHelper.LogType.Error);
                }
            });
        }

        /// <summary>
        /// 更新导航面板显示状态
        /// </summary>
        public void UpdateNavigationPanelsVisibility()
        {
            _dispatcher.InvokeAsync(() =>
            {
                try
                {
                    // 位置/透明度/缩放的四个 Margin、四条栏的可见性都在这一个方法里落盘，
                    // 所以进这里之前必须先有解析过的有效值。
                    ResolveAppearanceFromSettings();

                    // 检查是否应该显示PPT按钮
                    // 不仅要检查按钮设置，还要确保确实在PPT放映模式下且页数有效
                    bool isInSlideShow = _mainWindow.PPTManager?.IsInSlideShow == true;
                    int slidesCount = _mainWindow.PPTManager?.SlidesCount ?? 0;
                    bool hasValidPageCount = slidesCount > 0;

                    // LTSC（2026-11-19）：两个「在放映」位来自两条不同的代码路径——
                    //   IsInSlideShow            ← PptBridge 内部（COM 轮询/事件）
                    //   IsInPPTPresentationMode  ← PPTUIManager 置的位
                    // 它们会各自漂移。班测日志里出现过「放映中=True 放映模式=False」，
                    // 这个组合在物理上不应该存在，但它确实是翻页栏消失的时刻。
                    //
                    // 这里不改变判断结果（两个条件本来都要求为真），
                    // 只把矛盾状态记下来——以前它完全静默，
                    // 事后只能靠猜「到底哪个位先塌的」。
                    if (isInSlideShow != _mainWindow.IsInPPTPresentationMode)
                    {
                        LogHelper.WriteLogToFile(
                            $"PPT 状态位不一致：桥认为放映中={isInSlideShow}，" +
                            $"界面认为放映模式={_mainWindow.IsInPPTPresentationMode}。" +
                            $"翻页栏会按「两者都为真」处理（当前={(isInSlideShow && _mainWindow.IsInPPTPresentationMode)}）。",
                            LogHelper.LogType.Warning);
                    }

                    bool shouldShowButtons = ShowPPTButton &&
                                          _mainWindow.IsInPPTPresentationMode &&
                                          isInSlideShow &&
                                          hasValidPageCount &&
                                          !MainWindow.Settings.Automation.IsAutoFoldInPPTSlideShow;

                    // 页数无效时也记一笔：它是四个条件里唯一会被一次 COM 失败
                    // 永久破坏的那个，以前坏了没有任何痕迹。
                    if (!hasValidPageCount && !shouldShowButtons)
                    {
                        LogHelper.WriteLogToFile(
                            $"翻页栏因总页数无效而不显示（SlidesCount={slidesCount}）",
                            LogHelper.LogType.Warning);
                    }

                    if (!shouldShowButtons)
                    {
                        HideAllNavigationPanels();
                        return;
                    }

                    // 设置侧边按钮位置
                    _mainWindow.LeftSidePanelForPPTNavigation.Margin = new Thickness(0, 0, 0, PPTLSButtonPosition * 2);
                    _mainWindow.RightSidePanelForPPTNavigation.Margin = new Thickness(0, 0, 0, PPTRSButtonPosition * 2);

                    // 设置底部按钮水平位置
                    _mainWindow.LeftBottomPanelForPPTNavigation.Margin = new Thickness(6 + PPTLBButtonPosition, 0, 0, 6);
                    _mainWindow.RightBottomPanelForPPTNavigation.Margin = new Thickness(0, 0, 6 + PPTRBButtonPosition, 6);

                    // 根据显示选项设置面板可见性
                    var displayOption = PPTButtonsDisplayOption.ToString();
                    if (displayOption.Length >= 4)
                    {
                        var options = displayOption.ToCharArray();

                        // 左下角面板
                        if (options[0] == '2')
                            AnimationsHelper.ShowWithFadeIn(_mainWindow.LeftBottomPanelForPPTNavigation);
                        else
                            _mainWindow.LeftBottomPanelForPPTNavigation.Visibility = Visibility.Collapsed;

                        // 右下角面板
                        if (options[1] == '2')
                            AnimationsHelper.ShowWithFadeIn(_mainWindow.RightBottomPanelForPPTNavigation);
                        else
                            _mainWindow.RightBottomPanelForPPTNavigation.Visibility = Visibility.Collapsed;

                        // 左侧面板
                        if (options[2] == '2')
                            AnimationsHelper.ShowWithFadeIn(_mainWindow.LeftSidePanelForPPTNavigation);
                        else
                            _mainWindow.LeftSidePanelForPPTNavigation.Visibility = Visibility.Collapsed;

                        // 右侧面板
                        if (options[3] == '2')
                            AnimationsHelper.ShowWithFadeIn(_mainWindow.RightSidePanelForPPTNavigation);
                        else
                            _mainWindow.RightSidePanelForPPTNavigation.Visibility = Visibility.Collapsed;
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"更新导航面板显示状态失败: {ex}", LogHelper.LogType.Error);
                }
            });
        }

        /// <summary>
        /// 更新导航按钮样式
        /// </summary>
        public void UpdateNavigationButtonStyles()
        {
            _dispatcher.InvokeAsync(() =>
            {
                try
                {
                    // 样式下发前先按当前设置解析一次有效值。
                    // 否则「使用全局设置」开着时，三个样式方法读到的还是上一次解析的结果。
                    ResolveAppearanceFromSettings();

                    UpdateSideButtonStyles();
                    UpdateBottomButtonStyles();
                    ApplyNavBarScale();
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"更新导航按钮样式失败: {ex}", LogHelper.LogType.Error);
                }
            });
        }

        /// <summary>
        /// 隐藏所有导航面板
        /// </summary>
        public void HideAllNavigationPanels()
        {
            _dispatcher.InvokeAsync(() =>
            {
                try
                {
                    _mainWindow.LeftBottomPanelForPPTNavigation.Visibility = Visibility.Collapsed;
                    _mainWindow.RightBottomPanelForPPTNavigation.Visibility = Visibility.Collapsed;
                    _mainWindow.LeftSidePanelForPPTNavigation.Visibility = Visibility.Collapsed;
                    _mainWindow.RightSidePanelForPPTNavigation.Visibility = Visibility.Collapsed;
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"隐藏导航面板失败: {ex}", LogHelper.LogType.Error);
                }
            });
        }

        /// <summary>
        /// 显示/隐藏侧边栏退出按钮
        /// </summary>
        public void UpdateSidebarExitButtons(bool show)
        {
            _dispatcher.InvokeAsync(() =>
            {
                try
                {
                    var visibility = show ? Visibility.Visible : Visibility.Collapsed;

                    if (_mainWindow.BtnExitPPTFromSidebarLeft != null)
                        _mainWindow.BtnExitPPTFromSidebarLeft.Visibility = visibility;

                    if (_mainWindow.BtnExitPPTFromSidebarRight != null)
                        _mainWindow.BtnExitPPTFromSidebarRight.Visibility = visibility;
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"更新侧边栏退出按钮失败: {ex}", LogHelper.LogType.Error);
                }
            });
        }

        /// <summary>
        /// 设置浮动栏透明度
        /// </summary>
        public void SetFloatingBarOpacity(double opacity)
        {
            _dispatcher.InvokeAsync(() =>
            {
                try
                {
                    _mainWindow.ViewboxFloatingBar.Opacity = opacity;
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"设置浮动栏透明度失败: {ex}", LogHelper.LogType.Error);
                }
            });
        }

        /// <summary>
        /// 设置主面板边距
        /// </summary>
        public void SetMainPanelMargin(Thickness margin)
        {
            _dispatcher.InvokeAsync(() =>
            {
                try
                {
                    // Old UI removed:                     _mainWindow.ViewBoxStackPanelMain.Margin = margin;
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"设置主面板边距失败: {ex}", LogHelper.LogType.Error);
                }
            });
        }
        #endregion


        /// <summary>
        /// 翻页条深浅跟随**应用主题**，不再读用户各自的「黑色背景」开关。
        ///
        /// 上游这里是 ppt.XXXBlackBackground（四个位置各一个复选框），
        /// 结果是主题变了翻页条不跟着变，投影上和浮动栏撞色。
        ///
        /// 原来的实现直接读 ThemeHelper.IsSystemThemeLight()，只看了系统主题 ——
        /// 应用设成深色、系统是浅色时，浮动栏深、翻页条浅，两个撞在一起。
        /// 现在改成读应用的实际主题，和浮动栏、按钮图标用同一个判定源。
        /// </summary>
        private bool IsDarkThemeForNavBar()
        {
            try
            {
                var wall = _mainWindow as MainWindow;
                return wall?.IsCurrentThemeDark() ?? !ThemeHelper.IsSystemThemeLight();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"翻页条深浅判定失败: {ex.Message}", LogHelper.LogType.Warning);
                return false;
            }
        }

        #region Private Methods
        private void UpdateSideButtonStyles()
        {
            try
            {
                var ppt = MainWindow.Settings.PowerPointSettings;

                // 透明度一律读本管理器解析后的字段（PPTxxButtonOpacity），
                // 不读 ppt.PPTxxButtonOpacity —— 后者是位置自己的原始值，
                // 「使用全局设置」开着时它停在旧值上，改了全局也不生效。
                // 解析在 ResolveAppearanceFromSettings() 里做，这里只消费结果。

                // 左侧
                var leftPageButtonVisibility = ppt.PPTLSShowPageNumber ? Visibility.Visible : Visibility.Collapsed;
                _mainWindow.LeftSidePanelForPPTNavigation.SetPageButtonVisibility(leftPageButtonVisibility);
                _mainWindow.LeftSidePanelForPPTNavigation.SetBarOpacity(PPTLSButtonOpacity);
                _mainWindow.LeftSidePanelForPPTNavigation.ApplyTheme(IsDarkThemeForNavBar());

                // 右侧
                var rightPageButtonVisibility = ppt.PPTRSShowPageNumber ? Visibility.Visible : Visibility.Collapsed;
                _mainWindow.RightSidePanelForPPTNavigation.SetPageButtonVisibility(rightPageButtonVisibility);
                _mainWindow.RightSidePanelForPPTNavigation.SetBarOpacity(PPTRSButtonOpacity);
                _mainWindow.RightSidePanelForPPTNavigation.ApplyTheme(IsDarkThemeForNavBar());
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"更新侧边按钮样式失败: {ex}", LogHelper.LogType.Error);
            }
        }

        private void UpdateBottomButtonStyles()
        {
            try
            {
                var ppt = MainWindow.Settings.PowerPointSettings;

                // 左下
                var leftBottomPageButtonVisibility = ppt.PPTLBShowPageNumber ? Visibility.Visible : Visibility.Collapsed;
                _mainWindow.LeftBottomPanelForPPTNavigation.SetPageButtonVisibility(leftBottomPageButtonVisibility);
                _mainWindow.LeftBottomPanelForPPTNavigation.SetBarOpacity(PPTLBButtonOpacity);
                _mainWindow.LeftBottomPanelForPPTNavigation.ApplyTheme(IsDarkThemeForNavBar());

                // 右下
                var rightBottomPageButtonVisibility = ppt.PPTRBShowPageNumber ? Visibility.Visible : Visibility.Collapsed;
                _mainWindow.RightBottomPanelForPPTNavigation.SetPageButtonVisibility(rightBottomPageButtonVisibility);
                _mainWindow.RightBottomPanelForPPTNavigation.SetBarOpacity(PPTRBButtonOpacity);
                _mainWindow.RightBottomPanelForPPTNavigation.ApplyTheme(IsDarkThemeForNavBar());
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"更新底部按钮样式失败: {ex}", LogHelper.LogType.Error);
            }
        }

        private void ApplyNavBarScale()
        {
            try
            {
                _mainWindow.LeftBottomPanelForPPTNavigation.SetBarScale(PPTLBButtonScale);
                _mainWindow.RightBottomPanelForPPTNavigation.SetBarScale(PPTRBButtonScale);
                _mainWindow.LeftSidePanelForPPTNavigation.SetBarScale(PPTLSButtonScale);
                _mainWindow.RightSidePanelForPPTNavigation.SetBarScale(PPTRSButtonScale);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"应用翻页按钮缩放失败: {ex}", LogHelper.LogType.Error);
            }
        }
        #endregion
    }
}

using H.NotifyIcon;
using Ink_Canvas.Helpers;
using Ink_Canvas.Properties;
using Ink_Canvas.Windows.SettingsViews.Helpers;
using iNKORE.UI.WPF.Modern.Controls;
using Microsoft.Win32;
using Newtonsoft.Json;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using Timer = System.Threading.Timer;

namespace Ink_Canvas
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        Mutex mutex;

        /// <summary>
        /// UI 线程卡死超过这个秒数就强制重启，不看 CrashAction 档位。
        /// 理由见 StartHeartbeatMonitor 心跳分支里的注释：
        /// 卡死时弹窗档的 ShowCrashWindow 排不进消息循环、不处理档等于让用户干等。
        /// 取 20 秒——足够区分「短暂抖一下」和「真卡死」。
        /// </summary>
        private const double ForceRestartAfterSeconds = 20.0;

        /// <summary>
        /// 退出保险丝：确认要退出后起一个后台计时，清理链在限定时间内没走完就强制结束进程。
        ///
        /// 解决的是「点了退出，窗口没了，任务管理器里还挂着一个同名进程」。
        /// 成因不在退出逻辑本身，而在清理链上任何一环卡住：
        ///   · 相机 / PPT COM 对象释放时对端已经没了 → 阻塞在 COM 调用上
        ///   · 第三方插件的 Dispose 卡死
        ///   · 网络盘不可达时某个文件操作一直等超时
        /// 这些都没法在退出路径上一一设超时，所以统一给一条兜底。
        ///
        /// **只在确认要退出之后才装**（App_Exit 里），不在崩溃/被强杀路径上装：
        /// 那两条路径本来就不走清理链，装了也没用，还会让「崩溃」和「主动退出」
        /// 在日志里长得一样，事后分不清。
        ///
        /// 保险丝触发前，该写的文件已经通过 AtomicFile 原子写落地了，
        /// 强杀不会留下半截配置 —— 见 Helpers/AtomicFile.cs。
        /// </summary>
        private static int _exitFuseArmed;

        public static void ArmExitFuse(int timeoutMs = 12000)
        {
            // 只装一次。重复装会让先装的那根被后装的顶掉，超时时间失去意义。
            if (Interlocked.Exchange(ref _exitFuseArmed, 1) != 0) return;

            var thread = new Thread(() =>
            {
                try
                {
                    Thread.Sleep(timeoutMs);
                    try
                    {
                        LogHelper.WriteLogToFile(
                            $"App | 退出清理超过 {timeoutMs}ms 仍未完成，强制结束进程以消除残留",
                            LogHelper.LogType.Warning);
                        // 留一份痕迹给下次启动看：上次是被保险丝杀的，不是正常退出。
                        WriteCrashLog($"退出清理超时（{timeoutMs}ms），保险丝强制结束进程", CrashLogKind.Exit);
                    }
                    catch { }
                    Environment.Exit(0);
                }
                catch
                {
                    // 退出期不再处理任何异常
                }
            })
            {
                IsBackground = true,
                Name = "ExitFuse"
            };

            thread.Start();
            LogHelper.WriteLogToFile($"App | 已启动退出保险丝（{timeoutMs}ms）", LogHelper.LogType.Trace);
        }

        public void ReleaseMutexForRestart()
        {
            try
            {
                if (mutex != null)
                {
                    mutex.ReleaseMutex();
                    mutex.Dispose();
                    mutex = null;
                }
            }
            catch (Exception ex)
            {
                ExceptionHandler.HandleException(ex, "释放互斥体失败（重启时）", LogHelper.LogType.Warning);
            }
        }

        public static string[] StartArgs;
        public static string RootPath = AppDomain.CurrentDomain.SetupInformation.ApplicationBase;

        /// <summary>
        /// 清理上一次运行被强杀/崩溃后残留在通知区域的幽灵图标。
        ///
        /// LTSC（2026-11-30）：ICC 被任务管理器结束、或者崩溃退出时，
        /// 托盘图标不会走 NIM_DELETE，于是留在通知区域里 —— 鼠标划过才消失。
        /// 反复几次就能攒出一排点不掉的废图标。
        ///
        /// **不改变图标身份**。上游 385b83da 先把 Id 换成固定 GUID，
        /// 随即在 dd303efb 里自己撤回：换 GUID 会让 Windows 当成一个新图标，
        /// 丢掉用户记住的「显示还是折叠」「排在哪个位置」，表现就是图标被塞进溢出区。
        /// 所以这里沿用 H.NotifyIcon 默认的「exe 路径哈希」GUID，只按同一个 Id 删残留。
        ///
        /// 调用时机必须在 ForceCreate **之前**，否则会把自己刚注册的图标删掉。
        /// </summary>
        private static void CleanupStaleTrayIcon()
        {
            try
            {
                bool deleted = TryDeleteTrayIconById(H.NotifyIcon.Core.TrayIcon.CreateUniqueGuidForProcessPath());
                // 删到 = 上次确实留了残留（异常退出过）；删不到是正常情况，不记日志免得每次启动都刷。
                if (deleted)
                {
                    LogHelper.WriteLogToFile("已清理上次运行残留的托盘图标", LogHelper.LogType.Event);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"清理残留托盘图标失败: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        // 与 NOTIFYICONDATAW 布局一致；用 IntPtr 代替 HWND/HICON，x86/x64 都能得到正确大小。
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct TrayNotifyIconData
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public uint uVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        private const uint NIM_DELETE = 0x00000002;
        private const uint NIF_GUID = 0x00000020;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Shell_NotifyIcon(uint dwMessage, ref TrayNotifyIconData lpData);

        /// <summary>
        /// 按 GUID 删除通知区域图标。以 NIF_GUID 注册的图标可以在任意进程中删除；
        /// 图标不存在时返回 false，无副作用。
        /// </summary>
        internal static bool TryDeleteTrayIconById(Guid id)
        {
            try
            {
                var data = new TrayNotifyIconData
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(TrayNotifyIconData)),
                    uFlags = NIF_GUID,
                    guidItem = id,
                    szTip = string.Empty,
                    szInfo = string.Empty,
                    szInfoTitle = string.Empty
                };
                return Shell_NotifyIcon(NIM_DELETE, ref data);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 释放托盘图标。TaskbarIcon 只有显式 Dispose 才会向 Shell 发 NIM_DELETE，
        /// 否则进程退出后图标残留在通知区域，鼠标划过才消失。
        /// 正常退出（App_Exit）与不经过 Application.Exit 的强制退出路径共用。
        /// </summary>
        internal static void DisposeTrayIconSafely()
        {
            try
            {
                if (Current is App app && app._taskbar != null)
                {
                    app._taskbar.Dispose();
                    app._taskbar = null;
                }
            }
            catch (Exception ex)
            {
                try
                {
                    LogHelper.WriteLogToFile($"释放托盘图标失败: {ex.Message}", LogHelper.LogType.Warning);
                }
                catch { }
            }
        }

        // 新增：标记是否通过--board参数启动
        public static bool StartWithBoardMode = false;
        // 新增：标记是否通过--show参数启动
        public static bool StartWithShowMode = false;
        // 新增：是否启用快速启动模式（默认关闭）
        public static bool IsFastStartupEnabled { get; private set; }
        // 新增：保存看门狗进程对象
        public static Process watchdogProcess;
        // 新增：标记是否为软件内主动退出
        public static bool IsAppExitByUser;
        // 新增：标记是否正在触发安装更新（用于跳过某些交互确认）
        public static bool IsUpdateInstalling;
        // 新增：标记是否启用了UIA置顶功能
        public static bool IsUIAccessTopMostEnabled;
        // 新增：标记是否正在显示 OOBE（首次启动向导），看门狗在此期间不判定为卡死/假死
        public static bool IsOobeShowing;
        // 新增：退出信号文件路径
        private static string watchdogExitSignalFile = Path.Combine(Path.GetTempPath(), "icc_watchdog_exit_" + Process.GetCurrentProcess().Id + ".flag");
        // 新增：崩溃日志文件路径
        private static string crashLogFile = Path.Combine(AppDomain.CurrentDomain.SetupInformation.ApplicationBase, "Crashes");
        // 新增：进程ID
        private static int currentProcessId = Process.GetCurrentProcess().Id;
        // 新增：应用启动时间
        internal static DateTime appStartTime { get; private set; }
        // 新增：最后一次错误信息
        private static string lastErrorMessage = string.Empty;
        private volatile bool powerPointShutdownCleanupCompleted;
        // 新增：是否已初始化崩溃监听器
        private static bool crashListenersInitialized;
        private static readonly object cpuUsageLock = new object();
        private static bool hasCpuUsageSample;
        private static ulong previousSystemIdleTime;
        private static ulong previousSystemKernelTime;
        private static ulong previousSystemUserTime;
        private static TimeSpan previousProcessTotalProcessorTime;
        private static DateTime previousCpuSampleTime = DateTime.MinValue;
        private static double? lastSystemCpuUsagePercent;
        private static double? lastProcessCpuUsagePercent;
        private IntPtr processDestroyHook = IntPtr.Zero;
        private IntPtr monitoredMainWindowHandle = IntPtr.Zero;
        private bool mainWindowDestroyedLogged;
        private WinEventDelegate processDestroyHookCallback;
        // 新增：启动画面相关
        // _pendingLocalizedResourceSet removed - using Strings.LoadAllToResources
        private static readonly Stopwatch startupStopwatch = new Stopwatch();

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

        /// <summary>
        /// 判断原版 ICC-CE（不是本程序）是否正在运行。
        /// LTSC（2026-11-13）：两个白板同时开会抢同一支触控笔，
        /// 老师只会看到"画不出线"，想不到是两个程序打架。所以 LTSC 主动让路。
        ///
        /// 判据说明（这里容易错）：
        ///   1. 两者 AssemblyName 都是 InkCanvasForClass，进程名区分不了；
        ///   2. 只能靠可执行文件路径区分——本程序路径 != 对方路径，才算原版；
        ///   3. 必须排除自己（GetProcessesByName 会把自己也列进来）。
        /// </summary>
        /// <summary>
        /// 判断一个 InvalidOperationException 是不是「跨线程访问 UI 对象」。
        ///
        /// LTSC（2026-11-13）为什么不能只看 Message：
        ///   WPF 的这条异常消息来自系统资源字符串，随系统语言变化。
        ///   原来的判据写死了中文"调用线程无法访问此对象"和英文
        ///   "because another thread owns it"，但英文系统实际给的是
        ///   "because a different thread owns it"——另一个 vs 一个不同，对不上。
        ///   结果就是：英文环境下这道防护形同虚设。
        ///
        /// 可靠判据：WPF 抛这个异常前一定会走 VerifyAccess，
        /// 而 VerifyAccess 是类型名，不随语言翻译。堆栈里出现下面任一即可。
        /// </summary>
        private static bool IsCrossThreadUiAccess(Exception ex)
        {
            try
            {
                var message = ex?.Message ?? "";
                var stack = ex?.StackTrace ?? "";

                // 堆栈里的 WPF 内部类型名（语言无关）
                if (stack.IndexOf("VerifyAccess", StringComparison.Ordinal) >= 0) return true;
                if (stack.IndexOf("DispatcherObject", StringComparison.Ordinal) >= 0) return true;
                if (stack.IndexOf("DependencyObject", StringComparison.Ordinal) >= 0 &&
                    stack.IndexOf("System.Windows.Threading", StringComparison.Ordinal) >= 0) return true;

                // 原来的文本判据保留（能命中的场景别丢），但补上 "a different thread"
                if (message.Contains("调用线程无法访问此对象")) return true;
                if (message.Contains("because another thread owns it")) return true;
                if (message.Contains("because a different thread owns it")) return true;
                if (message.Contains("cannot access this object because")) return true;

                // InkCanvas 渲染链路的已知调用点
                if (stack.IndexOf("DynamicRenderer", StringComparison.Ordinal) >= 0) return true;
                if (stack.IndexOf("CompositionTarget.get_RootVisual", StringComparison.Ordinal) >= 0) return true;

                return false;
            }
            catch { return false; }
        }

        private static bool IsUpstreamIccRunning()
        {
            try
            {
                string selfPath = null;
                try { selfPath = System.Reflection.Assembly.GetEntryAssembly()?.Location; } catch { }
                if (string.IsNullOrEmpty(selfPath))
                {
                    try { selfPath = Process.GetCurrentProcess().MainModule?.FileName; } catch { }
                }
                if (string.IsNullOrEmpty(selfPath)) return false;

                foreach (var p in (
                    // 同时检查新名和旧名：
                    // 新名 = 本程序（改名后）；旧名 = 已经装在机器上的老版本，
                    // 两者都算「另一个 ICC」，避免改名后失去共存检测。
                    Process.GetProcessesByName("ICCCELite")
                        .Concat(Process.GetProcessesByName("InkCanvasForClass"))
                        .ToArray()
                ))
                {
                    try
                    {
                        if (p.Id == Process.GetCurrentProcess().Id) continue;
                        string otherPath = p.MainModule?.FileName;
                        if (string.IsNullOrEmpty(otherPath)) continue;
                        // 路径相同 = 同一个程序开两份，交给原互斥体逻辑处理；
                        // 路径不同 = 原版 ICC 在跑，LTSC 让路。
                        if (!string.Equals(otherPath, selfPath, StringComparison.OrdinalIgnoreCase))
                        {
                            LogHelper.WriteLogToFile(
                                $"发现另一个 ICC 实例: {otherPath}（本程序: {selfPath}）",
                                LogHelper.LogType.Event);
                            return true;
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("IsUpstreamIccRunning: " + ex);
            }
            return false;
        }

        public App()
        {
            System.Windows.Forms.Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

            // 注意：此处显式禁用 Switch.System.Windows.Input.Stylus.EnablePointerSupport。
            // 启用该开关会让 WPF 使用 WM_POINTER 触摸栈，导致 DragMove() 和 DoDragDrop()
            // （gong-wpf-dragdrop 库内部使用）的模态消息循环无法接收触摸释放消息。
            // 在模拟触摸屏（UU 远程、spacedesk 等远程控制软件注入的虚拟触摸）下，
            // 拖动操作会进入假死状态，直到呼出鼠标或点击其他窗口生成真实鼠标消息才解除。
            // ClassIsland 项目同样注释掉了该开关，参考其做法保持一致。
            // AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", true);

            try
            {
                // LTSC：和上游 ICC-CE 分开，任务栏里不再合并图标。
                // 这一处必须和上游不同，否则同一台电脑上装两个版本时任务栏会并成一个。
                SetCurrentProcessExplicitAppUserModelID("InkCanvasForClass.LTSC");
            }
            catch
            {
            }

            // 如果是看门狗子进程，直接进入看门狗主循环并终止主流程
            var args = Environment.GetCommandLineArgs();
            if (args.Length >= 2 && args[1] == "--watchdog")
            {
                RunWatchdogIfNeeded();
                Environment.Exit(0);
                return;
            }

            if (args.Contains("--enable-uia-topmost-helper"))
            {
                // 检查是否为原进程令牌模式（通过 --uia-source-pid 参数判断）
                uint sourcePid = 0;
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (string.Equals(args[i], "--uia-source-pid", StringComparison.OrdinalIgnoreCase)
                        && uint.TryParse(args[i + 1], out uint parsedPid))
                    {
                        sourcePid = parsedPid;
                        break;
                    }
                }

                if (sourcePid != 0)
                {
                    Environment.Exit(UIAccessHelper.LaunchNormalUserWithUIAccessFromElevatedHelper_ProcessToken(sourcePid) ? 0 : 1);
                }
                else
                {
                    Environment.Exit(UIAccessHelper.LaunchNormalUserWithUIAccessFromElevatedHelper() ? 0 : 1);
                }
                return;
            }

            // LTSC D-03: 在启动看门狗之前就把 CrashAction 从 Settings.json 读出来。
            //
            // 原实现的问题：StartWatchdogIfNeeded() 在本构造函数里判断
            //   if (CrashAction == CrashActionType.SilentRestart)
            // 而那一刻 CrashAction 还是字段默认值 ShowCrashWindow（见下方字段声明），
            // Settings.json 要到 App_Startup 才读。结果是：
            //   - 默认配置下看门狗永远不启动（正确）；
            //   - 但用户把「崩溃后操作」改成「静默重启」后，也必须重启应用才生效，
            //     而且 UI 上没有任何提示。
            //
            // 修法：ReadSettingsJsonOnce + SyncCrashActionFromParsed 都是静态方法，
            // 不依赖 MainWindow，可以在这里提前调用。调用后 CrashAction 就是用户真实设置。
            // 注意：不改变默认值（仍是 ShowCrashWindow = 弹窗），只是把时序提前。
            TrySyncCrashActionBeforeWatchdog();

            Startup += App_Startup;
            SessionEnding += App_SessionEnding;
            DispatcherUnhandledException += App_DispatcherUnhandledException;
            StartHeartbeatMonitor();

            // 动画诊断日志的开关跟着设置走。放这里是因为它只读一次设置、
            // 之后 AnimationLog.Write 只判一个 bool，不进每帧路径。
            Ink_Canvas.Helpers.AnimationLog.SyncFromSettings();

            // 初始化全局异常和进程结束处理
            InitializeCrashListeners();

            // 仅在崩溃后操作为静默重启时才启动看门狗
            // 在更新模式下不启动看门狗，避免干扰更新流程
            args = Environment.GetCommandLineArgs();
            bool isUpdateMode = args.Contains("--update-mode");
            bool isFinalApp = args.Contains("--final-app");

            if (CrashAction == CrashActionType.SilentRestart && !isUpdateMode && !isFinalApp)
            {
                StartWatchdogIfNeeded();
            }
            Exit += App_Exit; // 注册退出事件
        }


        private TaskbarIcon _taskbar;

        /// <summary>
        /// 处理应用启动流程：根据命令行与设置显示启动画面、初始化组件与遥测、处理更新相关逻辑、单实例检查并在必要时通过 IPC 与已运行实例通信，最终创建并显示主窗口并启动文件关联与 IPC 监听器。
        /// </summary>
        /// <param name="sender">事件的发送者（通常为 Application 对象）。</param>
        /// <param name="e">启动事件参数；其 Args 可包含控制启动流程的标志，例如:
        /// - "--final-app"：表示这是更新后的最终应用启动（会清理更新标记等）
        /// - "--update-mode"：表示以更新模式启动（跳过主窗口显示）
        /// - "--board"：直接进入白板模式
        /// - "--show"：退出收纳模式并恢复浮动栏
        /// - "--skip-mutex-check"：跳过单实例互斥检查
        /// - "-m"：允许多实例启动
        /// 另外也可能包含以 "icc:" 开头的 URI 参数或 .icstk 文件路径用于启动时的 IPC 交互。</param>
        /// <summary>
        /// LTSC D-09：检测到以管理员权限启动时的处理入口。
        /// 由设置项 Advanced.AdminLaunchAction 控制：
        ///   0 = 弹窗提醒（默认）
        ///   1 = 自动以普通权限重启
        ///   2 = 不做处理
        /// </summary>
        private void TryHandleAdminLaunch()
        {
            try
            {
                if (!AppRestartHelper.IsRunningAsAdmin()) return;

                int action = 0;
                try
                {
                    action = SettingsManager.Settings?.Advanced?.AdminLaunchAction ?? 0;
                }
                catch
                {
                    action = 0;
                }

                LogHelper.WriteLogToFile($"检测到以管理员权限运行，处理方式={action}", LogHelper.LogType.Warning);

                if (action == 2) return; // 不处理

                if (action == 1)
                {
                    // 自动降权重启。给日志留一行，方便回查。
                    LogHelper.WriteLogToFile("按设置自动以普通权限重启", LogHelper.LogType.Event);
                    AppRestartHelper.RestartApp(false);
                    return;
                }

                // 默认：弹窗提醒。延迟到主窗口建立后再弹，避免盖在启动画面上。
                Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        var win = new Windows.AdminLaunchWindow();
                        win.ShowDialog();
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLogToFile($"显示管理员权限提醒失败: {ex.Message}", LogHelper.LogType.Warning);
                    }
                }), DispatcherPriority.ApplicationIdle);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"管理员权限检测异常: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        async void App_Startup(object sender, StartupEventArgs e)
        {
            appStartTime = DateTime.Now;
            appStartupStartTime = DateTime.Now;
            startupStopwatch.Restart();

            // 启动阶段跳过昂贵的 StackTrace 采集
            LogHelper.SuppressCallerInfo = true;

            // 出厂默认配置：首次运行（Configs/ 是空的）时把内置的那套写出来。
            //
            // 必须放在 ReadSettingsJsonOnce 之前 —— 那一步会缓存 Settings.json 内容，
            // 装晚了就等于第一次启动读的还是空配置，默认值不生效。
            //
            // 只补缺失文件，不覆盖已存在的（用户配置优先，升级不能吃掉他的设置）。
            try
            {
                int installed = Helpers.DefaultConfigInstaller.EnsureDefaults();
                if (installed > 0)
                {
                    LogHelper.WriteLogToFile(
                        $"App | 已装出 {installed} 个出厂默认配置文件",
                        LogHelper.LogType.Event);
                }
            }
            catch (Exception ex)
            {
                // 装默认配置失败不该让程序起不来：后面还有代码默认值兜底。
                // 但必须留痕，否则表现就是"默认配置怎么没生效"。
                LogHelper.WriteLogToFile(
                    $"App | 装出厂默认配置失败: {ex.Message}",
                    LogHelper.LogType.Warning);
            }

            // 一次性读取并解析 Settings.json，避免重复 I/O + dynamic 反序列化
            dynamic parsedSettings = ReadSettingsJsonOnce();

            // 从缓存设置同步 CrashAction（替代原构造函数中的 SyncCrashActionFromSettings）
            SyncCrashActionFromParsed(parsedSettings);
            IsFastStartupEnabled = IsFastStartupEnabledFromParsed(parsedSettings);
            LogHelper.WriteLogToFile($"App | 快速启动模式: {(IsFastStartupEnabled ? "启用" : "关闭")}");

            TryApplyPreferredLanguageFromParsedSettings(parsedSettings);

            // 启动画面（SplashScreen）已整体移除，改为浮动工具栏入场动画。
            // 原来这里有一段「是否显示启动画面」的判断，连同设置项一起删掉了。
            RootPath = AppDomain.CurrentDomain.SetupInformation.ApplicationBase;

            string versionString = GetDisplayVersion();
            LogHelper.NewLog(string.Format("Ink Canvas Starting (Version: {0})", versionString));


            // LTSC D-09：管理员权限检测。
            // Windows UIPI 会隔断不同完整性级别的进程，ICC 以管理员运行会连不上普通权限的
            // PowerPoint（GetActiveObject → MK_E_UNAVAILABLE），PPT 联动整体失效。
            // 处理方式由设置项 AdminLaunchAction 决定：0 弹窗 / 1 自动降权重启 / 2 不处理。
            TryHandleAdminLaunch();

            // 检查是否为最终应用启动（更新后的应用）
            bool isFinalApp = e.Args.Contains("--final-app");
            bool skipMutexCheck = e.Args.Contains("--skip-mutex-check");

            // 检查是否通过--board参数启动
            bool hasBoardArg = e.Args.Contains("--board");
            if (hasBoardArg)
            {
                StartWithBoardMode = true;
                LogHelper.WriteLogToFile("App | 检测到--board参数，将直接进入白板模式");
            }

            // 检查是否通过--show参数启动
            bool hasShowArg = e.Args.Contains("--show");
            if (hasShowArg)
            {
                StartWithShowMode = true;
                LogHelper.WriteLogToFile("App | 检测到--show参数，将退出收纳模式并恢复浮动栏");
            }

            // 记录最终应用启动状态
            if (isFinalApp)
            {
                LogHelper.WriteLogToFile("App | 检测到最终应用启动（更新后的应用）");
            }


            // 处理更新模式启动
            bool isUpdateMode = AutoUpdateHelper.HandleUpdateModeStartup(e.Args);

            // 如果是更新模式，不显示主窗口但保持应用运行
            if (isUpdateMode)
            {
                LogHelper.WriteLogToFile("App | 检测到更新模式，跳过主窗口显示，保持应用运行");
                return;
            }

            // LTSC UI-2：这里原来是整块「等待更新进程结束」的逻辑——
            // 读 update_in_progress.tmp → 找进程 → while(...) Thread.Sleep(500) 最长 5 秒。
            // 它跑在 App_Startup 里、主窗口 Show() 之前，也就是老师双击图标后
            // 那几秒空白。
            //
            // D-01 把更新功能整个移除之后，update_in_progress.tmp 在全库范围内
            // 只被读、没有任何地方写（已全量搜索确认），这个分支永远不会进入。
            // 留着它只是让人以为「还有更新流程」，所以连判断一起删掉，
            // 只保留「顺手清理旧版残留文件」这一件仍然有意义的事。
            string updateMarkerFile = Path.Combine(RootPath, "update_in_progress.tmp");
            bool isUpdateInProgress = false;

            if (isFinalApp)
            {
                try
                {
                    if (File.Exists(updateMarkerFile))
                    {
                        File.Delete(updateMarkerFile);
                        LogHelper.WriteLogToFile("App | 最终应用启动，清理旧版更新标记文件");
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"App | 清理旧版更新标记文件失败: {ex.Message}", LogHelper.LogType.Warning);
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(3000);
                        AutoUpdateHelper.DeleteUpdatesFolder();
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLogToFile($"App | 删除旧版 AutoUpdate 文件夹失败: {ex.Message}", LogHelper.LogType.Warning);
                    }
                });
            }

            // 如果是更新过程、更新模式、最终应用或跳过Mutex检查，跳过Mutex检查
            if (!isUpdateInProgress && !isUpdateMode && !isFinalApp && !skipMutexCheck)
            {
                bool ret;
                // LTSC 自己的互斥体：加 LTSC 后缀，和上游 ICC-CE 分开。
                mutex = new Mutex(true, "InkCanvasForClass CE LTSC", out ret);

                // LTSC（2026-11-13）方案 B：多一层保护。
                // 光把互斥体改名只是让两个版本能共存，但两个白板同时开着会抢同一支笔，
                // 老师只会看到"画不出线"，根本想不到是两个程序在打架。
                // 所以：检测到原版 ICC-CE 正在运行就直接退出，并明确告诉用户怎么办。
                if (!ret && !e.Args.Contains("-m") && IsUpstreamIccRunning())
                {
                    LogHelper.NewLog("Detected upstream ICC-CE running");
                    LogHelper.WriteLogToFile(
                        "检测到原版 ICC-CE 正在运行，LTSC 拒绝启动（避免两个白板抢触控笔）",
                        LogHelper.LogType.Warning);
                    // 注意：这里可能还压着 ICC 自己的"以管理员权限运行"提示框，
                    // 直接 Show 会和它叠在一起、谁也不点就一起挂住。
                    // 所以先做退出清理，再在一个短命线程里弹窗，主线程立刻走人。
                    IsAppExitByUser = true;
                    try
                    {
                        StartupCount.Reset();
                        File.WriteAllText(watchdogExitSignalFile, "exit");
                        if (watchdogProcess != null && !watchdogProcess.HasExited) watchdogProcess.Kill();
                    }
                    catch { }

                    try
                    {
                        var tip = new System.Threading.Thread(() =>
                        {
                            try
                            {
                                System.Windows.MessageBox.Show(
                                    "检测到原版 InkCanvasForClass（ICC-CE）正在运行。\n\n" +
                                    "两个白板同时开启会争用触控笔，可能出现画不出线、笔迹跑偏等问题。\n\n" +
                                    "ICC CE Lite 现在退出。请先关闭原版 ICC，再重新启动。",
                                    "ICC CE Lite",
                                    System.Windows.MessageBoxButton.OK,
                                    System.Windows.MessageBoxImage.Warning);
                            }
                            catch { }
                        });
                        tip.IsBackground = true;
                        tip.Start();
                        tip.Join(3000);   // 最多等 3 秒，用户不点也照退
                    }
                    catch { }

                    Environment.Exit(0);
                    return;
                }

                if (!ret && !e.Args.Contains("-m")) //-m multiple
                {
                    LogHelper.NewLog("Detected existing instance");

                    // 检查是否有.icstk文件参数
                    string icstkFile = FileAssociationManager.GetIcstkFileFromArgs(e.Args);
                    if (!string.IsNullOrEmpty(icstkFile))
                    {
                        LogHelper.WriteLogToFile($"检测到已运行实例，尝试通过IPC发送文件: {icstkFile}", LogHelper.LogType.Event);

                        // 尝试通过IPC发送文件路径给已运行实例
                        if (FileAssociationManager.TrySendFileToExistingInstance(icstkFile))
                        {
                            LogHelper.WriteLogToFile("文件路径已通过IPC发送给已运行实例", LogHelper.LogType.Event);
                        }
                        else
                        {
                            LogHelper.WriteLogToFile("通过IPC发送文件路径失败", LogHelper.LogType.Warning);
                        }
                    }
                    // 检查是否有--board参数
                    else if (hasBoardArg)
                    {
                        LogHelper.WriteLogToFile("检测到已运行实例且有--board参数，尝试通过IPC发送白板模式命令", LogHelper.LogType.Event);

                        // 尝试通过IPC发送白板模式命令给已运行实例
                        if (FileAssociationManager.TrySendBoardModeCommandToExistingInstance())
                        {
                            LogHelper.WriteLogToFile("白板模式命令已通过IPC发送给已运行实例", LogHelper.LogType.Event);
                        }
                        else
                        {
                            LogHelper.WriteLogToFile("通过IPC发送白板模式命令失败", LogHelper.LogType.Warning);
                        }
                    }
                    // 检查是否有--show参数
                    else if (hasShowArg)
                    {
                        LogHelper.WriteLogToFile("检测到已运行实例且有--show参数，尝试通过IPC发送展开浮动栏命令", LogHelper.LogType.Event);

                        // 尝试通过IPC发送展开浮动栏命令给已运行实例
                        if (FileAssociationManager.TrySendShowModeCommandToExistingInstance())
                        {
                            LogHelper.WriteLogToFile("展开浮动栏命令已通过IPC发送给已运行实例", LogHelper.LogType.Event);
                        }
                        else
                        {
                            LogHelper.WriteLogToFile("通过IPC发送展开浮动栏命令失败", LogHelper.LogType.Warning);
                        }
                    }
                    // 检查是否有URI参数
                    else if (e.Args.Any(a => a.StartsWith("icc:", StringComparison.OrdinalIgnoreCase)))
                    {
                        string uriArg = e.Args.FirstOrDefault(a => a.StartsWith("icc:", StringComparison.OrdinalIgnoreCase));
                        LogHelper.WriteLogToFile($"检测到已运行实例且有URI参数: {uriArg}", LogHelper.LogType.Event);

                        // 尝试通过IPC发送URI命令给已运行实例
                        if (FileAssociationManager.TrySendUriCommandToExistingInstance(uriArg))
                        {
                            LogHelper.WriteLogToFile("URI命令已通过IPC发送给已运行实例", LogHelper.LogType.Event);
                        }
                        else
                        {
                            LogHelper.WriteLogToFile("通过IPC发送URI命令失败", LogHelper.LogType.Warning);
                        }
                    }
                    else
                    {
                        LogHelper.WriteLogToFile("检测到已运行实例，但无文件参数", LogHelper.LogType.Event);
                    }

                    LogHelper.NewLog("Ink Canvas automatically closed");
                    IsAppExitByUser = true; // 多开时标记为用户主动退出
                    // 写入退出信号，确保看门狗不会重启
                    try
                    {
                        StartupCount.Reset();
                        File.WriteAllText(watchdogExitSignalFile, "exit");
                        if (watchdogProcess != null && !watchdogProcess.HasExited)
                        {
                            watchdogProcess.Kill();
                        }
                    }
                    catch (Exception ex) { Ink_Canvas.Helpers.LogHelper.WriteLogToFile("未处理的异常：" + ex.Message, Ink_Canvas.Helpers.LogHelper.LogType.Warning); }
                    Environment.Exit(0);
                }
            }
            else
            {
                if (isUpdateMode)
                {
                    LogHelper.WriteLogToFile("App | 更新模式启动，跳过重复运行检测");
                }
                else if (isFinalApp)
                {
                    LogHelper.WriteLogToFile("App | 最终应用启动，跳过重复运行检测");
                }
                else if (skipMutexCheck)
                {
                    LogHelper.WriteLogToFile("App | 跳过Mutex检查模式启动，跳过重复运行检测");
                }
                else
                {
                    LogHelper.WriteLogToFile("App | 更新过程中，跳过重复运行检测");
                }

                // 在特殊模式下，创建一个临时的Mutex以避免其他检查出错
                string mutexName = isFinalApp ? "InkCanvasForClass CE LTSC Final" : "InkCanvasForClass CE LTSC Update";
                mutex = new Mutex(true, mutexName, out bool tempRet);

                // 额外等待一小段时间确保更新进程完全退出
                await Task.Delay(100);
                LogHelper.WriteLogToFile("App | 特殊模式等待完成，继续启动");
            }

            // 必须在托盘图标注册（ForceCreate）之前清理，否则会把自己刚注册的图标删掉。
            CleanupStaleTrayIcon();
            _taskbar = (TaskbarIcon)FindResource("TaskbarTrayIcon");

            StartArgs = e.Args;

            // 在非更新模式下创建主窗口
            var mainWindow = new MainWindow();
            MainWindow = mainWindow;

            // 主窗口加载完成后关闭启动画面
            mainWindow.Loaded += (s, args) =>
            {
                isStartupComplete = true;
                startupCompleteHeartbeat = DateTime.Now;

                // 启动完成，恢复日志调用栈采集
                LogHelper.SuppressCallerInfo = false;

                // ── LTSC P5 / C5·C7（2026-11-11）─────────────────────────────
                // 原来这里是同步 Reset()，也就是「主窗口一加载完就清零」。
                //
                // 而崩溃重启循环的形状是：
                //   TryRestartWithBreaker → Increment() → count=1 → Process.Start → Exit
                //   新进程 → mainWindow.Loaded → Reset() → count=0
                //   再崩 → Increment() → count=1 → ...
                //
                // 计数永远停在 1，TryRestartWithBreaker 里那个 count >= 5 永远不成立，
                // 熔断形同虚设 —— 这就是社区说的「无限重启」。
                //
                // 修法：只有**稳定运行足够久**才算真启动成功。
                // 判据用「距上次重启记录的时间」：刚重启完就又走到这里，说明是崩溃循环，
                // 不清零；跑够 StableRunBeforeReset 才清。
                _ = ResetStartupCountWhenStable();

                LogHelper.WriteLogToFile($"启动完成心跳已记录");
                LogHelper.WriteLogToFile($"启动时长: {startupStopwatch.Elapsed.TotalSeconds:F2}秒");
            };

            // 入场动画的初始状态必须在 Show() **之前**设好。
            //
            // 踩过的坑：原来只在动画里（Show 之后的 Loaded 回调）设 Opacity=0，
            // 但那时候首帧已经画出来了——用户会看到浮窗在正常位置闪一下，
            // 然后才消失、再从下面滑上来。
            // 现在先把整条浮窗藏起来，等动画开始时从"下方 + 透明"起步。
            bool willPlayIntro = !IsLaunchByFileOrUri(e.Args);
            if (willPlayIntro)
            {
                try
                {
                    var fb = mainWindow.ViewboxFloatingBar;
                    if (fb != null)
                    {
                        fb.Opacity = 0;
                        if (fb.RenderTransform is System.Windows.Media.TranslateTransform tt)
                        {
                            tt.X = 0;
                            tt.Y = FloatingBarIntroAnimation.RiseOffset;
                        }
                        else
                        {
                            fb.RenderTransform = new System.Windows.Media.TranslateTransform(0, FloatingBarIntroAnimation.RiseOffset);
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"入场动画预置状态失败: {ex.Message}", LogHelper.LogType.Warning);
                }
            }

            mainWindow.Show();

            // 浮动工具栏入场动画：主图标先出 → 工具项拉开出现 → 连贯收回正常间距。
            // 挂在 Show() 之后、首帧渲染完成时，此时工具栏完成布局，位置才是准的。
            // 只在真正启动时播一次；RebuildToolbar 之类的重建路径不会触发它。
            if (willPlayIntro)
            {
                // LTSC（2026-11-18）：加 _ = 消 CS4014。
                //
                // 这里的「不 await」是故意的：BeginInvoke 的语义就是排到 UI 队列后立刻返回，
                // 调用方本来就该继续往下走。编译器分不清这是「设计如此」还是「忘了 await」，
                // 所以它警告。
                //
                // 内部有完整 try/catch 并写日志，动画抛异常不会丢。
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        var pos = SettingsManager.Settings?.Appearance?.ToolbarPosition
                                  ?? ToolbarPosition.Left;
                        var horizontal = pos == ToolbarPosition.Left || pos == ToolbarPosition.Right;
                        FloatingBarIntroAnimation.Play(
                            mainWindow.BorderFloatingBarMoveControls,
                            mainWindow.StackPanelFloatingBarRoot,
                            horizontal,
                            // 整条工具栏从屏幕下方滑入，用 ViewboxFloatingBar 作为位移对象
                            mainWindow.ViewboxFloatingBar);
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLogToFile($"启动入场动画异常: {ex.Message}", LogHelper.LogType.Warning);
                    }
                }), System.Windows.Threading.DispatcherPriority.Loaded);
            }

            if (IsFastStartupEnabled)
            {
                _ = RunFastStartupPostRenderTasksAsync(mainWindow);
                _ = Dispatcher.BeginInvoke(new Action(() => _taskbar?.ForceCreate()), DispatcherPriority.ContextIdle);
            }
            else
            {
                WindowTopmostManager.Initialize(mainWindow, skipScan: true);
                _ = Task.Run(() => Dispatcher.Invoke(() => _taskbar?.ForceCreate()));
            }

            // LTSC D-03 自测入口：--test-crash 启动后延迟触发一次真实的 UI 线程未处理异常，
            // 用来验证 CrashAction 三档（静默重启 / 不处理 / 弹窗）是否按用户设置执行。
            // 这是可重复的回归测试开关，不是给老师用的功能；不带这个参数时完全不生效。
            if (e.Args.Contains("--test-crash"))
            {
                LogHelper.WriteLogToFile("[D-03自测] 收到 --test-crash，3 秒后触发模拟崩溃", LogHelper.LogType.Warning);
                _ = Task.Delay(3000).ContinueWith(_ =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        LogHelper.WriteLogToFile("[D-03自测] 现在抛出 UI 线程未处理异常", LogHelper.LogType.Warning);
                        throw new InvalidOperationException("[D-03自测] --test-crash 触发的模拟崩溃");
                    }));
                });
            }

            // ===== LTSC 临时探针（验证完毕后整块删除）=====
            // 用途：ICC 的设置窗是 WPF 自绘，外部 UI Automation 读不到控件树，
            //   --test-crash 之外还需要一条能验证「页面能否真实构造」的路径。
            //   --dump-settings-pages 会把 36 个设置页逐个 new 出来并调用 Loaded，
            //   任何构造期异常（XAML 绑定失败、找不到资源键、控件类型不匹配）
            //   都会被捕获并写进日志。
            // 删除方式：搜 "LTSC 临时探针" 把整段和下面那个方法一起删掉即可。
            // 暴力测试：--stress-settings <轮数>，默认 5 轮 × 36 页 = 180 次构造
            if (e.Args.Any(a => a.StartsWith("--stress-settings")))
            {
                int rounds = 5;
                var idx = Array.FindIndex(e.Args, a => a.StartsWith("--stress-settings"));
                if (idx >= 0 && idx + 1 < e.Args.Length) int.TryParse(e.Args[idx + 1], out rounds);
                if (rounds <= 0) rounds = 5;
                var rr = rounds;
                // 布局到哪一步。排查泄漏时二分定位是哪个调用引入的：
                //   nolayout=0 / measure=1 / arrange=2 / 默认=3
                int layoutMode = 3;
                if (e.Args.Any(a => string.Equals(a, "nolayout", StringComparison.OrdinalIgnoreCase))) layoutMode = 0;
                else if (e.Args.Any(a => string.Equals(a, "measure", StringComparison.OrdinalIgnoreCase))) layoutMode = 1;
                else if (e.Args.Any(a => string.Equals(a, "arrange", StringComparison.OrdinalIgnoreCase))) layoutMode = 2;
                // 抽干到 SystemIdle：区分「真泄漏」和「ContextIdle 队列残留」
                bool drainIdle = e.Args.Any(a => string.Equals(a, "idle", StringComparison.OrdinalIgnoreCase));
                _ = Task.Delay(4000).ContinueWith(_ =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { Ink_Canvas.Helpers.LtscProbe.StressSettingsPages(rr, layoutMode, drainIdle); }
                        catch (Exception ex) { LogHelper.WriteLogToFile("[探针] 压力测试失败: " + ex, LogHelper.LogType.Error); }
                    }));
                });
            }

            // 一个队列操作能钉住多大一块内存
            if (e.Args.Any(a => a == "--probe-pinning"))
            {
                _ = Task.Delay(4500).ContinueWith(_ =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            Ink_Canvas.Helpers.LtscProbe.ProbePagePinning();
                            Ink_Canvas.Helpers.LtscProbe.ProbePagePinningStrict();
                        }
                        catch (Exception ex) { LogHelper.WriteLogToFile("[探针] 钉住测试失败: " + ex, LogHelper.LogType.Error); }
                    }));
                });
            }

            // GC 回收机制：为什么涨、为什么没回收
            if (e.Args.Any(a => a == "--probe-gc"))
            {
                _ = Task.Delay(4000).ContinueWith(_ =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { Ink_Canvas.Helpers.LtscProbe.ProbeGcReclaim(); }
                        catch (Exception ex) { LogHelper.WriteLogToFile("[探针] GC 机制测试失败: " + ex, LogHelper.LogType.Error); }
                    }));
                });
            }

            // 真机路径：反复开关设置窗口，看内存到底涨不涨
            if (e.Args.Any(a => a == "--probe-settings-cycle"))
            {
                int cyc = 5;
                var ci = Array.FindIndex(e.Args, a => a == "--probe-settings-cycle");
                if (ci >= 0 && ci + 1 < e.Args.Length) int.TryParse(e.Args[ci + 1], out cyc);
                if (cyc <= 0) cyc = 5;
                var cc = cyc;
                _ = Task.Delay(5000).ContinueWith(_ =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { Ink_Canvas.Helpers.LtscProbe.ProbeSettingsWindowCycle(cc); }
                        catch (Exception ex) { LogHelper.WriteLogToFile("[探针] 开关窗失败: " + ex, LogHelper.LogType.Error); }
                    }));
                });
            }

            // 决定性对照：ContextIdle 队列没抽干会不会伪造出泄漏
            if (e.Args.Any(a => a == "--probe-idle-drain"))
            {
                _ = Task.Delay(4000).ContinueWith(_ =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { Ink_Canvas.Helpers.LtscProbe.ProbeIdleDrain(); }
                        catch (Exception ex) { LogHelper.WriteLogToFile("[探针] 抽干对照失败: " + ex, LogHelper.LogType.Error); }
                    }));
                });
            }

            // 对照实验：ItemsRepeater vs 原生 ItemsControl，分清是控件漏还是 Measure 漏
            if (e.Args.Any(a => a == "--probe-repeater"))
            {
                _ = Task.Delay(4000).ContinueWith(_ =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { Ink_Canvas.Helpers.LtscProbe.ProbeRepeaterVsItemsControl(); }
                        catch (Exception ex) { LogHelper.WriteLogToFile("[探针] 对照实验失败: " + ex, LogHelper.LogType.Error); }
                    }));
                });
            }

            // 最小复现：单独造 SettingsExpander，看它本身会不会漏
            if (e.Args.Any(a => a == "--probe-expander"))
            {
                _ = Task.Delay(4000).ContinueWith(_ =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { Ink_Canvas.Helpers.LtscProbe.ProbeSettingsExpander(); }
                        catch (Exception ex) { LogHelper.WriteLogToFile("[探针] 复现失败: " + ex, LogHelper.LogType.Error); }
                    }));
                });
            }

            // 暴力测试：--stress-toolbar <轮数>，每轮 40 次连点 + 3 次折叠展开 + 10 次混合乱点
            if (e.Args.Any(a => a.StartsWith("--stress-toolbar")))
            {
                int rounds = 5;
                var ti = Array.FindIndex(e.Args, a => a.StartsWith("--stress-toolbar"));
                if (ti >= 0 && ti + 1 < e.Args.Length) int.TryParse(e.Args[ti + 1], out rounds);
                if (rounds <= 0) rounds = 5;
                var tr = rounds;
                _ = Task.Delay(6000).ContinueWith(_ =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { Ink_Canvas.Helpers.LtscProbe.StressToolbar(tr); }
                        catch (Exception ex) { LogHelper.WriteLogToFile("[探针] 工具栏暴力测试失败: " + ex, LogHelper.LogType.Error); }
                    }));
                });
            }

            if (e.Args.Any(x => x.StartsWith("--ppt-e2e")))
            {
                try
                {
                    int di = Array.FindIndex(e.Args, x => x.StartsWith("--ppt-e2e"));
                    string path = (di + 1 < e.Args.Length) ? e.Args[di + 1] : "";
                    Ink_Canvas.Helpers.LtscProbe.PptEndToEnd(path);
                }
                catch (Exception ex) { LogHelper.WriteLogToFile("PPT 测试异常: " + ex, LogHelper.LogType.Error); }
                Shutdown();
                return;
            }

            // ── 长阻塞保护的两种自检（只给测试用，正常启动走不到）──
            //
            // 正向：窗口内阻塞 3 秒 —— 心跳断 3 秒但在窗口内，不该被判卡死。
            // 反向：窗口只开 1 秒但阻塞 35 秒 —— 窗口过期后必须按真卡死处置，
            //       证明「保护窗口不是万能豁免」。
            if (e.Args.Contains("--grace-probe"))
            {
                LogHelper.WriteLogToFile("App | [grace-probe] 开始：5 秒窗口内阻塞 3 秒");
                ReportHeartbeatFromUiThread();
                BeginBlockingGrace(5000, "grace-probe 正向");
                System.Threading.Thread.Sleep(3000);
                EndBlockingGrace("grace-probe 正向");
                LogHelper.WriteLogToFile(
                    "App | [grace-probe] 结束（上面若没有『主线程卡死』说明窗口生效）",
                    LogHelper.LogType.Event);
                Environment.Exit(0);
                return;
            }

            if (e.Args.Contains("--grace-expire-probe"))
            {
                LogHelper.WriteLogToFile("App | [grace-expire-probe] 开始：1 秒窗口内阻塞 35 秒");
                ReportHeartbeatFromUiThread();
                BeginBlockingGrace(1000, "grace-expire 反向");
                System.Threading.Thread.Sleep(35000);
                // 走到这里说明没被处置。但看门狗在另一个线程上，
                // 它可能已经判了卡死并重启 —— 那就是预期行为。
                LogHelper.WriteLogToFile(
                    "App | [grace-expire-probe] 35 秒后主线程仍活着；若上面出现过『长阻塞保护超时』或『主线程卡死』则是正确处置",
                    LogHelper.LogType.Warning);
                Environment.Exit(0);
                return;
            }

            if (e.Args.Contains("--smoke-test"))
            {
                try { Ink_Canvas.Helpers.LtscProbe.SmokeTest(); }
                catch (Exception ex) { LogHelper.WriteLogToFile("冒烟自测异常: " + ex, LogHelper.LogType.Error); }
                Shutdown();
                return;
            }

            // 退出保险丝的自检子进程（只给冒烟测试用，正常启动走不到）。
            //
            // 装一根 800ms 的保险丝，然后故意睡 30 秒 —— 如果保险丝真的生效，
            // 进程会在约 1 秒内被强杀；没生效就会一直活到被父进程 Kill。
            // 这样验的是「保险丝真的会结束进程」，不是「方法存在」。
            if (e.Args.Contains("--fuse-probe"))
            {
                LogHelper.WriteLogToFile("App | [fuse-probe] 装 800ms 保险丝后故意长时间不退出");
                ArmExitFuse(800);
                Thread.Sleep(30000);
                // 保险丝没生效才会走到这里
                LogHelper.WriteLogToFile("App | [fuse-probe] !! 30 秒后仍未退出 —— 保险丝没生效",
                    LogHelper.LogType.Error);
                Environment.Exit(3);
            }

            if (e.Args.Contains("--check-oobe-preset"))
            {
                _ = Task.Delay(4000).ContinueWith(_ =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { Ink_Canvas.Helpers.LtscProbe.CheckOobePresetWindow(); }
                        catch (Exception probeEx)
                        {
                            LogHelper.WriteLogToFile("[探针] OOBE 自检失败: " + probeEx, LogHelper.LogType.Error);
                        }
                    }));
                });
            }
            if (e.Args.Contains("--dump-scroll"))
            {
                _ = Task.Delay(4000).ContinueWith(_ =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { Ink_Canvas.Helpers.LtscProbe.DumpScrollDiagnostics(); }
                        catch (Exception probeEx)
                        {
                            LogHelper.WriteLogToFile("[探针] 滚动诊断失败: " + probeEx, LogHelper.LogType.Error);
                        }
                    }));
                });
            }
            if (e.Args.Contains("--dump-settings-pages"))
            {
                _ = Task.Delay(4000).ContinueWith(_ =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { Ink_Canvas.Helpers.LtscProbe.DumpSettingsPages(); }
                        catch (Exception probeEx)
                        {
                            LogHelper.WriteLogToFile("[探针] 整体失败: " + probeEx, LogHelper.LogType.Error);
                        }
                    }));
                });
            }
            // ===== LTSC 临时探针结束 =====

            // 处理启动时的URI参数
            string startupUriArg = e.Args.FirstOrDefault(a => a.StartsWith("icc:", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(startupUriArg))
            {
                LogHelper.WriteLogToFile($"App | 处理启动URI参数: {startupUriArg}", LogHelper.LogType.Event);
                // 延迟一点执行，确保窗口初始化完成
                _ = Task.Delay(1000).ContinueWith(_ =>
                {
                    mainWindow.Dispatcher.Invoke(() =>
                    {
                        mainWindow.HandleUriCommand(startupUriArg);
                    });
                });
            }

            _ = RunDeferredStartupTasksAsync();
        }

        private async Task RunFastStartupPostRenderTasksAsync(MainWindow mainWindow)
        {
            try
            {
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                await Task.Delay(1000);

                WindowTopmostManager.Initialize(mainWindow, skipScan: true);
                LogHelper.WriteLogToFile("App | 快速启动模式的应用级延迟任务已开始");
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"App | 快速启动模式延迟初始化失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        private async Task RunDeferredStartupTasksAsync()
        {
            try
            {
                await Task.Delay(IsFastStartupEnabled ? 1200 : 400);

                try
                {
                    await IACoreDllExtractor.ExtractIACoreDllsAsync();
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"释放IACore DLL时出错: {ex.Message}", LogHelper.LogType.Error);
                }

                try
                {
                    // LTSC（2026-11-12）：WinRT 后端已移除，形状识别只走 IACore IPC。
                    if (IpcIACoreClient.Instance.IsHelperExecutableAvailable)
                    {
                        LogHelper.WriteLogToFile("启动 IACore IPC 辅助进程");
                        bool ipcStarted = IpcIACoreClient.Instance.Start();
                        LogHelper.WriteLogToFile($"IACore IPC 辅助进程{(ipcStarted ? "启动成功" : "启动失败")}");
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"启动 IACore IPC 辅助进程时出错: {ex.Message}", LogHelper.LogType.Error);
                }

                try
                {
                    LogHelper.WriteLogToFile("开始注册.icstk文件关联");
                    FileAssociationManager.RegisterFileAssociation();
                    FileAssociationManager.ShowFileAssociationStatus();
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"注册文件关联时出错: {ex.Message}", LogHelper.LogType.Error);
                }

                try
                {
                    LogHelper.WriteLogToFile("启动IPC监听器");
                    FileAssociationManager.StartIpcListener();
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"启动IPC监听器时出错: {ex.Message}", LogHelper.LogType.Error);
                }

                // 记一条系统环境，排查兼容性问题时有用（不上报，只写本地日志）
                LogHelper.WriteLogToFile(
                    $"App | 系统: {Environment.OSVersion.VersionString} ({RuntimeInformation.OSArchitecture})，.NET {Environment.Version}");

            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"启动阶段任务执行失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        private static dynamic _cachedParsedSettings;
        /// <summary>
        /// 缓存 Settings.json 原始文本，供 LoadSettings 复用，避免启动阶段重复磁盘 I/O。
        /// </summary>
        internal static string CachedSettingsJson { get; private set; }

        /// <summary>
        /// 使用已规范化的设置内容更新启动缓存，确保同一启动流程中的后续设置加载不会再次使用旧配置。
        /// </summary>
        internal static void UpdateCachedSettingsJson(string json)
        {
            CachedSettingsJson = json;
            _cachedParsedSettings = JsonConvert.DeserializeObject(json);
        }

        /// <summary>
        /// 一次性读取并缓存 Settings.json 的解析结果，避免启动阶段重复 I/O + dynamic 反序列化。
        /// 同时缓存原始 JSON 文本供 LoadSettings 使用。
        /// </summary>
        private static dynamic ReadSettingsJsonOnce()
        {
            if (_cachedParsedSettings != null) return _cachedParsedSettings;
            try
            {
                var settingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Configs", "Settings.json");
                if (File.Exists(settingsPath))
                {
                    var json = File.ReadAllText(settingsPath);
                    UpdateCachedSettingsJson(json);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"读取 Settings.json 失败: {ex.Message}", LogHelper.LogType.Warning);
            }
            return _cachedParsedSettings;
        }

        private static bool IsFastStartupEnabledFromParsed(dynamic parsedSettings)
        {
            try
            {
                return parsedSettings?["startup"]?["enableFastStartup"] != null &&
                       (bool)parsedSettings["startup"]["enableFastStartup"];
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"检查快速启动设置失败: {ex.Message}", LogHelper.LogType.Warning);
                return false;
            }
        }

        private void TryApplyPreferredLanguageFromParsedSettings(dynamic parsedSettings)
        {
            try
            {
                string preferredLanguage = parsedSettings?["appearance"]?["language"]?.ToString();
                if (!string.IsNullOrWhiteSpace(preferredLanguage))
                {
                    LocalizationHelper.TrySetCulture(preferredLanguage);
                    // TrySetCulture → CurrentCulture setter 内部已调用 SyncCommonResources()，无需重复调用
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"启动时预加载语言失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }


        private void ScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            try
            {
                if (SystemInformation.MouseWheelScrollLines == -1)
                    e.Handled = false;
                else
                    try
                    {
                        ScrollViewerEx SenderScrollViewer = (ScrollViewerEx)sender;
                        SenderScrollViewer.ScrollToVerticalOffset(SenderScrollViewer.VerticalOffset - e.Delta * 10 * SystemInformation.MouseWheelScrollLines / (double)120);
                        e.Handled = true;
                    }
                    catch (Exception ex) { Ink_Canvas.Helpers.LogHelper.WriteLogToFile("未处理的异常：" + ex.Message, Ink_Canvas.Helpers.LogHelper.LogType.Warning); }
            }
            catch (Exception ex) { Ink_Canvas.Helpers.LogHelper.WriteLogToFile("未处理的异常：" + ex.Message, Ink_Canvas.Helpers.LogHelper.LogType.Warning); }
        }

        // 用于设置崩溃后操作类型
        public enum CrashActionType
        {
            SilentRestart,
            NoAction,
            ShowCrashWindow
        }

        /// <summary>
        /// 稳定运行多久才算「真启动成功」，允许清空熔断计数。
        /// 3 分钟：比任何崩溃循环的间隔都长，又不至于让正常用户等太久。
        /// </summary>
        private static readonly TimeSpan StableRunBeforeReset = TimeSpan.FromMinutes(3);

        /// <summary>
        /// LTSC P5 / C5·C7：延迟判断「这次启动算不算成功」。
        ///
        /// 不能像原来那样同步 Reset——那会让崩溃循环的计数永远停在 1
        /// （每次重启后窗口都能加载完，一加载就清零），熔断永远不触发。
        ///
        /// 判据分两段：
        ///   1) 启动那一刻先看「距上次重启多久」。如果不到 StableRunBeforeReset，
        ///      说明是刚崩完又起来了，这一轮不清零。
        ///   2) 再等 StableRunBeforeReset 后复查一次：如果这段时间内没有再次重启
        ///      （时间戳没被 Increment 更新过），才算真的跑稳了，清掉计数。
        /// 这样无论「起来就崩」还是「跑一会儿才崩」，计数都会累加，熔断能生效。
        /// </summary>
        private static async Task ResetStartupCountWhenStable()
        {
            try
            {
                int count = StartupCount.GetCount();
                if (count == 0) return; // 本来就没有计数，不用管

                var since = StartupCount.TimeSinceLastRestart();
                if (since.HasValue && since.Value < StableRunBeforeReset)
                {
                    // 刚重启完又走到这里 —— 崩溃循环进行中，保留计数。
                    LogHelper.WriteLogToFile(
                        $"启动后 {since.Value.TotalSeconds:F1} 秒内又发生了重启，保留熔断计数 {count}/5",
                        LogHelper.LogType.Warning);
                    await Task.Delay(StableRunBeforeReset);
                }

                // 等够时间后复查：期间有没有再次重启？
                var since2 = StartupCount.TimeSinceLastRestart();
                if (since2.HasValue && since2.Value < StableRunBeforeReset)
                {
                    LogHelper.WriteLogToFile(
                        $"稳定观察期内再次重启，保留熔断计数 {StartupCount.GetCount()}/5",
                        LogHelper.LogType.Warning);
                    return;
                }

                if (StartupCount.GetCount() > 0)
                {
                    LogHelper.WriteLogToFile(
                        $"稳定运行超过 {StableRunBeforeReset.TotalMinutes:F0} 分钟，清空熔断计数",
                        LogHelper.LogType.Info);
                    StartupCount.Reset();
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"稳定启动判定失败: {ex.Message}", LogHelper.LogType.Warning);
            }
        }

        /// <summary>
        /// 尝试通过熔断机制静默重启应用：先检查是否达到重启上限，未达则启动新进程并退出当前进程。
        /// 重启上限（5次）内启动新进程；达到上限时弹出提示、重置计数并以非零码退出。
        /// 重启前会通知看门狗退出（写入退出信号文件），避免看门狗二次触发导致双进程启动。
        /// </summary>
        /// <param name="restartReason">用于日志记录的重启原因描述。</param>
        private static void TryRestartWithBreaker(string restartReason)
        {
            StartupCount.Increment();
            int count = StartupCount.GetCount();
            LogHelper.WriteLogToFile($"熔断计数: {count}/5 — {restartReason}", LogHelper.LogType.Warning);

            if (count >= 5)
            {
                MessageBox.Show(
                    UpdateStrings.Msg_RestartLimit,
                    UpdateStrings.Msg_RestartLimitTitle,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                StartupCount.Reset();
                Environment.Exit(1);
                return;
            }

            try
            {
                // 通知看门狗退出，防止看门狗检测到进程退出后二次触发重启
                if (!string.IsNullOrEmpty(watchdogExitSignalFile))
                {
                    try { File.WriteAllText(watchdogExitSignalFile, "restart"); }
                    catch (Exception ex) { Ink_Canvas.Helpers.LogHelper.WriteLogToFile("未处理的异常：" + ex.Message, Ink_Canvas.Helpers.LogHelper.LogType.Warning); }
                }

                // 杀掉看门狗进程，避免竞态
                try
                {
                    if (watchdogProcess != null && !watchdogProcess.HasExited)
                    {
                        watchdogProcess.Kill();
                        watchdogProcess = null;
                    }
                }
                catch (Exception ex) { Ink_Canvas.Helpers.LogHelper.WriteLogToFile("未处理的异常：" + ex.Message, Ink_Canvas.Helpers.LogHelper.LogType.Warning); }

                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                Process.Start(exePath);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"熔断重启启动新进程失败: {ex.Message}", LogHelper.LogType.Error);
            }

            Environment.Exit(1);
        }

        // 心跳相关
        private static DispatcherTimer heartbeatTimer;
        private static DateTime lastHeartbeat = DateTime.Now;
        private static Timer watchdogTimer;
        private static bool isStartupComplete = false;
        private static DateTime startupCompleteHeartbeat = DateTime.MinValue;
        private static DateTime appStartupStartTime = DateTime.MinValue;
        private static volatile bool isAppExiting = false;

        /// <summary>
        /// [调试用] 停止心跳计时器，模拟主线程无响应，下一次守护检查将触发心跳超时重启。
        /// </summary>
        internal static void DebugStopHeartbeat()
        {
            try
            {
                heartbeatTimer?.Stop();
                LogHelper.WriteLogToFile("[Debug] 心跳计时器已手动停止，等待守护检查检测超时", LogHelper.LogType.Warning);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"[Debug] 停止心跳计时器失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>
        /// 启动并管理应用的心跳与守护检查定时器，监测启动阶段与主线程是否无响应，并在符合配置的情况下尝试静默重启应用。
        /// </summary>
        /// <remarks>
        /// - 启动一个每秒更新心跳时间戳的调度定时器和一个每3秒运行的守护定时器。  
        /// - 守护定时器在首次运行的启动阶段若检测到超过两分钟未完成启动，会根据 CrashAction 配置尝试静默重启。  
        /// - 在启动完成后若检测到主线程超过10秒无响应，会根据 CrashAction 配置尝试静默重启。  
        /// - 对连续重启次数有保护：若重启计数达到或超过5次，会弹出提示并停止自动重启（重置重启计数并退出进程）。  
        /// - 在 OOBE（首次引导）展示期间不执行守护检查。  
        /// - 该方法会产生外部可观察的副作用：可能启动新进程并调用 Environment.Exit 终止当前进程，或显示消息框。
        /// - 重启前会等待1秒以确保旧进程资源已释放，避免多实例竞争条件。
        /// </remarks>
        /// <summary>
        /// 从 UI 线程手动报一次心跳。
        ///
        /// 用途：某段代码**明知自己会阻塞 UI 线程**（比如 NHotkey 注册时
        /// CreateWindowEx 可能被杀软/磁盘拖住几十秒），在它前后各报一次，
        /// 把这段阻塞从心跳账上抹掉，避免看门狗把正常启动误判成「主线程卡死」。
        ///
        /// 只在 UI 线程调用（心跳本来就是这个线程的 DispatcherTimer 在更新）。
        /// 从别的线程调会写一个不属于它的时间戳，反而制造假象。
        /// </summary>
        internal static void ReportHeartbeatFromUiThread()
        {
            try
            {
                var dispatcher = Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.CheckAccess())
                {
                    // 调错线程了。不抛，但也别乱写 —— 记一笔，方便发现自己用错。
                    LogHelper.WriteLogToFile(
                        "ReportHeartbeatFromUiThread 从非 UI 线程被调用，已忽略",
                        LogHelper.LogType.Warning);
                    return;
                }
                lastHeartbeat = DateTime.Now;
            }
            catch
            {
                // 心跳这种东西绝不能因为写时间戳失败而影响主流程
            }
        }

        /// <summary>
        /// 长阻塞操作的保护窗口（秒）。非 0 期间看门狗不判「主线程卡死」。
        ///
        /// 为什么需要它：ReportHeartbeatFromUiThread 只能在阻塞**前后**报心跳，
        /// 挡不住「阻塞本身有 50 秒」这种情况 —— 那 50 秒里心跳照样断，
        /// 30 秒一到看门狗还是会把正常启动杀掉。
        ///
        /// 用法：已知会阻塞 UI 线程、且阻塞时长不可控的操作，开一个窗口把它包起来。
        /// **不是**用来掩盖真卡死的：窗口有上限（见 MaxBlockingGraceSeconds），
        /// 超过上限照样判卡死，避免自己把自己永久豁免。
        /// </summary>
        private static long _blockingGraceUntilTicks;
        /// <summary>保护窗口的 Warn 只记一次，避免看门狗每 3 秒刷一条。</summary>
        private static volatile bool _graceWarned;   // Environment.TickCount64 毫秒值
        private const int MaxBlockingGraceSeconds = 120;

        /// <summary>
        /// 声明「接下来 UI 线程会被阻塞预计 ms 毫秒，期间别判卡死」。
        /// 返回值交给 <see cref="EndBlockingGrace"/> 用。
        /// </summary>
        internal static long BeginBlockingGrace(int ms, string what)
        {
            try
            {
                if (ms <= 0) return 0;
                if (ms > MaxBlockingGraceSeconds * 1000) ms = MaxBlockingGraceSeconds * 1000;

                long until = Environment.TickCount64 + ms;
                System.Threading.Volatile.Write(ref _blockingGraceUntilTicks, until);
                LogHelper.WriteLogToFile(
                    $"进入长阻塞保护：{what} 预计最多 {ms}ms，期间不判主线程卡死",
                    LogHelper.LogType.Trace);
                return until;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 结束保护窗口，并把心跳拉到当前时刻（把刚过去的阻塞从心跳账上抹掉）。
        /// </summary>
        internal static void EndBlockingGrace(string what)
        {
            try
            {
                System.Threading.Volatile.Write(ref _blockingGraceUntilTicks, 0);
                lastHeartbeat = DateTime.Now;
                LogHelper.WriteLogToFile($"退出长阻塞保护：{what}", LogHelper.LogType.Trace);
            }
            catch { }
        }

        /// <summary>
        /// 保护窗口内的处置档位。
        ///
        /// 设计要点：保护窗口**不是「完全不看」**，只是「不立刻杀」。
        /// 一版实现是「窗口内直接 return，什么都不做」——那等于把真死锁
        /// 也一起豁免了，用户会面对一个卡死 90 秒没人管的软件，
        /// 比原来 30 秒就处理还糟。所以改成三档：
        /// </summary>
        private enum GraceAction
        {
            /// <summary>没在保护窗口里，按正常规则判。</summary>
            None = 0,
            /// <summary>在窗口内且心跳还在正常跳 —— 什么都不用做。</summary>
            Ok = 1,
            /// <summary>在窗口内但心跳已经断了很久 —— 记日志 + 落崩溃记录，先不动手。</summary>
            Warn = 2,
            /// <summary>在窗口内但断得太久（超过窗口剩余或硬上限）—— 不再豁免，按卡死处理。</summary>
            GiveUp = 3
        }

        /// <summary>窗口内允许心跳断多久还不升级到 GiveUp（秒）。</summary>
        private const double GraceMaxHeartbeatGapSeconds = 75.0;

        /// <summary>
        /// 判断当前该按哪一档处理。调用前需已拿到 sinceHeartbeat。
        /// </summary>
        private static GraceAction EvaluateGrace(TimeSpan sinceHeartbeat)
        {
            try
            {
                long until = System.Threading.Volatile.Read(ref _blockingGraceUntilTicks);
                bool inWindow = until != 0 && Environment.TickCount64 < until;

                if (!inWindow)
                {
                    // 不在窗口里。但如果窗口刚过期且心跳仍然断着，
                    // 说明「说是长阻塞，其实一直没返回」—— 那就是真卡死，按正常规则处理。
                    return GraceAction.None;
                }

                if (sinceHeartbeat.TotalSeconds < 10)
                    return GraceAction.Ok;

                // 断超过 75 秒：即使还在窗口内也不再豁免。
                // 理由：窗口是给「可预期的慢」用的，不是给「永远不返回」用的。
                if (sinceHeartbeat.TotalSeconds > GraceMaxHeartbeatGapSeconds)
                    return GraceAction.GiveUp;

                return GraceAction.Warn;
            }
            catch { return GraceAction.None; }
        }

        private void StartHeartbeatMonitor()
        {
            UpdateCpuUsageSnapshot();

            heartbeatTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            heartbeatTimer.Tick += (_, __) =>
            {
                lastHeartbeat = DateTime.Now;
                UpdateCpuUsageSnapshot();
            };
            heartbeatTimer.Start();

            watchdogTimer = new Timer(_ =>
            {
                if (isAppExiting)
                    return;
                if (IsOobeShowing)
                    return;

                if (!isStartupComplete && appStartupStartTime != DateTime.MinValue)
                {
                    // 启动画面已移除，计时起点统一用 appStartupStartTime。
                    DateTime startTime = appStartupStartTime;
                    TimeSpan elapsedSinceStart = DateTime.Now - startTime;
                    if (elapsedSinceStart.TotalMinutes >= 2)
                    {
                        string restartReason = $"检测到启动假死：应用启动开始{elapsedSinceStart.TotalMinutes:F2}分钟，但未收到启动完成心跳，自动重启。";
                        LogHelper.WriteLogToFile(restartReason, LogHelper.LogType.Error);
                        WriteCrashLog(restartReason, CrashLogKind.Hang);
                        SyncCrashActionFromSettings();
                        if (CrashAction == CrashActionType.SilentRestart)
                        {
                            TryRestartWithBreaker(restartReason);
                        }
                        return;
                    }
                }

                if (isStartupComplete)
                {
                    var now = DateTime.Now;
                    var sinceHeartbeat = now - lastHeartbeat;
                    var sinceStartupComplete = startupCompleteHeartbeat == DateTime.MinValue
                        ? TimeSpan.Zero
                        : now - startupCompleteHeartbeat;

                    if (sinceStartupComplete.TotalSeconds < 30)
                    {
                        return;
                    }

                    // ── 长阻塞保护窗口的分级处置 ──
                    //
                    // 保护窗口是给「已知会阻塞、且时长不可控」的操作用的
                    // （目前只有 NHotkey 注册，杀软扫盘时实测卡过 50 秒）。
                    //
                    // 但窗口内**不能一律不管**，否则真死锁也被一起豁免：
                    // 用户会面对一个卡死 90 秒、看门狗不吭声的软件。
                    // 所以分三档 —— Ok 放过、Warn 记日志但先不动手、
                    // GiveUp 不再豁免按真卡死处理。
                    var grace = EvaluateGrace(sinceHeartbeat);
                    if (grace == GraceAction.Ok)
                    {
                        return;
                    }
                    if (grace == GraceAction.Warn)
                    {
                        // 记一次就够，别在 3 秒一跳的看门狗里刷屏。
                        if (!_graceWarned)
                        {
                            _graceWarned = true;
                            string warnMsg = $"长阻塞保护中，但心跳已中断 {sinceHeartbeat.TotalSeconds:F1} 秒" +
                                             $"（若持续到 {GraceMaxHeartbeatGapSeconds:F0} 秒将按真卡死处理）";
                            LogHelper.WriteLogToFile(warnMsg, LogHelper.LogType.Warning);
                            WriteCrashLog(warnMsg, CrashLogKind.Hang);
                        }
                        return;
                    }
                    if (grace == GraceAction.GiveUp)
                    {
                        // 落到底：窗口说「最多 90 秒」，结果 75 秒还没回过心跳。
                        // 这时候保护窗口已经失去意义，按真卡死处理。
                        string giveUpMsg = $"长阻塞保护超时：心跳已中断 {sinceHeartbeat.TotalSeconds:F1} 秒，" +
                                           $"超过保护上限 {GraceMaxHeartbeatGapSeconds:F0} 秒，按主线程卡死处理。";
                        LogHelper.WriteLogToFile(giveUpMsg, LogHelper.LogType.Error);
                        WriteCrashLog(giveUpMsg, CrashLogKind.Hang);
                        _graceWarned = false;
                        SyncCrashActionFromSettings();
                        if (CrashAction == CrashActionType.SilentRestart)
                        {
                            TryRestartWithBreaker(giveUpMsg);
                        }
                        return;
                    }
                    // grace == None：继续走下面的正常判断

                    if (sinceHeartbeat.TotalSeconds > 10)
                    {
                        // UI 线程卡死与「普通崩溃」不是一回事，要分开处理。
                        //
                        // 普通崩溃：异常已经冒泡到 Dispatcher 之外，UI 线程还能再跑一次
                        //   ShowCrashWindow，所以弹窗档要弹窗、静默档要重启、不处理档只记录——
                        //   三档都成立，D-03 的映射是正确的。
                        //
                        // UI 线程卡死：线程本身已经不处理消息了。此时：
                        //   - 弹窗档的 ShowCrashWindow 排进消息队列也永远不会被执行；
                        //   - 不处理档等于让用户对着黑屏干等到自己关进程；
                        //   - 只有静默重启档本来就该做的事，恰好是对的。
                        // 也就是说，「按档位处置」在卡死场景下只有一档是有效动作。
                        //
                        // 所以卡死超过 ForceRestartAfterSeconds 秒后，不看档位一律强制重启。
                        // 这是「老师的白板必须能自己活过来」压过「尊重用户的崩溃处置偏好」。
                        // 阈值取得比 10 秒长，是因为短暂的 UI 抖动（拖大文件、开设置页）
                        // 也会让心跳慢一拍，那种情况不该直接重启。
                        SyncCrashActionFromSettings();
                        bool hardHang = sinceHeartbeat.TotalSeconds > ForceRestartAfterSeconds;
                        string restartReason = hardHang
                            ? $"检测到主线程卡死 {sinceHeartbeat.TotalSeconds:F1} 秒（超过 {ForceRestartAfterSeconds:F0} 秒阈值），强制重启。原处置方式={CrashAction}。"
                            : $"检测到主线程无响应，即将自动重启。心跳超时 {sinceHeartbeat.TotalSeconds:F1} 秒。";

                        LogHelper.NewLog(restartReason);
                        WriteCrashLog(restartReason, CrashLogKind.Hang);

                        // 卡死：无条件重启。未卡死但已超 10 秒：只有静默档重启。
                        if (hardHang || CrashAction == CrashActionType.SilentRestart)
                        {
                            TryRestartWithBreaker(restartReason);
                        }
                    }
                }
            }, null, 0, 3000);
        }

        // 看门狗进程
        public static void StartWatchdogIfNeeded()
        {
            // 避免递归启动
            if (Environment.GetCommandLineArgs().Contains("--watchdog")) return;
            // 启动看门狗进程
            string exePath = Process.GetCurrentProcess().MainModule.FileName;
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--watchdog " + Process.GetCurrentProcess().Id + " \"" + watchdogExitSignalFile + "\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            watchdogProcess = Process.Start(psi);
        }

        /// <summary>
        /// 作为守护进程监视指定的主进程，并在主进程异常退出时根据配置执行重启或退出操作。
        /// </summary>
        /// <remarks>
        /// 该方法期望命令行参数格式为："--watchdog &lt;pid&gt; &lt;exitSignalFile&gt;"（args[1..3]）。
        /// - 每 2 秒检查一次指定的主进程是否仍在运行；同时检测退出信号文件，若存在则删除该文件并以代码 0 退出守护进程。  
        /// - 当主进程退出时，会同步崩溃处理设置（SyncCrashActionFromSettings）。若启用了 UIA 顶层访问（IsUIAccessTopMostEnabled），守护进程直接退出。  
        /// - 若崩溃动作为 SilentRestart，则增加启动计数并：当连续重启计数达到 5 次及以上时弹出错误对话框、重置计数并以代码 1 退出；否则启动新的主进程实例。  
        /// 方法对内部异常静默处理，并在完成后确保进程退出。
        /// </remarks>
        public static void RunWatchdogIfNeeded()
        {
            var args = Environment.GetCommandLineArgs();
            if (args.Length >= 4 && args[1] == "--watchdog")
            {
                int pid = int.Parse(args[2]);
                string exitSignalFile = args[3];
                try
                {
                    var proc = Process.GetProcessById(pid);
                    while (!proc.HasExited)
                    {
                        // 检查退出信号文件
                        if (File.Exists(exitSignalFile))
                        {
                            try { File.Delete(exitSignalFile); } catch (Exception ex) { Ink_Canvas.Helpers.LogHelper.WriteLogToFile("未处理的异常：" + ex.Message, Ink_Canvas.Helpers.LogHelper.LogType.Warning); }
                            Environment.Exit(0);
                        }
                        Thread.Sleep(2000);
                    }
                    // 主进程异常退出，自动重启前判断崩溃后操作
                    SyncCrashActionFromSettings(); // 同步设置

                    if (IsUIAccessTopMostEnabled)
                    {
                        Environment.Exit(0);
                    }

                    if (CrashAction == CrashActionType.SilentRestart)
                    {
                        TryRestartWithBreaker("看门狗检测到主进程异常退出");
                    }
                }
                catch (Exception ex) { Ink_Canvas.Helpers.LogHelper.WriteLogToFile("未处理的异常：" + ex.Message, Ink_Canvas.Helpers.LogHelper.LogType.Warning); }
                Environment.Exit(0);
            }
        }

        private void App_Exit(object sender, ExitEventArgs e)
        {
            isAppExiting = true;

            // 托盘图标必须显式 Dispose 才会发 NIM_DELETE，否则正常退出也会留下幽灵图标。
            // 放在最前面：后面的清理链任何一环卡住，图标也已经收掉了。
            DisposeTrayIconSafely();

            // 装保险丝：从这里往下都是清理链，任何一环卡住都会留下幽灵进程。
            // 放在托盘图标之后 —— 图标收掉是视觉上最要紧的一步，不能被计时抢在前面。
            ArmExitFuse();

            try { heartbeatTimer?.Stop(); } catch { }
            try { watchdogTimer?.Change(Timeout.Infinite, Timeout.Infinite); watchdogTimer?.Dispose(); } catch { }

            CleanupTerminationMonitoring();

            try
            {
                IpcIACoreClient.Instance.Dispose();
            }
            catch (Exception ex)
            {
                ExceptionHandler.HandleException(ex, "释放 IpcIACoreClient 失败", LogHelper.LogType.Warning);
            }

            try
            {
                if (mutex != null)
                {
                    mutex.ReleaseMutex();
                    mutex.Dispose();
                    mutex = null;
                }
            }
            catch { }

            // 仅在软件内主动退出时关闭看门狗，并写入退出信号
            try
            {
                // 记录应用退出状态
                string exitType = IsAppExitByUser ? "用户主动退出" : "应用程序退出";
                WriteCrashLog($"{exitType}，退出代码: {e.ApplicationExitCode}", CrashLogKind.Exit);

                // 停止性能监测并保存运行记录
                try
                {

                }
                catch (Exception perfEx)
                {
                    LogHelper.WriteLogToFile($"保存性能监测数据失败: {perfEx.Message}", LogHelper.LogType.Warning);
                }

                // 记录本次运行时长（排查卡顿/泄漏时有用）
                LogHelper.WriteLogToFile($"App | 应用运行时长: {(DateTime.Now - appStartTime).TotalMinutes:F1}分钟");

                if (IsAppExitByUser)
                {
                    // 写入退出信号文件，通知看门狗正常退出
                    StartupCount.Reset();
                    File.WriteAllText(watchdogExitSignalFile, "exit");
                    if (watchdogProcess != null && !watchdogProcess.HasExited)
                    {
                        watchdogProcess.Kill();
                    }
                }
            }
            catch (Exception ex)
            {
                // 尝试记录最后的错误
                try
                {
                    LogHelper.WriteLogToFile($"退出处理时发生错误: {ex.Message}", LogHelper.LogType.Error);
                }
                catch (Exception innerEx) { Ink_Canvas.Helpers.LogHelper.WriteLogToFile("未处理的异常：" + innerEx.Message, Ink_Canvas.Helpers.LogHelper.LogType.Warning); }
            }
        }
    }
}

# 上游缺口逐条验证（2026-12-01 晚）

> 目的：把 `UPSTREAM-GAP-2026-11-30.md` 里每一条结论，落到我们自己代码里核实。
> 上一份文档有些结论是「读上游 diff 推出来的」，没在我们这边验证过行为。
> **本文只写核实过的，推翻的写明为什么错。**

## 0. 先说结论

23 个「缺失模块」里，**7 个判错了**（有等价实现，或者根本不是我写的那样）；
5 条缺陷里，**2 条成立、1 条证伪、1 条我误报自己已有、1 条其实是我们早就有的行为**。

真正的净缺口比 1.4 万行小，但**有三条真 bug 之前没被算进缺陷清单**。

---

## 1. 方法

每条四项：能不能复现、判据、改哪里、怎么反向对照。

**尺子先校准**：所有 grep 之前，先用一个「确定存在」的符号试。
`VideoBoothToolItem` 报 2 处、`SmokeTest` 报 3 处、`DllImport` 报 169 处 —— 尺子可用。

**两条判据**：

- 符号名搜不到 ≠ 功能没有。要按**行为关键词**再搜一遍。
  漏了这一步就会把「换了名字的同一件事」判成缺失。
- 代码里有这段 ≠ 行为对。要看它**实际被谁调用**。
  这次抓到一处：方法写得好好的，但只在设置页被调，进放映时不调。

---

## 2. 被推翻的 7 条（我之前判错了）

### 2.1 视频展台：不是 44 行壳，我们有 1500 行

文档原文：「我们只有 `VideoBoothToolItem` 44 行壳 + `ToggleVideoPresenterSidebarPublic`」

**错。** 实际有：

| 文件 | 行数 |
|---|---|
| `MainWindow_cs/MW_VideoPresenter.cs` | 1064 |
| `Helpers/CameraService.cs` | 439 |
| `Controls/Toolbar/FloatingToolbar/Items/VideoBoothToolItem.cs` | 44 |
| `Controls/Toolbar/BoardToolbar/Items/BoardVideoBoothToolItem.cs` | 56 |

`CameraService` 用的是 **AForge.Video.DirectShow**（csproj 里两个真实 NuGet 引用），
有 `VideoCaptureDevice`、`FrameReceived` 事件、旋转、分辨率区间的下上限。
不是壳，是真在取流。

**所以缺口是什么**：不是「展台整个没有」，是**展台的增强能力没有** ——
文档扫描去阴影（CIE-Lab）、透视校正、纸张检测、分级分辨率自适应、专业模式。
上游 3082 行里，`DirectShowCameraService.cs` 1722 行是在做我们**已经有的**取流，
剩下的才是真缺口。

**判据修正**：拿上游整个文件来替换我们的 `CameraService` 是负优化（AForge 换 DirectShow 直写，
等于重写一遍已经能跑的东西）。只该拿增强算法那部分，而且要先审质量。

### 2.2 触摸校准：有等价实现

文档原文：「`TouchCalibrationSession.cs` 251 行，无」

**错。** `Windows/SettingsViews/Pages/AdvancedPage.xaml.cs` 里有完整三步校准：

```
BtnStartCalibrate_Click        起流程，清三个测量值
BorderCalibrate_TouchDown      依次量 笔尖 / 手指 / 手掌 的 Bounds
ApplyCalibratedSettings        写回三个阈值 + TouchMultiplier，存盘
```

量完写进 `NibModeBoundsWidth`、`FingerModeBoundsWidth`、`TouchMultiplier`，
还调了 `SettingsActionHub.OnNibModeBoundsWidthChanged()` 让运行时立刻生效。

**和上游形态不同**（上游是独立 Session 类，我们是页面内三步），功能是同一件。

### 2.3 白板提示：有完整运行时逻辑

文档原文：「`MW_WhiteboardTipsAutoHide.cs` 382 行，半缺（有设置页无逻辑）」

**错。** 运行时逻辑齐全：

| 位置 | 做什么 |
|---|---|
| `MW_Settings.cs:108` | `UpdateChickenSoupTextAsync` 换文案 |
| `MW_Settings.cs:189` | `ApplyChickenSoupPosition` 摆位置 |
| `MW_Settings.cs:358` | `StartChickenSoupAutoRotation` 自动轮换 |
| `MW_FloatingBarIcons.Panels.cs:224` | 白板模式开关判断 |
| `MW_FloatingBarIcons.Panels.cs:245` | 来源 ≠3 的分支 |
| `MW_FloatingBarIcons.Panels.cs:275` | 来源 =3 的分支 |

真缺的只有**「提示自动隐藏」**这一个动作，不是整个模块。

### 2.4 截图统一入口：已经有了

文档原文：「`ScreenshotImageSaveHelper.cs` 118 行，半缺（只有 PPT 面板内局部实现）」

**错。** `MainWindow_cs/MW_Screenshot.cs` 就是统一入口：

```
CaptureAndEnqueueScreenshotSave   捕获到内存 → 后台异步写盘（0.1i 改的原子写）
CaptureScreenshotToBitmap         真正抓图
CaptureAndSaveScreenshot          同步版
SaveScreenShotToDesktop           桌面版
```

所有调用方（热键、浮动栏、托盘、PPT 面板）都走这几个，没有各写一份。

### 2.5 选择框抑制（`ccf4cd3c`）：跟我们无关

文档原文：「**这正是我们套索问题的另一半**……需要核对我们 24 处
`GridInkCanvasSelectionCover.Visibility = Collapsed` 里有没有哪一处实际影响原生 adorner」

**错，而且是典型的按名字联想。** 事实：

- 全仓 `adorner`（不分大小写）在 `.cs` 里 **0 处**（13 处命中全在设置页的
  `DropTargetAdorners.Insert`，是拖放排序用的，两回事）
- `SuppressNativeInkCanvasSelectionAdorners` 全仓 **0 处**
- `GridInkCanvasSelectionCover` 是 `MainWindow.xaml:208` 我们自己写的 `Grid`，
  不是 WPF 的 `InkCanvasSelectionAdorner`

我们从来没碰过原生 adorner。上游那条修的是「他们自己写了一段反射遍历 AdornerLayer
去隐藏原生选择框」，我们**没有那段代码**，所以没有对应的坑。

**套索失效的真实成因**（0.1j 已修）：覆盖层铺满画布、`Visibility` 只在一条路径上复位。
`SyncSelectionCoverVisibility()` 解决的就是这个。和 adorner 无关。

### 2.6 `68340700` 放映时滚轮翻页：我们早就是「改后」的行为

文档原文：「需核对我们的行为」

核对结果：`MW_Hotkeys.cs:17`

```csharp
if (!IsInPPTPresentationMode || currentMode != 0) return;
if (e.Delta >= 120) BtnPPTSlidesUp_Click(null, null);
```

**没有 `!IsAnnotating` 这个条件。** 上游是「原来有 → 删掉」，我们从来就没有。
所以放映时任何工具模式下滚轮都翻页，已达标。

### 2.7 退出保险丝：文档说我们「有」，其实没有

文档原文：「第一条我们**有**（`_exitFuseArmed` 已在 App.xaml.cs）」

**错。** 全仓搜 `exitFuse|ExitFuse` 只有 **1 处命中，是文档自己那一行**。
代码里不存在。

这是我凭记忆写的，没 grep。**这条要记进账本**：写「我们有 X」之前必须搜一遍，
不能因为「印象里做过」就写成已有。

真实状况：`App_Exit`（`App.xaml.cs:1627`）先 `DisposeTrayIconSafely()`，
再做各步清理，但**没有任何超时兜底**。清理链卡住 = 进程残留。

---

## 3. 确认成立的缺陷（3 条）

### 3.1 【真】PPT 四角按钮不跟随全局设置 —— 比文档写的更彻底

文档只说「设置不生效」。实际分三块，问题各不相同：

**透明度：从来不读全局值。**

`Helpers/PPTUIManager.cs:543`

```csharp
_mainWindow.LeftSidePanelForPPTNavigation.SetBarOpacity(ppt.PPTLSButtonOpacity);
```

读的是 `Settings.PowerPointSettings.PPTLSButtonOpacity`（位置自己的原始字段），
不是 `_pptUIManager.PPTLSButtonOpacity`（那个才是解析过全局的值）。
四处全这样（543 / 549 / 567 / 573）。

**位置和缩放：只在「设置页有人动过 + 当时正在放映」时才解析全局。**

`UpdatePPTUIManagerSettings()`（`MW_Settings.cs:490`）里才有
`ppt.PPTLSUseGlobalSettings ? ppt.PPTGlobalButtonOpacity : ...` 这套解析。
它全仓只有两个调用点，都在设置页处理器里：

```
SettingsActionHub.cs:766   OnPPTButtonPositionChanged
SettingsActionHub.cs:866   OnPPTGlobalSettingsChanged
```

而且它的守卫是 `if (_pptUIManager != null && IsInPPTPresentationMode)` —— 不在放映就不执行。
**进放映时没人调它。**

初始化时（`MW_PPT.cs:320-323`）设进 `_pptUIManager` 的是**原始字段**，
透明度那几项压根没设，保持 C# 默认 0.5。

`ApplyPPTNavBarAppearanceFromSettings()`（初始化 + 每次进放映都调）只设字号、
自动隐藏、按压反馈，**不碰位置/透明度/缩放**。

**所以**：默认 `PPTxxUseGlobalSettings = true`，用户改「全局透明度」，
预览窗口（`PPTPageFlipPreviewOverlayWindow.xaml.cs:140` 有正确的全局解析）显示变，
实际翻页栏不变。文档那句「设置能改、预览有效、实际不生效」是对的。

**修哪里**：`UpdateSideButtonStyles` / `UpdateBottomButtonStyles` 改成读管理器解析后的字段；
进放映时补一次 `UpdatePPTUIManagerSettings()`（或把解析逻辑收进 `ApplyAppearanceToAllBars`）。

**反向对照**：把 `PPTGlobalButtonOpacity` 设成 0.1、位置开关设成 true，
进放映量 `LeftSidePanelForPPTNavigation` 的实际 Opacity。改前应仍是 0.5，改后应是 0.1。

### 3.2 【真】PPT 关放映时磁盘 IO 持着锁

`MW_PPT.EventHandlers.cs:1172-1203`

```csharp
lock (_memoryStreams)
{
    for (int i = 1; i <= totalSlidesForSave; i++)
    {
        byte[] allBytes = value.ToArray();
        string filePath = Path.Combine(folderPathForSave, ...);
        if (allBytes.Length > 8)
        {
            File.WriteAllBytes(filePath, allBytes);   // ← 磁盘 IO 在锁内
        }
    }
}
```

这和上游 `14e37786` 修的是同一件事：磁盘忙或杀软扫描时，`_memoryStreams`
被独占几十秒，期间任何持锁访问（切页 `OnPPTSlideShowNextSlide`、退出放映）全卡死。

**这次独立确认，不是照搬**：读的是我们的代码，锁的粒度就写在这里。

**修法**：锁内只做 `ToArray()` 快照成 `List<(int page, byte[] bytes)>`，
出锁再 `File.WriteAllBytes`。

**反向对照**：`_memoryStreams` 上挂一个能卡住的替身（或把目标目录设成慢速网络盘），
另一个线程去 `lock (_memoryStreams)`，量等待时间。改前 = 整个写盘时长，改后 ≈ 0。

### 3.3 【真】托盘「重启程序」点了会直接消失

`MW_TrayIcon.cs:398`

```csharp
Process.Start(new ProcessStartInfo(exePath, "-delay 2000") { UseShellExecute = true });
...
Current.Shutdown();
```

`-delay 2000` **全仓只有这一处出现，没有任何地方解析这个参数**（已 grep 确认）。
新实例启动后立刻走互斥体检查，旧实例还活着 → `ret == false` →
`App.xaml.cs:759` `Environment.Exit(0)`，新实例自己退掉；
接着旧实例 `Current.Shutdown()` 也退了。

**净效果：点了托盘重启，软件消失，没起来。**

同一个文件里 `Helpers/AppRestartHelper.cs` 已经有了正确做法
（`RestartApp` 先 `ReleaseMutexForRestart()` 再启动），只是托盘这条没走它。

**修法**：托盘菜单改调 `AppRestartHelper.RestartWithCurrentPrivileges()`，
和设置页/语言切换一致。

**反向对照**：点托盘重启，看进程数。改前：新旧都不在。改后：新进程在。

---

## 4. 证伪的 1 条

### 4.1 `a569dade` 折叠藏到任务栏后面 —— 我们的公式已经算进去了

文档原文：「浮动栏折叠算任务栏高度（`a569dade`）—— 会藏到任务栏后面，用户能看见」

**证伪。** 折叠走 `MW_AutoFold.cs:246` `ViewboxFloatingBarMarginAnimation(-60)`，
进到 `ViewboxFloatingBarMarginAnimationCore`（`MW_FloatingBarIcons.cs:1507`）：

- `PosXCaculatedWithTaskbarHeight` 默认 **false** → 走 else 分支：
  `screenHeight = screen.Bounds.Height`（1080），`toolbarHeight = GetTaskbarHeight(...)`（本机实测 30）
- `MW_FloatingBarIcons.cs:1612`：
  `pos.Y = screenHeight - MarginFromEdge * scaleY - toolbarHeight`
  `= 1080 - (-60)×scale - 30 = 1050 + 60×scale`

本机实测：1920×1080，WorkingArea 1920×1050，任务栏 30px。

| scale | pos.Y | 屏幕下沿 | 结果 |
|---|---|---|---|
| 1.0 | 1110 | 1080 | 完全在屏外 |
| 0.85（紧凑）| 1101 | 1080 | 完全在屏外 |
| 0.5（最小）| 1080 | 1080 | 顶边贴屏幕下沿，仍在屏外 |
| 0.425（最小×紧凑）| 1075.5 | 1080 | 露出 4.5px，且在任务栏后面 |

只有「最小缩放 + 紧凑模式」同时开，才会在任务栏后面露 4.5px 一条。
这不是「藏到任务栏后面被看见」，是「在任务栏底下露出半条边」，肉眼基本看不出。

另外：`Topmost == false` 时 `MarginFromEdge` 被强制成 -60 且最后直接
`Visibility = Hidden`（`MW_FloatingBarIcons.cs:1841`），位置根本不影响可见性。

**结论**：这条不需要照上游改。照搬反而会重复减一次任务栏高度，把折叠位置抬高 30px。

**这正是 P0-2 那一类错误**：上游的公式和我们的不一样，同样的补丁贴过来会反效果。

**留一条待验**：任务栏在左侧/右侧时 `rcMonitor.Bottom - rcWork.Bottom` 恒为 0，
`toolbarHeight = 0` → `pos.Y = 1080 + 60×scale`，更靠下，没问题。
但**自动隐藏任务栏**没测过，那种情况下 WorkingArea ≈ Bounds，折叠位置会往下多走 30px，
仍然在屏外。判断：不用改。

---

## 5. 其余模块的核实结果

| 模块 | 文档说法 | 核实 | 结论 |
|---|---|---|---|
| `LiquidGlass*` 液态玻璃 | 无 | 全仓代码 0 处（8 处命中全在文档里）| ✅ 确实没有 |
| `WinRTInkHost` / `WetInkOverlay` | 无 | 0 处 | ✅ 确实没有 |
| `PalmContactGroupTracker` | 无 | 0 处；现判定纯面积（`MW_TouchEvents.Gestures.cs:333`）| ✅ 确实没有 |
| `MW_BoardRoaming` 白板漫游 | 无 | 0 处；只有画板缩放 | ✅ 确实没有 |
| `RealtimeInkFrameScheduler` | 无 | 0 处 | ✅ 确实没有 |
| `RenderPacingController` | 无 | 0 处 | ✅ 确实没有 |
| `MemoryBreakdownHelper` | 无 | 0 处；但有 `App.Monitoring.cs` 采集 WorkingSet | ⚠️ 诊断能力部分有 |
| `MessageBoxHelper` | 无 | 0 处；`MessageBox` 调用 75 处散落 | ✅ 确实没有统一封装 |
| `PopupOverflowRoom` | 无 | 0 处 | ✅ 确实没有 |
| `TouchpadManipulation` 触控板手势 | 无 | 0 处（触屏手势有，触控板没有）| ✅ 确实没有 |
| `GlobalFontHelper` | 无 | `GlobalFont` 0 处；字体散在 XAML | ✅ 确实没有 |
| `MW_UndoLongPressClear` | 无 | `UndoLongPress` 0 处 | ✅ 确实没有 |
| `MW_IdleMiniBar` | 无 | `MiniBar` 0 处 | ✅ 确实没有 |
| `PPTThumbnailDiskCache` | 无（只有内存）| `ThumbnailStream` 是 MemoryStream，无磁盘缓存 | ✅ 说法正确 |
| `NameRosterManager` | 无 | 有 `RequirePasswordOnModifyOrClearNameList` 开关和 `SecurityManager` 判断，但找不到名单实体 | ⚠️ 状态矛盾，待查 |
| 视频展台增强（去阴影/透视/纸检）| 「整个展台 44 行壳」| 取流已有 1503 行，增强没有 | ❌ 文档说错了 |
| 触摸校准 `TouchCalibrationSession` | 无 | 有三步校准，等价 | ❌ 文档说错了 |
| 白板提示 `MW_WhiteboardTipsAutoHide` | 半缺 | 运行时逻辑齐全，只缺「自动隐藏」动作 | ❌ 文档说错了 |
| 截图 `ScreenshotImageSaveHelper` | 半缺 | `MW_Screenshot.cs` 已是统一入口 | ❌ 文档说错了 |
| `PPTPageKeyHook` | 有等价 | `LowLevelKeyboardHook` + `PresenterKeyAdapter` | ✅ 说法正确 |

**`NameRosterManager` 这条要单独查**：安全页有一个「改点名名单前要密码」的开关，
`SecurityManager.IsPasswordRequiredForModifyOrClearNameList` 也实现了，
但全仓找不到名单本体。要么是上游那条安全开关搬过来时没带名单功能，
要么名单在别处（可能叫别的名字）。**这个「只有锁没有门」的状态本身就该查。**

---

## 6. 修正后的真实缺口

### 6.1 真缺口（按「在我们这儿有多严重」排）

| 优先 | 项 | 规模 | 状态 | 为什么这个顺序 |
|---|---|---|---|---|
| **1** | 托盘重启失效（3.3）| 改 3 行 | ✅ 已修 `69a83489` | 用户点一下软件就没了，最直接的伤害 |
| **2** | PPT 全局设置不生效（3.1）| 改 30 行 | ✅ 已修 `69a83489` | 设置页能改、预览对、实际不生效 |
| **3** | PPT 关放映锁内磁盘 IO（3.2）| 改 20 行 | ✅ 已修 `69a83489` | 磁盘慢时整个 UI 卡死 |
| **4** | 退出保险丝（2.7）+ 配置原子写 | 新增 130 行 | ✅ 已修 `ddb7ffb8` | 清理链卡住 = 进程残留 |
| **5** | 点名功能整个不存在 | — | ⬜ 待决策 | 见 6.3，不是"补个名单"那么简单 |
| 6 | 手掌擦位置分组 | 511 行 | ⏸ 等班测日志 | 现在动是瞎猜 |
| 7 | 视频展台增强 | 约 900 行 | ⬜ 可开工 | 取流和透视校正已有，只差去阴影+纸张检测 |
| 8 | WinRT 湿墨 | 976 行 | ⛔ 前提不具备 | 见 6.4，我们没有它依赖的墨迹管线 |
| 9 | UInk 1.1 | 3000+ | ⬜ 最后 | 要迁移工具 |
| 10 | 液态玻璃 | 1797 行 | ⬜ 最后 | 纯外观 |

**1-4 已全部做完**，合计约 180 行改动，每条都做了反向对照。

### 6.3 点名功能：不是"缺个名单"，是整个功能没有

第 5 条原来标"待查"。查清了，结论比预想的严重：

| 东西 | 有没有 | 证据 |
|---|---|---|
| 名单数据结构 | ❌ | 全仓没有 `List<string>` 形式的名单字段 |
| 点名界面 | ❌ | `PickName` 只有 2 个空方法（`UpdatePickNameBackgroundsInComboBox` / `UpdatePickNameBackgroundDisplay`） |
| 点名触发入口 | ❌ | URI 处理器 59 个 case，没有点名 |
| 打开的锁 | ✅ | `RequirePasswordOnModifyOrClearNameList` 设置项 + `SecurityManager.IsPasswordRequiredForModifyOrClearNameList` |

**而且那个锁的方法全仓 0 个调用点** —— 定义了，从来没被问过。

所以现状是：安全页有个"改点名名单前要密码"的开关，用户打开它，
但**没有名单可改、没有点名可用**，那条判断永远执行不到。

这不是补名单（192 行）的事，是：
1. 先决定要不要做点名（要不要一个能用的随机点名功能）
2. 要的话，名单存哪、界面在哪、入口在哪
3. 那个闲置的密码判断要么接上、要么删掉 —— **留着是个谎**

### 6.4 WinRT 湿墨：前提不具备，不是"风险大"

文档里我写"要换墨迹管线，风险大"。查完发现比这更根本：

我们已经确认的事实：`InkPresenter` / `InkStrokeContainer` / `Windows.UI.Input`
在全仓 **0 处**；`Ink/Native` 目录不存在；现有墨迹是 WPF `InkCanvas` + `StrokeCollection`（434 处）。

上游那两个文件（`WinRTInkHost` 466 行 + `WetInkOverlayWindow` 510 行）
依赖的是**上游自己那套原生湿墨管线**（52 个文件、跟 `InkTailPredictor` 一整套）。
我们一块都没有。

按约定#17 第②问（它依赖什么前提、我们有没有）：**没有。**
拿过来等于要在 WPF InkCanvas 底下再插一层 WinRT 输入栈，两套墨水模型并存 ——
这不是"风险大"，是**结构上不该这么接**。

要这条只能整条管线一起换，那是几周的工作量，且会重写所有笔迹相关代码（保存、
撤回、选择、套索、形状识别）。当前不做。

### 6.5 视频展台：比我上一版估的少一半

上一版写"约 1500 行增强"。查完发现**透视校正已经有了**
（`MW_VideoPresenter.cs:1012 ApplyPerspectiveCorrection`，AForge 的角点变换）。

实际差的是：

| 能力 | 我们 | 上游 |
|---|---|---|
| 摄像头取流 | ✅ AForge DirectShow | ✅ 自写 DirectShow |
| 透视校正 | ✅ 已有 | ✅ |
| 旋转/分辨率 | ✅ 已有 | ✅ |
| 文档去阴影（CIE-Lab） | ❌ | ✅ `DocumentScanEnhancer` 522 行 |
| 纸张自动检测（四角） | ❌ | ✅ `CpuPaperDetector` 281 + `PaperCornerRefiner` 103 |
| 分级分辨率自适应 | ⚠️ 部分 | ✅ |

**真缺口约 900 行，不是 1500。** 而且去阴影和纸张检测是独立算法，
不依赖上游的取流层，可以单独评估后移植或自己写。

### 6.2 明确不做

- 原生选择框抑制（`ccf4cd3c`）：我们没有那段代码
- 折叠算任务栏高度（`a569dade`）：我们的公式已经算进去了，照搬是负优化
- 滚轮翻页（`68340700`）：我们已经达标
- `Exit` 事件挂载（`e0c639c4`）：`App.xaml.cs:411` 已有

---

## 7. 这次自己犯的错（要记住）

1. **没搜就写「我们有」**。`_exitFuseArmed` 是凭印象写的，全仓只有文档自己那一行。
   判据：写「我们有 X」之前先 grep 一次，指得出文件行号再写。

2. **按名字联想当功能证据**。把 `GridInkCanvasSelectionCover`（我们自己的 Grid）
   当成原生 adorner，推出「`ccf4cd3c` 是我们套索问题的另一半」。
   判据：名字像不等于同一个东西，要看它继承自谁、在谁的命名空间里。

3. **漏了「换个名字的同一件事」**。视频展台、触摸校准、白板提示、截图入口
   四条全是被符号名搜不到判成缺失的，实际都有等价实现。
   判据：符号名搜到 0，必须再用行为关键词搜一遍。

4. **只看到方法存在，没看谁调它**。`UpdatePPTUIManagerSettings` 写得很完整，
   但只在设置页被调、且守卫是「正在放映」——进放映这条路根本没人调。
   判据：一个方法的调用点少于预期时，先问「本该调它的那条路径在哪」。

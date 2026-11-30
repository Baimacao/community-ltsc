# 上游全面差异评估（第二遍 · 2026-11-30）

分叉点 `083f694e`（2026-07-15）之后，
上游 `InkCanvasForClass/community` 的 `net10` 分支累计 **840 个非 merge 提交**。

第一遍按标题关键词过滤，漏了模块。第二遍改成：
**先按改动文件归到 20 个模块 → 逐个模块看完全部标题 → 对 432 条模糊标题按 diff 反查。**

---

# 一、查清的方法

```
① git log --name-only 导出 840 条（含改动文件清单）
② 按主改动文件归到 20 个模块，逐个模块的标题全看完
③ 统计出 432 条标题模糊的（improve:xxx / 代码优化 / add / update / chore）
④ 这 432 条里有 114 条改到了我们的关键文件
⑤ 对 114 条逐个 git show 看 diff 内容
⑥ 每条用 grep 在我们代码里查有没有对应实现
```

第 ③④⑤ 步是这一遍新做的，也是第一遍最大的漏洞。

---

# 二、模块分布（840 条全景）

| 模块 | 提交数 |
|---|---|
| 其他 | 153 |
| 浮动栏/工具栏 | 98 |
| 设置界面 | 91 |
| CI | 84 |
| 原生墨迹/预测 | 65 |
| 视频展台 | 63 |
| 构建/版本 | 59 |
| 插件系统 | 51 |
| 触摸/笔迹输入 | 35 |
| 动画 | 30 |
| 启动/退出 | 27 |
| PPT 联动 | 23 |
| 多语言 | 14 |
| 自动更新 | 10 |
| 设置模型 | 9 |
| 选择/套索 | 8 |
| 形状/绘图 | 8 |
| 主窗口 XAML | 4 |
| 测试项目 | 4 |
| 自动收纳 | 3 |
| 撤销/时间机器 | 1 |

**改动最频繁的 10 个文件**：

```
87  MainWindow.xaml.cs
81  MainWindow_cs/MW_FloatingBarIcons.cs
72  Resources/Settings.cs
70  App.xaml.cs
61  MainWindow_cs/MW_VideoPresenter.cs
59  MainWindow_cs/MW_TouchEvents.cs
50  InkCanvasForClass.csproj
37  MainWindow_cs/MW_PPT.cs
36  Plugins/PluginManager.cs
35  Helpers/AnimationsHelper.cs
```

---

# 三、真缺口（全部已用代码核实）

## ★★★ P0-1. 图片旋转手柄触摸屏用不了

**上游** `664f5a9f`（issue #624）：

```diff
- <Ellipse x:Name="RotationHandle" Width="14" Height="14" ... />
+ <Grid x:Name="RotationHandle" Width="28" Height="28" Background="Transparent">
+   <Ellipse Width="14" Height="14" ... />
```

把 14×14 的圆点包进 **28×28 的透明命中区**。

**我们的现状**（`Controls/ImageSelectionOverlay.xaml` 第 28 行）：

```xml
<Ellipse x:Name="RotationHandle" ... />       ← 14×14 圆点本体
```

而且只有鼠标事件：

```csharp
RotationHandle.MouseLeftButtonDown += BeginRotate;   // 第 88 行
RotationHandle.MouseMove += RotateMove;
```

**没有 Touch 事件。**

**后果**：老师在触摸屏上**根本转不动插入的图片**。14×14 的圆点手指按不住，
而且就算按到了也只响应鼠标。

**修法**：
1. XAML 加 28×28 透明命中区
2. 补 `TouchDown` / `TouchMove` / `TouchUp`
3. 上游 `6c83447d` 还写了「触摸与鼠标互斥」防抖动，一并抄

**判据**：触摸屏上手指按旋转手柄能转，转的时候画面不抖。

## ★★★ P0-2. 翻页按钮在 MTA 上冲 COM

**上游** `8010123e` + `0a8df3ea`：

> Task.Run 跑到 MTA 线程池会触发 RPC_E_WRONG_THREAD，
> 跨单元封送在 PPT 忙于播放动画时超时或掉线。

**我们的现状**（`MW_PPT.cs` 1628、1669 行）：

```csharp
Task.Run(() => _pptManager?.TryNavigatePrevious() ?? false);
```

而我们**自己就有** `RunOnStaAsync`（2532 行），只是这两处没用。

**后果**：PPT 播动画时连点翻页会卡或掉线。

**判据**：连点翻页 20 次不卡，日志无 `RPC_E_WRONG_THREAD`。

## ★★★ P0-3. 手掌擦只靠面积，靠不住

**上游** `be6df7a9` / `d1577a23` / `4f74c681`：
新增 `Ink/PalmContactGroupTracker.cs`，**只靠位置**：

```csharp
// Position-only palm grouping: contact rectangles and pressure are
// deliberately not required.
public int MinimumContacts { get; set; } = 3;
public int WindowMilliseconds { get; set; } = 200;
```

3 个以上触点聚在 200ms 内 → 判定为手掌。

**我们的现状**（`MW_TouchEvents.Gestures.cs` 282、303 行）：
纯面积阈值 —— `boundWidth > BoundsWidth * EraserThresholdValue`

**为什么要紧**：很多触摸屏报的接触面积不准，或者压根不报（恒为固定值）。
面积判定在这些屏上要么误判（正常手指被当手掌），要么不响应。

**但这是大改动**：上游为此新写了一个类 + 改了多处判定 + 加了配置项。
不是抄几行的事。

**暂时动作**：先确认班上的屏报不报面积。**判据**：日志里 `GetTouchBoundWidth` 返回值是不是恒定的。
- 恒定的 → 面积判定无效，必须改位置分组（工作量大）
- 有变化的 → 面积判定能用，先不改

## ★★ P1-1. 触摸/鼠标事件互斥（防抖动）

**上游** `6c83447d`：

> 触摸与鼠标互斥状态，防止触摸屏上系统同时派发 Touch 事件
> 和合成的虚拟 Mouse 事件导致抖动/抽搐

```csharp
private int? _activeTouchDeviceId;
private bool _isMouseInteracting;
```

**我们**：全仓 `grep _activeTouchDeviceId` = 0。

**后果**：触摸屏上拖动/缩放时画面抖。这是 Windows 触摸的常见毛病——
系统会给触摸合成一份鼠标事件，两个都在响应就会抽搐。

**判据**：触摸屏上拖图片/拖元素，画面不抖。

## ★★ P1-2. 托盘幽灵图标

**上游** `385b83da` + `dd303efb`：ICC 被强杀/崩溃后，托盘留一个点不掉的废图标。

**我们**：`MW_TrayIcon.cs` 里 0 处清理。

**注意** `dd303efb` 那条：**不要改托盘图标身份**，只在启动时清理残留。
我们在 `AppUserModelID` 上和上游分开过，改身份会导致任务栏合并。

## ★★ P1-3. 脆弱窗口可见性判断

**上游** `e1d4abb0`：

```csharp
// 被 SW_FORCEMINIMIZE 处理过的窗口仍保留 WS_VISIBLE，但用户已看不到它
return PInvoke.IsWindowVisible(hwnd) && !PInvoke.IsIconic(hwnd);
```

**我们**：`FloatingWindowInterceptor.cs` 一次都没改过（`git log` 计数 = 0），
还是半年前的实现。

**这条和希沃拦截是同一个文件，一起做**。

## ★★ P1-4. 拦截重试与精确匹配

**上游** `e1d4abb0` + `c80405e9`：

> 部分悬浮窗（希沃白板5 的 WPF 悬浮窗）跨进程 ShowWindow 是异步的，
> 单次调用后立即查询 IsWindowVisible 可能仍是 true，因此做多次重试。

> 必须精确匹配 0x16080000：若用子集匹配，全屏授课的主窗口同样满足子集，
> 会被一起隐藏，表现为「白板主程序被杀」。

**第二条特别重要**：上游踩过「用子集匹配把主窗口一起隐藏了」的坑。

**我们**：同一个文件，一次没改。

## ★ P2-1. 崩溃日志没有分类

**上游** `de9011c9`：给崩溃日志加了统一前缀和分类：

```
[Crash] 捕获非 UI 线程未处理异常: type=..., terminating=...
[Crash] 捕获 UI 线程未处理异常: type=...
[Exit] 进程退出事件: duration=...
```

**我们**：`Helpers/ExceptionHandler.cs` 里 `grep [Crash]` = 0。

**价值**：老师发日志来，能一眼看出是哪种崩溃、是不是终止性的。
现在混在普通日志里。

## ★ P2-2. 截图没有统一落盘入口

**上游** `d0686308`（issue #650）：新建 `截图落盘统一入口`，
按设置选格式（PNG/JPG）、JPG 质量、缩放档位。

**我们**：没有这个类。截图逻辑散在各处。

**顺带**：上游同时把清理列表从 `{".icstk", ".png"}` 扩到加了 `.jpg`。
我们 `DelAutoSavedFiles.cs` 第 10 行还是两项 —— 如果以后加了 jpg 截图，清理会漏。

## ★ P2-3. 截屏保存不是原子操作

**上游** `afe0d9b6`：`atomic stroke save via tmp+File.Replace`

**我们**：0 处。

**后果**：保存到一半断电/崩溃，文件是半个。

## ★ P2-4. 日志文件名格式

我们 `Log_2026-11-23-19-03-54.txt`，日期时间用同样连字符。
上游 `97c44ce1` 改成 `Log_2026-11-23_19-03-54.txt`。

低优先级，但每次排查都多点一下。

---

# 四、两边各修一遍（对比）

## D1. PPT 结束放映 COM 阻塞

| 维度 | 上游 `496aec65` | 我们（11-20） |
|---|---|---|
| 缓存内容 | 名字+路径+页数+状态（4 字段） | 只有路径 |
| 传什么 | `PPTState` 托管快照 | `FullName` 字符串 |
| 并发保护 | `Volatile.Read/Write` | 普通字段 |
| STA 迁移 | 有 | 无 |

**思路完全一样**（缓存元数据，不在结束时问 COM）。
**可以借一条**：`Volatile` 保护。我们缓存字段多线程读写，成本两行。

## D2. COM 事件解绑

上游 228 个修复里**没有**。我们 11-20 发现的（`-=` 传新建委托，
COM 认不出，钩子越叠越多导致 PPT 退不掉）是我们独有的。

**我们领先。**

## D3. 选择框抑制 vs 套索

**上游** `ccf4cd3c` 实测：

> `Visibility=Collapsed` 或 `IsHitTestVisible=false` 会让 InkCanvas 的
> 套索状态机完全无法启动。

**我们**：全仓 **24 处** `GridInkCanvasSelectionCover.Visibility = Collapsed`。

**但要说清楚**：那是我们自己的覆盖层，和上游改的 WPF 原生
`InkCanvasSelectionAdorner` 不是同一个东西。**上游结论可能不适用**。

不过「Collapsed 影响状态机」是 WPF 层面的原理，而且 24 处同时中招的话很难查。
**真机验一次**。

---

# 五、已确认我们对的

| 项 | 原因 |
|---|---|
| 退出进程残留 | `App_Exit` 第二行就停 watchdog，插件 IPC 在之后，顺序本来对 |
| 触摸穿透 | `IsUsingWindowChromeRendering` 恒 false，穿透空转，但实际靠 `IsHitTestVisible` 工作，架构不同 |
| 密码哈希 | 上游想改 SHA256，我们注释里已解释为什么不能改（老用户密码全废） |
| 配置写入门闩死锁 | 上游 `6828de37` 加了 `ThreadStatic` 重入保护；我们的 `WithWriteAccess` 是空转直通（进程保护已移除），不存在这个风险 |
| URI 去抖 | `MW_UriHandler.cs` 第 54 行已有去重逻辑 |
| PPT 缩略图磁盘缓存 | 我们 11-20 之后移除了增强预览，不适用 |

---

# 六、明确不做（理由都是上游自己不稳）

| 项 | 提交数 | 理由 |
|---|---|---|
| 原生墨迹系统 | 65 | 上游完整 Revert 过（`84d937c1` + `be312f83 delete:新墨迹系统`）；我们有实时笔锋 |
| 视频展台 | 63 | 特定硬件专用；上游改 63 次，中间 feat→Revert→重做 |
| 插件系统 | 51 | 我们没拿插件体系 |
| 菜单动画 | 30 | 3 天推翻 20 多次（撤销缩放→恢复缩放→再推翻） |
| 主题系统 | 约 30 | 和 iNKORE 冲突；上游 `4d5885bf` 正在把设置窗口从 iNKORE 迁到 HandyControls，说明他们自己也不满意 |
| UIAccess 三阶段 | 5 feat / 4 Revert | Revert 比 feat 多 |
| 漫游 | 约 6 | 我们没这个功能 |
| 自动更新 | 10 | LTSC 刻意不带 |
| UInk 1.1 格式 | 1 大条 | 破坏老文件兼容，要配迁移工具，是大版本的事 |

**可以借思路但不换栈的**：
- `8649a69e`：预测 best-effort 保护，失败不取消整笔 → 我们的实时笔锋该有降级
- `536ef22a`：DComp 零分配 Present → 只看思路

---

# 七、阶段计划

## 阶段 1：触摸屏能用（最重要，1 天）

| 项 | 做什么 | 判据 |
|---|---|---|
| 1.1 | 旋转手柄 28×28 命中区 + Touch 事件（P0-1） | 手指按得住、能转、不抖 |
| 1.2 | 触摸/鼠标互斥（P1-1） | 拖图片/拖元素画面不抖 |
| 1.3 | 套索选择真机测试（D3） | 拖有虚线、松手有选中 |

**为什么放最前**：你一直在说「别忘了触摸屏」。
1.1 是**确定的功能缺失**——触摸屏上转不动图片。

## 阶段 2：PPT 稳定性（半天）

| 项 | 做什么 | 判据 |
|---|---|---|
| 2.1 | 翻页按钮换 `RunOnStaAsync`（P0-2） | 连点 20 次不卡、无 RPC_E_WRONG_THREAD |
| 2.2 | 缓存字段加 `Volatile`（D1） | 编译过、冒烟过 |

## 阶段 3：希沃那套（1 天）

| 项 | 做什么 | 判据 |
|---|---|---|
| 3.1 | cherry-pick `eb2b73d7`（拦截，96 行） | 冲突 ≤ 3 |
| 3.2 | 加 `IsWindowVisibleToUser`（P1-3） | 最小化窗口不被误判成可见 |
| 3.3 | 拦截重试 3 次（P1-4） | 希沃悬浮窗能被隐藏 |
| 3.4 | **精确匹配 0x16080000**（P1-4） | 主窗口不被误伤 |

3.4 特别标注：上游踩过「用子集匹配把主窗口一起藏了」的坑。

## 阶段 4：杂项（看时间）

P1-2 托盘幽灵、P2-1 崩溃日志分类、P2-3 原子保存、P2-4 日志文件名。

## 待定：手掌擦（P0-3）

**先做一件事**：查班上的屏报不报接触面积。
日志里看 `GetTouchBoundWidth` 的返回值变不变。

- 恒定 → 面积判定无效，必须改成位置分组。工作量大（上游为此新写了一个类）
- 有变化 → 面积判定能用，先不动

---

# 八、第二遍比第一遍多查出来的

第一遍漏的，第二遍补上的：

| 项 | 第一遍 | 第二遍 |
|---|---|---|
| 旋转手柄触摸 | 没发现 | **P0-1，确定的功能缺失** |
| 触摸/鼠标互斥 | 没发现 | **P1-1，防抖动** |
| 手掌擦架构差异 | 只说「不适用」 | **P0-3，可能是真问题** |
| 窗口可见性判断 | 没发现 | P1-3 |
| 拦截精确匹配 | 没发现 | P1-4（上游踩过主窗口被误藏） |
| 崩溃日志分类 | 没发现 | P2-1 |
| 截图统一入口 | 没发现 | P2-2 |
| 配置门闩死锁 | 不知道 | 已确认我们不适用 |

**漏的原因**：第一遍按标题关键词过滤，
「improve:UI」「代码优化」「add:issue #624」这类标题里一个关键词都没有，
但 diff 里改的是触摸事件和命中区。

---

# 九、还有一种没查的

**上游重构类 287 个**，我基本没看。

重构通常不改行为，但上游那些 `refactor(toolbar): 收纳/展开收敛为单一状态机`
这种，可能顺手改了行为。标题上说「收敛为状态机」，实际上是修了状态机 bug。

要看的话得逐个 diff，工作量是这一遍的 2-3 倍。

**判断**：现在不做。等阶段 1-4 做完，如果还有问题再回头查。

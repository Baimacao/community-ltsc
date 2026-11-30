# 上游差异评估（2026-11-30）

分叉点 `083f694e`（2026-07-15，版本号更新）之后，上游 `InkCanvasForClass/community` 的 `net10` 分支
累计 **840 个非 merge 提交**，我们在这条线上有 306 个。

分类：

| 类型 | 数量 |
|---|---|
| 重构 | 287 |
| 修复 | 228 |
| 功能 | 137 |
| 其他 | 108 |
| 杂务 | 68 |
| 文档 | 12 |

下面只挑**和我们有关**的。判断标准是三条：
1. 我们有没有同样的问题（修）
2. 功能是不是我们已经有了、或者对我们冗余
3. 都有的话，哪个实现更好

---

# 一、同一个问题，两边各修了一遍

## A1. PPT 结束放映时 COM 阻塞 —— 上游也踩了，思路和我一致

上游提交 `496aec65`（2026-11-01）：`fix: 避免 PPT 结束放映时 COM 阻塞`

> 缓存演示文稿元数据并在结束事件中传递托管快照，避免释放阶段读取失效 RCW。
> 将结束放映移到后台 STA，取消预览导出并移除同步 UI 回调。

**我在 11-20 做的**（0.1d）：缓存路径字符串，事件里传 `FullName` 而不是 COM 对象，
不在结束放映时问 COM。

**对比**：

| | 上游 | 我们 |
|---|---|---|
| 缓存内容 | 名字 + 路径 + 当前页数（`PPTState` 快照） | 只有路径 |
| 缓存时机 | `UpdatePresentationMetadataCache` | `OnComPresentationOpen` + 轮询兜底 |
| 额外处理 | 结束放映移到后台 STA、取消预览导出 | 无 |
| 并发保护 | `Volatile.Read/Write` | 普通字段 |

**结论**：思路一样，上游更完整。但我们的场景窄（只需要路径算哈希），
不做 STA 迁移也能用。**不建议照搬**，理由后面写。

## A2. COM 事件解绑失效 —— 上游没修，我们修了

上游 228 个修复里**没有**这条。我 11-20 那个 bug
（`-=` 传新建委托，COM 认不出）是我们独有的。

**结论**：这条我们领先，不用动。

---

# 二、我们该拿的修复

## B1. 希沃悬浮窗拦截（`eb2b73d7`）★ 优先级最高

```
Ink Canvas/Helpers/FloatingWindowInterceptor.cs | 96 +++++++++++++++++++++++--
```

**关键事实**：这个文件我们**一次都没改过**（`git log MB..HEAD` 计数 = 0），
上游在那里加了 96 行。

**这意味着**：老师用希沃一体机时，希沃自己的悬浮窗会挡在 ICC 上面。
我们的拦截还是半年前那版。

**动作**：把这个提交 cherry-pick 过来，看出多少冲突。
**判据**：希沃机器上悬浮窗不再遮挡；我们自己的浮动栏不受影响。

## B2. DPI 变化导致未处理异常（`cd25ec5a`）

```
Ink Canvas/MainWindow.xaml.cs | 5 ++++-
```

上游加了 DPI 变化的异常捕获。我们 `MainWindow.xaml.cs` 有 43 个提交，
但不确定覆盖了这条。

**动作**：看上游那 5 行改了什么，比对我们有没有对应位置。
**判据**：改分辨率/外接显示器后不弹未处理异常。

## B3. Settings.json 替换失败导致保存中断（`3bbb9d6d`）

```
修复 Settings.json 替换失败时保存中断
```

这个和我们的 `CleanupObsoleteSettings` 属于同一类问题——
**配置保存失败路径没兜住**。

**动作**：查上游怎么写，比对我们的 `SaveSettingsToFile`。
**判据**：磁盘只读/被占用时，保存失败要明说，不能静默丢配置。

## B4. 退出后进程残留（`d0189b61` + `b0c423b9`）—— 已查，我们不受影响

```
fix(exit): 彻底消除退出后进程残留
  App_Exit 将 StopWatchdog 提前到插件卸载之前
```

上游的问题：StopWatchdog 排在插件 Dispose 之后，插件一慢/卡死就留一个同名进程。

**已查我们的 `App_Exit`**（2026-11-30 核实）：

```csharp
isAppExiting = true;
heartbeatTimer?.Stop();
watchdogTimer?.Change(Infinite, Infinite);   // ← 第二行就停了
watchdogTimer?.Dispose();
CleanupTerminationMonitoring();
IpcIAClient.Instance.Dispose();              // 插件 IPC 在之后
```

**结论**：我们的顺序已经是对的（watchdog 在最前面停）。
而且我们没有插件系统，不存在「插件 Dispose 卡死」这个场景。

**这条划掉，不用做。**

## B5. 插件加载复用宿主 SDK 实例（`bd3466f4`）

```
fix(plugin): 插件加载复用宿主 PluginSdk 实例，修复入口类识别失败
```

我们**没有 Plugins 目录**，插件系统整个没拿。

**结论**：跳过。除非以后要接上游插件，那时候连整个 Plugin SDK 一起拿。

---

# 三、功能对比

## C1. 菜单弹出/收起动画（大量提交，20+ 个）

上游 11-21 到 11-23 那批 `fix(ui)` 绝大部分是**同一个功能反复调**：
菜单偏下、菜单偏小、第二次打开无动画、收起闪帧、打断跳变……

**我们有吗**：没有。`grep 菜单动画` = 0 结果。

**要不要加**：**不加**。理由三条：
1. 这批提交本身在反复推翻自己（`撤销菜单缩放动画` → `恢复缩放动画`），
   说明是个泥潭，上游在那里改了 20 多次
2. 我们的浮动栏用的是 iNKORE，动画体系不同，照搬要重写
3. 老师上课在乎的是「点得到」，不是「弹得漂亮」

**但它们踩的坑值得记下来当判据**：
- 动画不能用 `HoldEnd` 残留压住下一次（`5129d6ad`）
- 收场变形会污染下一次打开的布局测量（`0dea7230`）
- 打断时要从**实际视觉值**接续，不能从理论值（`8de780e3`）

## C2. 视频展台（booth，20+ 个提交）

上游做了一整套：文档扫描增强、DPI 自适应、GPU 梯形矫正、
外部导入降分辨率、照片矫正加速……

**我们有吗**：有工具项（`VideoBoothToolItem.cs`），但可能只是入口。

**结论**：**不拿**。这套是给特定硬件（希沃展台）用的，
我们是 LTSC 分支，面向的是「能省就省」的教室电脑。
而且上游在这块改了 20 多次，说明稳定性还没到底。

**但有一条值得单独看**：`b9f79077` —— `优化展台摄像头预览下的墨迹书写卡顿与断触问题`。
如果这根因是通用的（不是展台专有），我们可能也有。

## C3. 套索选择修复（`ccf4cd3c` + `920740db`）★ 值得细看

上游实测发现一个反直觉的事实：

> `Visibility=Collapsed` 或 `IsHitTestVisible=false` 会让 InkCanvas 的
> 套索状态机完全无法启动（StartLasso 不执行）
> ——拖动无虚线反馈、松手不触发 SelectionChanged、GetSelectedStrokes 恒为空

**我们的情况**：搜不到 `adorner.Visibility` 这种写法，
我们用的是自己的 `GridInkCanvasSelectionCover`（1401 行的手势文件）。

**但风险还在**：我们的 `MW_SelectionGestures.cs` 有 136 行、172 行、558 行三处
`GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed`。
如果那个 Grid 和 InkCanvas 的套索状态机有耦合，同样会中招。

**动作**：真机测一次套索选择（触屏 + 鼠标各一次）。
**判据**：拖动有虚线、松手有选中、`GetSelectedStrokes` 非空。
不通过就是同一个 bug。

## C4. 触摸穿透（`1397059e`）

```
Ink Canvas/Helpers/PerformanceTransparentWin.cs | 9 +++++++--
Ink Canvas/MainWindow_cs/MW_PalmEraser.cs        | 4 ++++
```

`PerformanceTransparentWin.cs` 我们改过 1 次（就是 11-20 那次查 COM 时看的）。

**已核实（2026-11-30）**：我们的 `IsUsingWindowChromeRendering` **确实恒返回 false**：

```csharp
public bool IsUsingWindowChromeRendering => false;   // 第 22 行
```

而 `SetTransparentHitThrough`、`SetTransparentNotHitThrough`、
`SourceInitialized`、`WindowChromeStyleHook` 四个入口第一句都是
`if (!IsUsingWindowChromeRendering) return;`。

**也就是说整个穿透机制在我们这里是空转的** —— 那些方法被调用，
但一行都不执行。注释里写着「WindowChrome 渲染模式已移除（会引发稳定性问题）」。

**上游那 9 行改了什么**（已查 `1397059e`）：

```diff
+ var decorator = new FrameworkElementFactory(typeof(AdornerDecorator));
- root.AppendChild(presenter);
+ decorator.AppendChild(presenter);
+ root.AppendChild(decorator);

- else if (msg == NcHitTest && _transparentHitThrough)
+ else if (msg == NcHitTest && _transparentHitThrough
+          && ContentDialog.GetOpenDialog(this) == null)
```

两件事：
1. 给窗口模板加 `AdornerDecorator`（让 Adorner 能画在窗口上）
2. **弹出 ContentDialog 时临时关掉穿透**，否则对话框点不到

**关键**：这条改动的前提是「穿透真的在工作」。
而我们的 `IsUsingWindowChromeRendering` 恒 false，穿透整个是空转 ——
所以上游这条对我们**不适用**，因为压根没进到那个分支。

**但反过来暴露一个问题**：我们的穿透是假的，那
`SetTransparentHitThrough` 被调用时，实际什么都没发生。
点页码切穿透、鼠标穿透这些功能，靠的是 `inkCanvas.IsHitTestVisible = false`
而不是窗口级穿透（11-20 查过 `WS_EX_TRANSPARENT = false`，对上了）。

**结论**：不是 bug，是既成架构。但注释里「WindowChrome 渲染模式已移除（会引发稳定性问题）」
说的稳定性问题是什么，值得单独查一次 —— 现在没人知道那句话的依据。

## C5. 手写预测（`1963e7b7`、`2b363125`）

```
fix(ink): add prediction point models required by synced InkTailPredictor
Fix popup DPI and prediction smoothing
```

上游在接 `InkTailPredictor`（笔迹预测，降低书写延迟）。

**我们有吗**：没有。我们有实时笔锋（`MW_TouchEvents.Realtime.cs`），
是另一套实现。

**结论**：**不拿**。两套笔迹渲染不能混。
但可以看上游怎么处理「预测点模型」，我们那套如果缺平滑，可以借思路。

## C6. UInk 1.1 设为默认保存格式（`7c298006`）

上游把墨迹保存格式换成了 UInk 1.1。

**我们有吗**：没有。我们用 `.icstk`（`StrokeCollection` 序列化）。

**结论**：**不拿，至少现在不拿**。这是文件格式变更，
一旦改了，老师之前的笔迹文件全读不了。要做也得配一个迁移工具，
而且是**大版本**的事，不是日常修补。

---

# 四、阶段计划

按「值不值得做」排序，每条带判据。

## 阶段 1：拿在手上的修复（预计 1 天）

| 项 | 做什么 | 判据 | 如果判据不满足 |
|---|---|---|---|
| 1.1 | 套索选择真机测试（C3） | 触屏+鼠标各一次，拖动有虚线、松手有选中 | 没虚线就是同一个 bug，照 `ccf4cd3c` 修 |
| 1.2 | ~~查 StopWatchdog 顺序~~ **已查完**（B4） | 它排在第二行，插件 IPC 在之后 | 顺序已经是对的，不用动 |
| 1.3 | ~~查穿透是否空转~~ **已查完**（C4） | 恒 `false`，穿透确实空转 | 已确认是架构取舍，不用修。但注释说的「稳定性问题」要查依据 |
| 1.4 | 查 DPI 处理（B2） | 改分辨率/外接屏后无未处理异常 | 有异常就补捕获 |

**为什么先做这些**：都是「查一次就知道有没有」，不需要大规模改动。

**已经查完的两条**（这次当场验的，不用再排）：
- 1.2 StopWatchdog 顺序 —— 对的，第二行就停，插件 IPC 在之后
- 1.3 穿透是否空转 —— 恒 false，确实空转。**但这是架构取舍不是 bug**，
  因为我们的「穿透」实际靠 `inkCanvas.IsHitTestVisible = false`，
  不是窗口级 `WS_EX_TRANSPARENT`。11-20 查过窗口扩展样式，对上了。

**真要做只剩两条**：套索选择真机测试（1.1）、DPI 处理（1.4）。

## 阶段 2：拿上游的修复（预计 1-2 天）

| 项 | 做什么 | 判据 |
|---|---|---|
| 2.1 | cherry-pick `eb2b73d7`（希沃悬浮窗拦截，96 行） | 冲突数 ≤ 3 处；希沃机器上悬浮窗不再遮挡 |
| 2.2 | 抄 `3bbb9d6d` 的配置保存兜底（B3） | 磁盘只读时保存失败有日志、不静默 |
| 2.3 | 抄 `b9f79077` 的墨迹卡顿修复（如果根因通用） | 摄像头预览下写字不卡 |

**为什么放到阶段 2**：需要真机验证（希沃机器、摄像头），
阶段 1 那些在开发机上就能查。

## 阶段 3：记经验，不动代码（不做也行）

上游那 20 多个菜单动画提交，可以提炼成三条判据写进文档：

1. 动画不能用 `HoldEnd` 残留压住下一次
2. 收场变形会污染下一次的布局测量
3. 打断时从实际视觉值接续，不从理论值

**为什么不做**：我们不打算做那套动画系统。但以后谁碰动画，这三条能省一轮。

## 明确不做的

| 项 | 理由 |
|---|---|
| 菜单动画系统（C1） | 上游自己反复推翻 20+ 次；我们用 iNKORE，体系不同 |
| 视频展台完整功能（C2） | 特定硬件专用；上游改了 20+ 次还在调 |
| InkTailPredictor 笔迹预测（C5） | 和我们的实时笔锋冲突，两套不能混 |
| UInk 1.1 保存格式（C6） | 破坏老文件兼容，得配迁移工具，是大版本的事 |
| 插件 SDK（B5） | 我们整个插件系统没拿 |

---

# 五、没查透的（诚实说明）

这份评估**没有**把 840 个提交逐个读完。做法是：

1. 按关键词过滤出 228 个修复和 137 个功能
2. 人工扫标题，挑出和 PPT / 墨迹 / 退出 / 选择 / 触摸相关的
3. 对挑出来的看 diff

**漏掉的可能是**：标题里没有明确关键词、但实际影响我们功能的提交。
比如重构类 287 个我基本没看——那里面可能藏着行为变更。

**如果要更彻底**，下一步可以：
- 按**文件**比对——把上游改过的文件列表和我们改过的取交集，
  交集里的每个文件再逐个看。这比按标题过滤准。
- 但那工作量是这次的 3-4 倍。

要我做的话说一声。

---

# 六、这次的判断依据（写给自己）

**判断「该不该拿」的三条，不是「上游改了所以我们要改」**：

1. **我们有没有同样的 bug** —— 有就是修，没有就不动
2. **功能是不是冗余** —— 已经有了就对比实现，不是简单替换
3. **上游自己稳不稳** —— 一个功能被上游改了 20 多次，说明还在泥潭里，
   现在拿就是接一个半成品

第三条这次特别重要。菜单动画和视频展台这两块，
上游提交数多到反常，那不是在打磨，是在反复推翻。

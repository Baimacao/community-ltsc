# 上游动画实现 vs 我们：对比审计（2026-12-01）

> 只审计，不动手。等决定要不要吸收。
> 审计对象：上游 `origin/net10` 的 Motion 体系，对照我们 `Helpers/` 下四个动画文件。

---

## 0. 结论先说

**我们的动画底层比以为的好，上游的整体设计比我们的好。**

具体说：

- **弹簧引擎本身，我们不输。** 我们有自己的固定子步长积分、速度继承、
  Rendering 钩子自动摘除，而且修过一个上游没有的坑（静态字典导致的内存泄漏）。
- **上游强在三件我们没有的事**：可测试的纯数学内核、全局速度倍率、
  以及异步动画的兜底机制（防止动画挂住导致状态机卡死）。
- **上游弱在一件我们做得更对的事**：驱动器的复用与去重。
- 液态玻璃按你说的不做，已从待办剔除。

---

## 1. 规模对照

| | 我们 | 上游 |
|---|---|---|
| 核心动画文件 | `AnimationsHelper.cs` 683 + `SpringAnimator.cs` 501 + `FloatingBarIntroAnimation.cs` 373 + `FloatingBarFoldAnimation.cs` 274 = **1831** | `AnimationsHelper.cs` 935 + `SpringSolver.cs` 148 + `SpringMotion.cs` 234 + `PopupCurve.cs` 363 + `PopupTiming.cs` 46 + `MW_FloatingBarMotion.cs` 317 + `AnimationSpeed.cs` 77 + `AnimationLog.cs` 87 = **2207** |
| 动画测试 | **0** | `SpringSolverTests.cs` 220（11 条） |
| 调用点密度 | 167 处 | 未统计 |

我们不是「没有动画」，是**没有把动画当工程来管**。

---

## 2. 逐项对比

### 2.1 弹簧积分：打平，各有取舍

**我们**（`SpringAnimator.Value.Step`）：

```csharp
int n = (int)(dt / SubStep) + 1;          // 1/240 固定子步
float h = dt / n;
for (...) { vel += (-k*x - c*vel)*h; x += vel*h; }
```

**上游**（`SpringSolver.Advance`）：

```csharp
int steps = Math.Max(1, (int)Math.Ceiling(frameSeconds / DefaultFixedStepSeconds));
double dt = frameSeconds / steps;         // 均分，不是取最小值
```

差别在 `dt / n` 的算法。我们 `(int)(dt/SubStep)+1` 是**向上取整**，
上游 `Ceiling` 也是向上取整，实际等价。都用了半隐式欧拉（先更新速度再用新速度更新位置）。

**结论：这一层打平。** 上游多了一个 `IsDiverged()`（NaN/Infinity 检测），我们没有 —— 见 2.4。

### 2.2 参数化：上游更好懂，我们更好用

**我们**：`SpringPreset(response, damping)`，response 是「无阻尼振荡周期（秒）」。
预设 6 档（Default/Smooth/Snappy/Bouncy/Interactive/Ease）。

**上游**：`SpringSpec(dampingRatio, angularFrequency)`，ω₀ 是角频率（rad/s）。
预设 3 档（Gentle/Standard/Snappy）+ `FromPreset(int)` 越界回落。

数学上 `ω₀ = 2π / response`，两者等价。但：

- **我们的 response 单位是秒**，物理直觉更弱 —— 「0.29 秒的振荡周期」是什么手感？
  要靠调参试出来。
- **上游的 ω₀ 是 rad/s**，配合注释里写死的实测数据
  （「800px 位移下 Gentle 约 800ms、Standard 约 300ms、Snappy 约 230ms」），
  调参时有锚点。

**这一条上游赢：不是代码赢，是注释里那句「800px 位移下实测多少毫秒」赢。**
我们六档预设没有一档写了「这个档位实际多少毫秒收敛」。

### 2.3 测试：上游有，我们没有 ★

上游 11 条测试，全部是纯数学仿真，不开窗口：

| 测试 | 校验什么 |
|---|---|
| `StandardSettlesWithinExpectedWindow` | 800px 位移在 0.2-0.6s 内收敛 |
| `GentleIsSlowerThanStandardAndSnappyIsFaster` | 三档快慢顺序 |
| `StandardOvershootStaysSubtle` | 过冲 < 24px（3%） |
| `CriticalDampingNeverOvershoots` | ζ=1 真的不过冲 |
| `SettlesAtExactTargetWithoutResidue` | 收敛后位置精确等于目标、速度归零 |
| `DroppedFramesDoNotDestabilize` | 60fps 和 15fps 都收敛（固定步长的意义） |
| `LongStallIsClamped` | 超长卡顿被截断 |
| `InitialVelocityIsPreserved` | 打断时动量真的带进去 |
| `AnimationIsMonotonicTowardsTargetForShortMove` | 20px 小位移不过冲 |
| `FromPresetFallsBackToStandard` | 坏配置不会让动画消失 |
| `SnapToLayoutIsImmediate` | 强制落地语义 |

**这是我们最大的缺口。** 我们的弹簧引擎改一个参数，没有任何东西会说
「这个改动让收敛时间从 290ms 变成 800ms」。只能靠肉眼。

而且这几条测试的价值不在于「测出 bug」，在于**把我们声称的手感钉成可验证的数字**。
我上个月改过 `NoOvershootPreset` 的阻尼从 0.78 到 1.0，理由写在注释里
「超过 1.0 会过冲」——但这句话从来没被验证过。

### 2.4 异步兜底：上游有，我们没有 ★★

上游 `SpringTranslateAnimator` 有三层兜底，我们一层都没有：

| 机制 | 上游 | 我们 |
|---|---|---|
| **看门狗定时器** | `MaxMotionDuration = 2.5s`，超时强制落地 | ❌ 无 |
| **发散检测** | `IsDiverged()` → `ForceSettle()` | ❌ 无 |
| **不可见时立即完成** | `if (!_element.IsVisible) CompleteImmediately()` | ❌ 无 |
| **Transform 被换掉时重新挂** | `EnsureTransformAttached()` 每次启动前 | ❌ 无 |

看门狗那条最要紧。上游注释写得很清楚：

> 兜底定时器：`CompositionTarget.Rendering` 依赖合成线程持续出帧，
> 窗口被隐藏/最小化（ThoroughlyHideWhenFolded）或截图冻结时可能不再回调。
> 没有这个兜底，await RunAsync 的调用方会永远等下去 —— 折叠状态机的
> `_foldTransitionRunning` 会卡在 true，之后所有折叠/展开请求都只能排队，
> 表现为「工具栏再也收不起来」。

**我们的情况**：`SpringAnimator` 靠 `OnSettled` 回调驱动状态机，
如果 `CompositionTarget.Rendering` 停了，回调永远不来。

我们有 `ThoroughlyHideWhenFolded` 这个设置（`MW_AutoFold.cs:252`，
开启后折叠时把主窗口 `Visibility.Hidden`）。**这正是上游描述的触发条件。**

我查了我们的 `FloatingBarFoldAnimation.cs` 和 `MW_AutoFold.cs`，
没找到对应的超时兜底。这条要实测：开「彻底隐藏」→ 折叠 → 展开，
看会不会卡在收起状态。

### 2.5 驱动复用：我们做得更对

上游每个元素一个 `SpringTranslateAnimator`（`ConditionalWeakTable` 缓存），
**但因为一个元素只有一个驱动器，所以不存在重复 Step 的问题** —— 结构上就避开了。

我们是全局 `Drivers` 列表 + `Value.Owner` 去重：

```csharp
// 同一个值被 N 个 Driver 每帧各 Step 一次，dt 被累加 N 次，动画速度变成 N 倍
foreach (var v in list) { if (v.Owner == null || v.Owner.IsDisposed) { canShare = false; break; } }
```

**这一条我们要复杂得多，但复杂度是必要的** —— 因为我们的 `Value` 是复用的
（一个 Transform 的 X/Y 两个 `Value` 会挂在多个 Driver 上），
上游一个元素一个驱动器，天然不会有这个问题。

顺带说：我们修过一个上游没有的坑 —— 静态 `Dictionary<object, Value>`
强引用控件导致设置页每轮泄漏 33MB（`SpringAnimator.cs:293-305`）。
上游用 `ConditionalWeakTable` 结构上不会犯这个错。

**结论：各有各的对。我们是「共享 + 去重」，上游是「一个元素一个，不共享」。**
两种都能对，但我们的模式在跨元素同步动画时更灵活（比如浮动栏和侧边栏同时动）。

### 2.6 全局速度倍率：上游有，我们没有 ★

上游 `AnimationSpeed`：`Multiplier` 范围 [0.1, 10]，`Scale(seconds) = seconds / multiplier`。
注释里记了一条实测事实：

> WPF 没有「全局动画速度」的公开开关
> （`Timeline.SpeedRatioProperty` 元数据已注册，`OverrideMetadata` 会抛异常，实测验证）

**我们只有开关（`DisableAllAnimations`），没有速度档位。**

这个功能的实际价值：老师觉得动画太慢/太快时，只能全部关掉或者忍着。
而「0.5 倍速」「1.5 倍速」是很多人会想要的中档。

实现成本很低（一个设置项 + 一个 `Scale()` 入口，所有 `EffectiveDuration` 过一遍），
但要改所有写死时长的调用点。167 处。

### 2.7 菜单动画：上游是一整套曲线体系，我们是零散缓动

**上游**（`PopupCurve` + `PopupTiming`，共 409 行）：

- 把「菜单从按钮里长出来」这件事拆成 `progress → 缩放 + 位移` 的纯函数
- 曲线从 Inkeys 的 `EaseOutBack` 移植，并证明 `EaseInBack(t) ≡ 1 - EaseOutBack(1-t)`
  —— 所以「收起 = 同一条曲线倒放」，打断时天然连续
- 起点缩放按菜单自身宽度算（`CompactWidth = 58`，对齐浮动栏按钮尺寸）
- `PopupTiming` 单独管时钟：单帧上限 40ms、打断时沿用当前时长不换

**我们**（`SidePannelMarginAnimation` 等）：

- 直接 `CubicEase` + 固定时长 `0.30` 秒
- 打断靠 `_sidePanelAnimVersion` 版本号丢弃旧动画（**旧动画直接扔掉，不接速度**）
- 时长写死在各个调用点

差别最明显的一处：**我们的打断是「丢掉重来」，上游是「翻转方向、保留速度」。**
用户快速连点折叠/展开时，我们的表现是「每次从头开始」，上游是「弹回去」。

### 2.8 动画专用日志：上游有，我们没有

`AnimationLog.cs` 87 行，两条约束：

1. **只记状态变化点**（打开/收起/完成/打断），不记逐帧
2. **每个菜单每秒最多 8 条**，超限静默丢弃

上游注释说得很直接：「动画路径一旦高频写日志，会直接拖垮帧率（此前就发生过）」。

我们排查动画问题时用的是通用 `LogHelper`，那玩意有调用栈捕获和文件权限操作。

---

## 3. 这次审出来的我们自己的问题

### 3.1 【真】侧边栏动画等 600ms，但动画只有 300ms

`MW_AutoFold.cs:701`：

```csharp
double sidePanelSeconds = isNoAnimation ? 0 : 0.30;   // 第 672 行，动画 300ms
...
await Task.Delay(600);                                 // 第 701 行，等 600ms
```

**白等 300 毫秒。** 而 `ViewboxFloatingBarMarginAnimation` 那边在 0.1j 已经改成
「按真实动画时长等」（`AnimationsHelper` / D-21 注释：原来也是写死 200ms，
后来发现动画是 350ms，改成回传实际时长）。侧边栏这条漏了。

影响：折叠/展开的整套流程被这条 600ms 拖住，连点时的响应会迟滞。
不是崩溃级问题，但和「同一件事两边两种做法」的性质一样 —— 属于技术债。

### 3.2 【真】「彻底隐藏」时折叠动画可能永远收不回来

见 2.4。这条原来我标「待验」，查完代码可以定性了。

**链路**：

```
FoldFloatingBar (MW_AutoFold:226)
  → isFloatingBarChangingHideMode = true          // :228
  → ViewboxFloatingBarMarginAnimation(-60)        // :246，弹簧起跑
  → if (ThoroughlyHideWhenFolded) this.Visibility = Hidden   // :252-257
```

**关键时序**：`Visibility = Hidden` 在 `ViewboxFloatingBarMarginAnimation(-60)` **之后**
立即执行。而弹簧还没跑完，`OnSettled` 回调（`MW_FloatingBarIcons.cs:1783`）
还没触发。

弹簧靠 `CompositionTarget.Rendering` 出帧。窗口 `Visibility.Hidden` 之后，
渲染循环可能不再回调 —— 上游在同样的位置专门加了看门狗，注释原文：

> 窗口被隐藏/最小化（ThoroughlyHideWhenFolded）或截图冻结时可能不再回调。
> 没有这个兜底，await RunAsync 的调用方会永远等下去 —— 折叠状态机的
> `_foldTransitionRunning` 会卡在 true，之后所有折叠/展开请求都只能排队，
> 表现为「工具栏再也收不起来」。

我们对应的卡死点在 `UnFoldFloatingBar`：

```csharp
if (isFloatingBarChangingHideMode) { return; }   // MW_AutoFold.cs:518
```

而 `isFloatingBarChangingHideMode` 的复位在 `ViewboxFloatingBarMarginAnimation`
的收尾里（弹簧 `finished` 回调 → `isViewboxFloatingBarMarginAnimationRunning = false`，
再由 `FoldFloatingBar` 尾部收）。**弹簧不回帧，这个标志就永远是 true，展开请求全部被挡回。**

`UnFoldFloatingBar` 开头虽然会先恢复 `this.Visibility = Visible`（:499-505），
但它在第 518 行就被挡回了 —— **恢复可见性发生在挡回之前，所以窗口会显示出来，
但浮动栏停在屏幕外（`pos.Y ≈ 1110`）。用户看到的是"窗口回来了，工具栏没了"。**

**这一条是 P0 级的**：开启「彻底隐藏」的用户折叠一次之后，浮动栏再也叫不回来，
只能重启软件。

**怎么确认**（我还没实测，但路径是确定的）：
1. 打开「彻底隐藏」
2. 折叠浮动栏
3. 再展开

如果浮动栏没回来 = 命中。注意这一步必须开「彻底隐藏」，默认关闭时不触发
（窗口一直 Visible，渲染循环不断）。

**修法**（不动手，先记着）：给 `FoldFloatingBar` 里那条弹簧加超时兜底 ——
上游的做法是 2.5 秒看门狗，超时直接落地并复位标志。我们可以在
`FoldFloatingBar` 加一个 `Task.Delay` 竞速，或者给 `SpringAnimator` 加全局看门狗
（更彻底，能覆盖所有调用方）。

### 3.3 【真】六档预设没有一个写了实际收敛时间

`SpringAnimator.cs:35-45` 六个预设，注释写的是手感形容（「带一点轻过冲」「弹出、落地带啪的一下」），
没有一个是「800px 位移下约 xxx ms」。

结果是我改阻尼时没有参照系 —— 只能凭感觉说「0.78 接近临界阻尼」。

---

## 4. 建议吸收的东西（按性价比排）

| # | 内容 | 工作量 | 价值 | 要不要拿 |
|---|---|---|---|---|
| **0** | **修 3.2 彻底隐藏后浮动栏叫不回来**（P0）| 1 小时 | ★★★ 用户折叠一次就得重启软件 | **必须先做**，见 §7 |
| **1** | **弹簧仿真测试**（照上游那 11 条的思路，自己写）| 半天 | ★★★ 把声称的手感变成可验证数字 | **要**。但要自己写，不搬注释里的期望值 —— 那是按他们的 ω₀ 标定的，我们的 response 换算过来数值不同 |
| **2** | **看门狗 + 发散检测 + 不可见即完成** | 2 小时 | ★★★ 防状态机卡死 | **要**。而且这正是第 0 项的根治方案，两项可以合并做 |
| **3** | **修 3.1 那个 600ms** | 10 分钟 | ★★ 白等 300ms | **要** |
| 4 | 全局速度倍率 | 1 天（167 个调用点）| ★★ 用户可调 | 看你要不要这个功能 |
| 5 | 统一菜单曲线（progress 驱动、打断不改速度）| 2-3 天 | ★★ 手感提升明显 | 想清楚再做，涉及重构 |
| 6 | 动画专用日志 | 2 小时 | ★ 排查用 | 可以顺手做 |
| 7 | 预设参数改成 ω₀ 表达 | 1 小时 | ★ 可读性 | 可以，但要动 6 个预设和所有调用点 |

**上游那套代码本身质量不错**（纯数学内核、有测试、注释写实测数据），
但它的数值是按 ω₀ 和它自己的位移标定的。第 1 项如果要吸收，
**期望值必须按我们自己的预设重新测，不能抄他们的 0.2-0.6s**。

---

## 5. 明确不要的

- **液态玻璃**（1797 行）：按你的决定，不做。
- **照搬 `SpringSolver`**：我们已经有等价实现，且带速度去重。
  搬过来等于把「共享 + 去重」结构换成「一个元素一个」，是退步。
- **照搬 `PopupCurve` 的 58.0 起点宽度**：那是按上游按钮尺寸标的，
  我们的按钮尺寸不同，要重算。

---

## 6. 一句话总结

我们的动画引擎底子是好的，缺的是**测试**和**兜底**这两件"不体面但救命"的事。
上游在这两件上做得比我们认真，值得学的是这个态度，不是那 900 行代码。

---

## 7. 关于 3.2 这条为什么是 P0

排序理由不是"它能崩"，而是**它的触发条件是一个正常设置**。

`ThoroughlyHideWhenFolded` 是设置页面里的一个开关，不是隐藏功能、不是调试选项。
用户出于「不想让人看见白板在跑」的正当理由打开它，然后折叠一次 —— 浮动栏就再也回不来了。

更糟的是**症状具有误导性**：窗口恢复了、桌面正常、只是工具栏没了。
用户第一反应会是「工具栏被我拖到屏幕外面了」，会去翻设置找位置重置，
而真正的原因是一个布尔标志卡住。

而这个问题在默认配置下**不会出现**，所以自测和班测都不容易撞上 ——
除非专门有人打开那个开关。这正是它危险的地方：低频、高代价、难定位。

对照上游：他们在同一个位置有 `MaxMotionDuration = 2.5s` 的看门狗，
注释里明确点名了 `ThoroughlyHideWhenFolded`。**说明上游踩过这个坑。**

我们不是「没抄到」，是「结构上比上游少了一层兜底」——
我们的弹簧引擎是全局的、靠 Rendering 钩子驱动，
上游是每元素一个、自带看门狗。全局方案更省资源，但少了对单个调用方的保护。


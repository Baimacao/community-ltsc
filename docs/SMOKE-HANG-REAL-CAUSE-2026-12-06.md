# 冒烟卡死：真因是 NHotkey 创建窗口，不是 PushFrame（2026-12-06）

> 前一份文档（`SMOKE-HANG-VERIFIED-2026-12-02.md`）把方向定在 `DrainToIdle` / `PushFrame`。
> **那份方向是错的。** 本文是抓了真实 dump 之后的结论。
> 同时记下我今天两次改错的经过 —— 那两次比结论本身更值得记。

---

## 0. 真因

主线程（UI 线程）栈，`dotnet-dump` 抓于冒烟跑到第 14 条时：

```
IntCreateWindowEx
  ← HwndWrapper..ctor
  ← HwndSource.Initialize
  ← NHotkey.Wpf.HotkeyManager..ctor            ← 卡在这
  ← HotkeyManager+LazyInitializer..cctor
  ← HotkeyManager.get_Current()
  ← GlobalHotkeyManager.RegisterHotkey          (GlobalHotkeyManager.cs:85)
  ← GlobalHotkeyManager.LoadHotkeysFromConfigFile (…:1292)
  ← GlobalHotkeyManager.LoadHotkeysFromSettings   (…:459)
  ← GlobalHotkeyManager.EnableHotkeyRegistration  (…:530)
  ← MainWindow.InitializeGlobalHotkeyManager      (MainWindow.xaml.cs:2593)
  ← RunDeferredStartupPhaseBAsync                 (…:2459)
```

**和 `DrainToIdle`、`PushFrame`、`DispatcherPriority` 一点关系都没有。**

`NHotkey` 第一次访问 `HotkeyManager.Current` 会触发静态构造，创建一个隐藏的
message-only 窗口。那个 `CreateWindowEx` 卡住了，主线程就停在那里，
心跳断了，看门狗判「主线程卡死」并尝试重启 —— 日志里那些
`检测到主线程卡死 39.5/42.4/54.3 秒` 全是这一个原因。

## 1. 为什么只在冒烟时出现

`App_Startup` 是 `async void`，跑在 UI 线程上。它先调 `SmokeTest()` —— 一个**同步**方法，
会一直占着 UI 线程。而 `RunDeferredStartupPhaseBAsync` 的后续部分也排在这个线程上。

正常启动时，UI 线程是空闲的，热键注册该多久就多久。
冒烟时 UI 线程被 `SmokeTest` 和它里面的 `PushFrame` 反复占用，
deferred startup 被挤到一个很糟糕的时机执行，`CreateWindowEx` 就卡住了。

**这不是产品 bug**：正常使用不会走到这个时序。是测试环境自己造成的。

## 2. 我今天两次改错，都要记

### 第一次：把 SystemIdle 改成 Background

看到 `DrainToIdle 实际等了 25704ms`，我判断「SystemIdle 不可达，换成 Background」。
理由写得很像回事：「Background 排在 Rendering 之前」。

**错了。** WPF 的优先级从高到低是：

```
Send > Normal > DataBind > Render > Loaded > Input > Background > ContextIdle > ApplicationIdle > SystemIdle
```

`Render` **高于** `Background`。我记反了。改完冒烟从「偶发失败」变成
「连续三次卡死 39-42 秒」。

### 第二次：改成 Send

意识到 Background 排在 Render 后面，改成 Send（最高优先级）。
想的是「插到队首，泵一转就执行」。

**更糟。** 卡死从 3 次涨到 9 次。

### 两次都错在同一个地方

我一直在「怎么让 PushFrame 能被打断」上做文章，
而**真正的卡点根本不在 PushFrame**。

只要我先抓一次 dump，十秒就能看到栈上是 `NHotkey`。
我却在优先级这个参数上试了两轮，每轮都要重编译 + 跑三次冒烟。

**判据（要记住）**：改了几次没效果时，第一步是抓栈，不是换参数。
之前会话就写过这条（`SMOKE-HANG-VERIFIED` §2.3 引用了 dump 栈），
我今天没照做，反而在同一个问题上又绕了两圈。

## 3. 现在的状态

**代码已回退到 `6dea90b2`（HEAD）。** 我两次改动全部 `git checkout` 掉了。

回退后实测：**仍然会卡在第 14 条**，卡死 18 次（熔断计数刷到 17/5）。
所以这个卡死**不是我引入的，本来就在**。

这也解释了 12-03 那次「14 次里 1 次 FAIL=1」——
不是偶发，是**碰运气**。撞上 deferred startup 的时机就卡，没撞上就过。

## 4. 该怎么办（没做，留给决策）

三个方向，按侵入性从小到大：

### A. 冒烟时不注册热键

`RunDeferredStartupPhaseBAsync` 里 `InitializeGlobalHotkeyManager()` 前加一个判断：
冒烟模式下跳过。

- 改动：1 行
- 代价：热键相关断言会失去前提。但那几条断言验的是「方法接没接上」，不依赖真实注册
- 风险：低

### B. 冒烟测试挪到非 UI 线程

`SmokeTest` 里的 UI 操作全部改成 `Dispatcher.Invoke`。

- 改动：73 处调用点（`DrainToIdle` 32 / `YieldUi` 27 / `PumpWait` 14）
- 代价：大，且改完所有断言的时序语义都变了
- 风险：高

### C. 查清 CreateWindowEx 为什么阻塞

可能是 DPI 感知、UIAccess、或者窗口类注册的问题。

- 改动：未知
- 代价：未知
- 价值：如果这是产品里也会出现的场景（比如开机瞬间注册热键），那值得查

**我倾向 A**：冒烟是自测工具，不该因为「要注册真实热键」而把自己搞挂。
但这是取舍，不是技术必然。

## 5. 一条要写死的判据

> **测试工具的失败，先证明是工具的问题还是产品的问题。**
>
> 冒烟卡死 → 我先假设是测试的问题（DrainToIdle）→ 改了两轮 → 才发现是
> 产品代码的启动流程和测试抢同一个线程。
>
> 如果这真是产品 bug（热键注册在真实使用中也会卡），那我改测试就是**掩盖问题**。
> 所以下一步必须先回答：**正常启动会不会也卡？**

### 这条已经验了（2026-12-06 09:31）

正常启动（`--skip-mutex-check`，不带 `--smoke-test`），跑 40 秒：

```
[09:31:10] 启动完成心跳已记录
主线程卡死次数：0
```

热键注册正常走完，没有卡。

**结论：这是冒烟测试自己造成的时序问题，不是产品 bug。**

判据成立：同一个启动流程，正常路径 0 次卡死，冒烟路径 100% 卡死
（回退后测了 3 次全卡）。差异只来自「UI 线程有没有被 SmokeTest 占住」。

所以方向 A（冒烟时不注册热键）不是掩盖问题，是正确的隔离 ——
冒烟不该因为「要注册真实热键」而把自己搞挂，而热键注册本身在真实路径上是好的。

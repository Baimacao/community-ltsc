# 冒烟测试卡死：交接内容核实（2026-12-02）

> 另一份交接（作者：哌甲酯那侧会话）把问题定位到 `DrainToIdle` 卡在 `PushFrame`。
> 本文是对那份交接**逐条核实**的结果，不是复述。
>
> **有一条结论被推翻，一条被补全，一条被证实。**

---

## 0. 先说核实结论

| 交接里的说法 | 核实结果 | 依据 |
|---|---|---|
| 卡在 `SmokeTest → YieldUi → DrainToIdle → PushFrame` | ✅ 成立 | 交接给了 dump 栈，我无法重跑但栈与代码对得上（`LtscProbe.cs:4768` 走 `PumpFrameWithDeadline`，里面第 448 行是裸 `PushFrame`） |
| `DispatcherFrame.Continue` **跨线程写不进去**，v4 失败是 WPF 实现细节 | ❌ **推翻** | 见 §2。字段确实是跨线程可写的，但 setter 内部**自己**发 `BeginInvoke(Send)` 去唤醒泵。也就是说「写 Continue」这个动作**照样要经过队列**。v4 失败是**逻辑必然**，不是 WPF 的锅 |
| `CRASHLOG-3` 根因不明，最像 `targetFile` 取值早于写入 | ✅ **证实，且找到了决定性证据** | 见 §3。旧崩溃文件里躺着上一次运行的 marker |
| 昨晚 `PASS=122 FAIL=1` | ✅ 成立 | `bin/Debug/AnyCPU/.../Logs/Log_2026-12-01_23-52-39.txt` |
| 昨晚 Release 那版 `PASS=122 FAIL=0` | ✅ 成立，但**它为什么绿现在解释得通** | 见 §3.4。Release 目录当时**没有旧崩溃文件**，所以没踩到 |

**最重要的一条：装那个「看门狗」在当前代码里是无效的，而且它自己会引入新问题。**

---

## 1. 先说当前工作区状态

`Ink Canvas/Helpers/LtscProbe.cs` 有 **未提交** 的改动（169 增 7 删）。内容：

- 新增 `PumpFrameWithDeadline(frame, timeoutMs, what)`（`LtscProbe.cs:410`）
- 三个泵入口 `YieldBackgroundOnly` / `PumpWait` / `DrainToIdle` 改成走它
- 每次泵起一个 `System.Threading.Thread` 当看门狗

**这份改动没有提交，也没有被验证过有效。** 本文核实的正是它。

---

## 2. 【推翻】「跨线程写 Continue 就能打断」是错的

### 2.1 WPF 源码怎么说

`DispatcherFrame.Continue` 的 setter（dotnet/wpf `main` 分支，
`src/Microsoft.DotNet.Wpf/src/WindowsBase/System/Windows/Threading/DispatcherFrame.cs`）：

```csharp
set
{
    // This method is free-threaded.

    _continue = value;

    // Post a message so that the message pump will wake up and
    // check our continue state.
    Dispatcher.BeginInvoke(DispatcherPriority.Send,
        (DispatcherOperationCallback) delegate(object unused) { return null; }, null);
}
```

**关键在第二句。** 写 `_continue` 只是改了字段，真正让泵「醒过来重读」的是后面那个
`BeginInvoke(Send)`。

而 `BeginInvoke` 投的东西**必须等 Dispatcher 泵到它才会执行**。队列堵死的时候，
它和 v2/v3 投的那些东西一样排不进去。

### 2.2 这意味着什么

代码注释里写（`LtscProbe.cs:4762-4765`）：

> 现在：定时器在**后台线程直接写** `frame.Continue = false`。
> `DispatcherFrame.Continue` 是普通字段，跨线程写是安全的（volatile 语义足够），
> `PushFrame` 的泵循环每一轮都会读它，读到 false 就返回。

**这段是错的。** 前半句「跨线程写安全」对（源码注释就写着 free-threaded），
后半句「泵循环每一轮都会读它」不对 —— 泵循环**只在有消息要处理时才转一轮**。
没有消息，它就阻塞在 `GetMessage` 上，永远不会去读 `Continue`。

所以 v1/v2/v3/v4 四版失败是**同一个原因**，不是四个不同的实现细节：

| 版本 | 做法 | 为什么必然失败 |
|---|---|---|
| v1 | Timer 里写 `frame.Continue` | 写了字段，但没东西唤醒泵 |
| v2 | Timer 里 `BeginInvoke(Normal)` | 队列堵死，排不进去 |
| v3 | `BeginInvoke(Send)` | 同上。**那次「过了」是队列当时没堵** |
| v4 | 独立 Thread 里写 `frame.Continue` | 同上 v1 —— setter 内部还是要 `BeginInvoke` |

**结论：只要还在用 `PushFrame`，就没有任何后台手段能可靠打断它。**
这不是实现问题，是这个 API 的设计。`PushFrame` 唯一的正常退出路径是「队列里终于轮到了那个关帧的动作」。

### 2.3 那正解是什么

不是「怎么打断 PushFrame」，是**不要用 PushFrame 去等一个可能永远不来的东西**。

`DrainToIdle` 想做的事是「把队列抽到 SystemIdle」。这个语义在 `PushFrame` 里是没有超时的。
可行的替代（**没有实测，只是方向**）：

- **换判据**：不追求「抽到 SystemIdle」，改成「跑够 N 轮 ApplicationIdle 或 N 毫秒」。
  代价：现有那批泄漏断言的数字会失去意义，要一起重算（交接里也点到了这一点）。
- **不抽队列，改成「什么都不做，只等 N 毫秒」**：泄漏测试其实只需要「给 GC 和布局一个安静窗口」，
  不一定非要 SystemIdle。
- **真要在 SystemIdle 上做，就得保证队列是空的** —— 也就是冒烟跑之前先把动画/定时器停掉。
  这条最干净，但要让被测对象进入一个「安静态」，等于改了被测条件。

**选哪条是产品判断，不是技术问题。** 交接里最后提的那个问题（抽干的语义是「真的空了」还是
「尽量空但不卡死」）应该在这个层面回答。

---

## 3. 【证实】CRASHLOG-3：找到了决定性证据

交接里说「最像的解释是 `targetFile` 在写入之前就取了值、可能指向上一个文件——没有决定性证据」。

**现在有证据了。** 证据在崩溃日志目录里。

### 3.1 现场

`bin/Debug/AnyCPU/net11.0-windows10.0.19041.0/Crashes/` 里躺着三个文件：

| 文件 | 大小 | mtime | 里面的 marker |
|---|---|---|---|
| `Crash_2026-12-01_23-49-11.txt` | 815 B | 23:52:08 | `PROBE-CRASHLOG-91f69692` |
| `Crash_2026-12-01_23-52-40.txt` | 1178 B | 23:53:29 | `PROBE-CRASHLOG-c9c00642` |
| `Crash_2026-12-01_23-53-26.txt` | 198 B | 23:53:29 | （无，只有退出记录） |

冒烟在 **23:53:29.57** 结束。

### 3.2 代码怎么选的 targetFile

`LtscProbe.cs:3054-3057`，在**写之前**：

```csharp
targetFile = Directory.GetFiles(crashDir, "Crash_*.txt")
    .OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc)
    .FirstOrDefault();
```

按 **mtime 最新** 排序取第一个。

### 3.3 为什么它取错了

那一刻最新的文件是 `Crash_2026-12-01_23-49-11.txt` —— 它是**上一次运行**（23:49 那次）
留下的，mtime 23:52:08，里面装的是 `PROBE-CRASHLOG-91f69692`。

而这次运行写在 `Crash_2026-12-01_23-52-40.txt` 里，marker 是 `PROBE-CRASHLOG-c9c00642`。

**断言拿着本次的 marker 去上一次的文件里找，当然找不到 → `fileTag` 为空 → FAIL。**

这解释了全部现象：主日志里能找到（主日志是本次的），崩溃文件里找不到（读到的是上一次的）。

### 3.4 那为什么 Release 那版是绿的

`bin/Release/x64/.../Crashes/` 当时只有**两个**文件，且都是本次运行产生的：

| 文件 | mtime | 内容 |
|---|---|---|
| `Crash_2026-12-01_21-53-23.txt` | 21:53:36 | `PROBE-CRASHLOG-65474485`（本次） |
| `Crash_2026-12-01_21-53-33.txt` | 21:53:35 | 保险丝超时记录 |

**没有上一次运行留下的文件**，所以「取 mtime 最新」恰好取对了。

**这条要记牢：这个断言的通过与否，取决于崩溃目录里有没有旧文件。**
它是一个「环境敏感」的假 bug —— 代码没坏，是测试的取文件策略有缺陷。

### 3.5 修法（不动手，先记）

不是调正则，是改取文件的方式。三个方向：

1. **写之前先记一遍目录里的文件名集合**，写完只读「新出现的那个」。
   最干净，也不依赖 mtime。
2. **按内容找**：所有 `Crash_*.txt` 里搜本次 marker。反正 marker 是 Guid，不会撞。
   代价是目录大了会慢，但崩溃目录通常就几个文件。
3. **用 `writeCrashLog` 的返回值/内部状态拿真实路径**（如果它暴露的话）。

**推荐第 2 个**：marker 本来就是为「只捞自己写的」而设计的，现在却只用在同一份文件内部。
既然要跨文件找，就按 marker 找，一步到位。

---

## 4. 【新发现】装那个看门狗本身有副作用

这是交接里没提的。当前未提交的 `PumpFrameWithDeadline` 有两个问题：

### 4.1 每次泵都新建一个 OS 线程，且从不回收

`LtscProbe.cs:425-445`

```csharp
var watchdog = new System.Threading.Thread(() => {
    while (spin.ElapsedMilliseconds < timeoutMs) { Thread.Sleep(50); }  // 空转等
    ...
});
watchdog.Start();
```

- 正常返回时：`finally` 里只写了 `frame.Continue = false`，**没有让 watchdog 提前退出**的机制，
  也没 `Join`。那个线程会**一直睡到超时才结束**（`timeoutMs` 是 2000~3000）。
- 冒烟里 `DrainToIdle` 有 32 个调用点、`YieldUi` 27 个、`PumpWait` 14 个。
  即使每个只跑一次，就是几十个线程同时在睡。

线程是 `IsBackground = true`，进程退出不拦着，所以不会挂死进程。
但在**冒烟这种本来就要测内存和对象存活的场合**里，几十个常驻线程本身就会影响测量结果 ——
而这批断言里恰好有「内存涨了多少」「对象有没有被回收」。

### 4.2 它把一个真实失败伪装成「被打断」

`PumpFrameWithDeadline` 返回 `!deadlineHit`。超时时返回 `false`，然后
`DrainToIdle` 返回 `idleReached && drained` → `false` → `YieldUi` 打一行警告继续往下跑。

**但 Queue 并没有真的抽干。** 后面那些「造对象→GC→数存活」的断言会读到未稳定状态，
可能**假绿也可能假红**。而现在的代码只打一句「读到的是未稳定状态」就继续了。

这比卡死更难查：卡死至少你知道它卡了，假绿/假红是你不知道。

### 4.3 所以这份未提交改动怎么处理

**建议不要提交。** 理由：

- 它**没有解决任何一个问题**（v4 已证伪，见 §2）
- 它引入了线程堆积（§4.1）
- 它把失败伪装成「被打断后继续跑」（§4.2）

留着它的唯一价值是那句诊断日志（「被看门狗打断，等了多久」）。
**但那个信息用更便宜的方式就能拿到**：`DrainToIdle` 里记录开始时间，返回时算一下耗时，
超过阈值就打一行。零线程、零副作用。

---

## 5. 三处功能修复状态（交接里的自查，我核过）

| 项 | 位置 | 核实 |
|---|---|---|
| 托盘重启走 `AppRestartHelper` | `MW_TrayIcon.cs:404` | ✅ 在 |
| PPT 全局设置解析收敛 | `PPTUIManager.ResolveAppearanceFromSettings` | ✅ 在 |
| 退出保险丝 | `App.xaml.cs` `ArmExitFuse` | ✅ 在，且 Release 崩溃日志里有实证：`退出清理超时（800ms），保险丝强制结束进程` |

**第三条有运行时证据**，不只是代码在：
`bin/Release/x64/.../Crashes/Crash_2026-12-01_21-53-33.txt` 第一行就是保险丝生效的记录。
这是 `--fuse-probe` 自检子进程留下的，说明保险丝真的会强杀进程。

---

## 6. 要定的事（不变，但现在更清楚了）

交接末尾那个问题还在，而且现在有了明确的技术边界：

> 抽干的语义是「队列真的空了」，还是「尽量空、但保证不卡死」？

补一句事实：**在当前架构下，「队列真的空了」这个语义用 `PushFrame` 是拿不到的**
（§2）。所以这不是「两个都能做，选一个」，而是：

- 要「真的空了」→ 得让被测对象进入安静态（停动画/定时器），或者干脆放弃 `PushFrame`
- 要「不卡死」→ 必须换判据，现有泄漏断言的数字要重算

**这两条路都要改断言的期望值。没有「不改断言也能修好」的选项。**

---

## 7. 明天（12-02）如果继续

按依赖顺序：

1. **先定 §6 那个语义** —— 不定这个，下面都是白做
2. 按决定改 `DrainToIdle`（大概率是去掉 `PushFrame`）
3. 修 `CRASHLOG-3` 的取文件方式（§3.5 第 2 个方向，按 marker 跨文件找）
4. 回退 `PumpFrameWithDeadline`（§4.3）
5. 重跑冒烟，这次的结论必须带「跑了多少条、最后一条是什么」

**第 5 条是这次最大的教训**：昨晚说「PASS=114 全绿」，实际是卡在第 14 条根本没跑完。
以后报测试结果，必须报条数。

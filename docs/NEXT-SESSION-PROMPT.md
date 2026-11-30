# ICC CE Lite 接手提示词（2026-11-30 晚）

给压缩上下文之后的自己。**先读完这份再动手。**

上一版 11-20。这一版补了 11-23 到 11-30 的记录，
以及一份刚做完、**还没开始执行**的上游差异评估。

---

# 一、现在的状态

```
分支      ltsc
HEAD      5bfb8df3（docs: 审计阶段计划）
版本      0.1e-daily
远端      已推送
工作区    干净
```

**代码量**：C# 116,585 行 / 355 个文件

**质量基线**（每次改完都要对得上）

```
编译错误   0
编译警告   2 条（同一个 WFO2000，改了会引并发 bug，见 §4.3）
冒烟       PASS=94 FAIL=0
```

**已发的版本**（GitHub Releases）

```
0.1e-daily-20261123  翻页栏显示「?」+ 自检兜底
0.1d-daily-20261120  PPT 笔迹链路整条修完（6 个问题）
0.1c-daily-20261119  i18n 收尾 + 翻页笔冲突治理
```

---

# 二、构建与验证

## 构建

```bash
taskkill //F //IM ICCCELite.exe 2>/dev/null | head -1
cd "E:/B1807/Documents/icc-lts/src/Ink Canvas"
"/c/Program Files/dotnet/dotnet.exe" build "InkCanvasForClass.csproj" \
  -c Release -p:Platform=x64 --nologo -v q
```

**必须 taskkill**，否则报 MSB3027/MSB3021。

产物在 `bin/Release/x64/net11.0-windows10.0.19041.0/`

## 跑探针

```bash
cd bin/Release/x64/net11.0-windows10.0.19041.0
rm -f Logs/*.txt
./ICCCELite.exe --smoke-test --skip-mutex-check &
sleep 100
grep "冒烟自测结束" "$(ls -t Logs/*.txt | head -1)"
taskkill //F //IM ICCCELite.exe
```

**探针不会自己退出**，跑完必须 taskkill。

**等待要 sleep 100 秒左右**，不要用 `job_output(wait:true)`——那会撞 120 秒上限。

## 探针参数一览

| 参数 | 用途 |
|---|---|
| `--smoke-test` | 94 条断言，最常用 |
| `--dump-settings-pages` | 24 个设置页构造 |
| `--stress-settings N [idle]` | 设置页压力；**判泄漏必须加 idle** |
| `--probe-idle-drain` | 对照：队列抽干深度会不会伪造泄漏 |
| `--probe-gc` / `--probe-pinning` | GC / 队列钉内存 |
| `--probe-settings-cycle N` | 真实开窗路径 |
| `--probe-repeater` | ItemsRepeater vs 原生 ItemsControl |

## 打包

只打 10 个文件 + 说明.md：

```
IACore.dll              ICCCELite.exe
IALoader.dll            ICCCELite.runtimeconfig.json
IAWinFX.dll             InkCanvas.IACoreHelper.exe
ICCCELite.deps.json     InkCanvas.IACoreHelper.exe.config
ICCCELite.dll
ICCCELite.dll.config
```

打包流程：

```bash
cd "E:/B1807/Documents/icc-lts"
SRC="src/Ink Canvas/bin/Release/x64/net11.0-windows10.0.19041.0"
DST="dist/ICC-CE-Lite-0.1X-daily"
mkdir -p "$DST"
for f in IACore.dll IALoader.dll IAWinFX.dll ICCCELite.deps.json \
         ICCCELite.dll ICCCELite.dll.config ICCCELite.exe \
         ICCCELite.runtimeconfig.json InkCanvas.IACoreHelper.exe \
         InkCanvas.IACoreHelper.exe.config; do
  cp "$SRC/$f" "$DST/$f"
done
# 写说明.md
cd dist && 7z a -t7z -mx=5 "ICC-CE-Lite-0.1X-daily.7z" "ICC-CE-Lite-0.1X-daily"
7z t "ICC-CE-Lite-0.1X-daily.7z"
```

7z 路径：`/c/Users/B1807/AppData/Local/Microsoft/WindowsApps/7z`（不在 Program Files）

**打完必须解压到空目录跑一次冒烟**。理由见 §5.4。

## 发 Release

用 token + curl 直接调 API（没有 gh）：

```
token      E:/DSH/home/.github-token
repo       Baimacao/community-ltsc
创建       POST https://api.github.com/repos/{repo}/releases
上传附件   POST https://uploads.github.com/repos/{repo}/releases/{id}/assets?name=xxx
```

上传后要核验：`GET .../releases/tags/{tag}`，看 `assets[].state == "uploaded"`
且 size 和本地一致。

---

# 三、这次压缩前刚做完的事

## 3.1 上游差异评估（11-30 晚上）

**文档**：`docs/UPSTREAM-GAP-2026-11-30.md`（621 行）

分叉点 `083f694e`（2026-07-15）之后，上游 `InkCanvasForClass/community`
的 `net10` 分支累计 **840 个非 merge 提交**。

**查了两遍**：

第一遍按标题关键词过滤 → 漏了模块。
第二遍改成：按改动文件归到 20 个模块 → 逐个模块看完标题 →
432 条模糊标题按 diff 反查（114 条改到关键文件，逐个 `git show`）→
每条用 `grep` 在我们代码里查有没有对应实现。

**第三遍做了自审**：写完计划后回头审，发现**六处不成立**，已修正。
自审记录在文档 §七之二。

## 3.2 查实的真缺口（按优先级）

### P0-1 图片选择框整个控件零触摸支持 ★★★

`Controls/ImageSelectionOverlay.xaml.cs`（259 行）里 **6 个交互点全是鼠标事件**：

```
4 个缩放手柄  MouseLeftButtonDown/Move/Up    73-86 行
1 个旋转手柄  MouseLeftButtonDown/Move/Up    88-90 行
1 个移动面    MouseLeftButtonDown/Move/Up    92-94 行
```

`grep Touch|Stylus` 这个文件 = **0 结果**。

XAML 里旋转手柄是 14×14 的 `Ellipse` 本体，没有透明命中区。

**后果**：触摸屏上插入的图片**不能缩放、不能旋转、不能拖动**。

**上游** `664f5a9f`（issue #624）把手柄包进 28×28 透明命中区。

### P0-2 翻页按钮在 MTA 上冲 COM ★★★

`MW_PPT.cs` 1628、1669 行还是 `Task.Run`：

```csharp
Task.Run(() => _pptManager?.TryNavigatePrevious() ?? false);
```

而我们**自己就有** `RunOnStaAsync`（2532 行），只是这两处没用。

**上游** `8010123e` / `0a8df3ea` 已改成 `RunOnStaAsync`。

**后果**：PPT 播动画时连点翻页会卡或掉线（RPC_E_WRONG_THREAD）。

### P0-3 手掌擦只靠面积判定 ★★（待定）

**上游** `be6df7a9` 新写 `Ink/PalmContactGroupTracker.cs`，**纯位置分组**：

```csharp
// Position-only palm grouping: contact rectangles and pressure are
// deliberately not required.
public int MinimumContacts { get; set; } = 3;
public int WindowMilliseconds { get; set; } = 200;
```

3 个以上触点聚在 200ms 内 → 判手掌。

**我们**：`MW_TouchEvents.Gestures.cs` 282、303 行，纯面积阈值判断。

**为什么要紧**：很多触摸屏报的接触面积不准，或者压根不报（恒定值）。
面积判定在这些屏上失效。

**但现在做不了**——要先确认班上的屏报不报面积。

### P1-1 触摸与鼠标互斥缺失 ★★

**上游** `6c83447d`：

```csharp
// 触摸与鼠标互斥状态，防止触摸屏上系统同时派发 Touch 事件
// 和合成的虚拟 Mouse 事件导致抖动/抽搐
private int? _activeTouchDeviceId;
private bool _isMouseInteracting;
```

**我们**：全仓 `grep _activeTouchDeviceId` = 0。

### P1-2 托盘幽灵图标 ★★

上游 `385b83da` + `dd303efb`。ICC 被强杀/崩溃后托盘留一个点不掉的废图标。

**我们**：`MW_TrayIcon.cs`（656 行）里 0 处清理。

**注意** `dd303efb`：**不要改托盘图标身份**，只清残留。
我们在 `AppUserModelID` 上和上游分开过，改身份会导致任务栏合并。

### P1-3/P1-4 希沃悬浮窗拦截 ★★

**关键事实**：`FloatingWindowInterceptor.cs` 我们**和分叉点完全一样（1296 行）**，
一次没改。上游已到 1614 行，改了 **9 次**。

**不能 cherry-pick**：上游整个文件已换成 CsWin32（`Windows.Win32.*`），
我们手写 `DllImport`，而且**没装 CsWin32**。

**只能拿逻辑不换 API**（路线 A，1-2 天），五条实测结论：

| 结论 | 出处 | 动作 |
|---|---|---|
| 被 `SW_FORCEMINIMIZE` 的窗口仍有 `WS_VISIBLE` | `e1d4abb0` | 加 `&& !IsIconic()` |
| 跨进程 `ShowWindow` 是异步的，要重试 | `e1d4abb0` | `for (int i=0;i<3;i++)` |
| 子集匹配会误伤全屏主窗口 | `c80405e9` | 改精确匹配 `0x16080000` |
| 悬浮窗尺寸 = 550×200 × DPI | `c80405e9` | 尺寸匹配用 DpiScale |
| 自动更新重启时不能恢复窗口 | `d04d3866` | 判 `IsUpdateInstalling` |

第 3 条特别要紧：上游踩过「用子集匹配把主窗口一起藏了」的坑。

### P2 级（杂项）

- 崩溃日志没分类（上游 `de9011c9` 加了 `[Crash]`/`[Exit]` 前缀和异常类型）
- 截图没有统一落盘入口（上游 `d06830b8`）
- 截屏保存不是原子操作（上游 `afe0d9b6`，tmp + `File.Replace`）
- 日志文件名日期时间用同样连字符（上游 `97c44ce1` 改成下划线分开）
- 清理列表还是 `.icstk`/`.png` 两项（上游加了 `.jpg`）

## 3.3 已确认我们不适用

| 项 | 原因 |
|---|---|
| 退出进程残留 | `App_Exit` 第二行就停 watchdog，插件 IPC 在之后，顺序本来就对 |
| 触摸穿透 | `IsUsingWindowChromeRendering` 恒 false，穿透空转，但实际靠 `IsHitTestVisible` 工作 |
| 密码哈希 | 上游想改 SHA256，我们注释里已解释不能改（老用户密码全废） |
| 配置写入门闩死锁 | 我们的 `WithWriteAccess` 是空转直通（进程保护已移除） |
| URI 去抖 | `MW_UriHandler.cs` 第 54 行已有 |
| PPT 缩略图磁盘缓存 | 我们已移除增强预览 |

## 3.4 明确不做

| 项 | 提交数 | 理由 |
|---|---|---|
| 原生墨迹系统 | 65 | 上游完整 Revert 过（`84d937c1` + `be312f83 delete:新墨迹系统`） |
| 视频展台 | 63 | 硬件专用；上游改 63 次，中间 feat→Revert→重做 |
| 插件系统 | 51 | 我们没拿插件体系 |
| 菜单动画 | 30 | 3 天推翻 20 多次（撤销缩放→恢复缩放→再推翻） |
| 主题系统 | 约 30 | 和 iNKORE 冲突；上游 `4d5885bf` 正把设置窗口从 iNKORE 迁到 HandyControls |
| UIAccess 三阶段 | 5 feat / 4 Revert | Revert 比 feat 多 |
| 自动更新 | 10 | LTSC 刻意不带 |
| UInk 1.1 格式 | 1 | 破坏老文件兼容，要配迁移工具，是大版本的事 |

**判断「该不该拿」的三条**：
1. 我们有没有同样的 bug
2. 功能是不是冗余
3. **上游自己稳不稳**——一个功能被改 20 多次说明还在泥潭里，现在拿就是接半成品

第 3 条这次证据很多。

---

# 四、下一步：阶段计划

> 完整版在 `docs/UPSTREAM-GAP-2026-11-30.md` §七。
> 这里只列执行顺序。

## 能立刻做（不需要 ta 配合）

| 项 | 做什么 | 判据 |
|---|---|---|
| 2.1 | 翻页按钮 `Task.Run` → `RunOnStaAsync`（1628/1669） | 连点 20 次不卡、日志无 RPC_E_WRONG_THREAD |
| 2.2 | 缓存字段加 `Volatile` | 编译过、冒烟过 |
| 4.2 | 崩溃日志加 `[Crash]`/`[Exit]` 分类 | 日志里能一眼看出崩溃类型 |
| 4.4 | 日志文件名用下划线分开 | 文件名形如 `Log_2026-11-30_21-43-57.txt` |

**这四件都能自验**，不需要触摸屏、希沃机器、PPT 放映。

## 需要 ta 先验

| 项 | 怎么验 |
|---|---|
| 1.3 套索选择 | ta 上机试一次，通过就不用做 |
| 手掌擦（P0-3） | 看日志里 `GetTouchBoundWidth` 返回值变不变 |

## 需要 ta 在场一起做

| 项 | 分工 |
|---|---|
| 阶段 1 图片选择框触摸化 | 我改，ta 触摸屏验 |
| 阶段 3 希沃拦截 | 我改，ta 希沃机器验 |

**阶段 1 的 1.1 和 1.2 必须一起做**：两者改同一个文件
（`ImageSelectionOverlay.xaml.cs`），拆开等于同一块代码改两遍。

## 现在动不了

- 4.1 托盘幽灵：要强杀 ICC 验，风险是打断正在用的会话
- 4.3 截屏原子保存：要构造中途崩溃
- 手掌擦：要班上的屏

---

# 五、我在这段里犯的错（写给自己）

## 5.1 PPT COM 解绑改了六轮 ★★★ 最重

PowerPoint 被劫持（窗口能关、进程不退、开不了新 PPT）这个问题，
我改了六轮。前五轮全在「连接时机」上打转：

| 轮 | 我的判断 | 实际 |
|---|---|---|
| 1 | 放映结束时问 COM 拖住引用 | 改对了，但不是主因 |
| 2 | 需要缓存路径 | 改对了，但不是主因 |
| 3 | 关闭时没解绑 | **代码执行了，但没生效** |
| 4 | 冷却期不够 | 无效 |
| 5 | 判断条件应看「有没有打开的演示文稿」 | 判据本身失效（Count 一直=1） |
| 6 | **解绑方法本身无效** | ✅ 这才是根因 |

根因：`-=` 传的是新建的委托实例，COM 认不出是同一个订阅者。

**我加的日志写「已解绑 COM 钩子」，只证明代码跑了，
不证明 COM 那边解开了。**

**判据**：以后凡是「清理/解绑/释放」类操作，日志不能只记
「我执行了」，要能证明「效果发生了」。怎么证明？先想清楚可观测的结果是什么。

## 5.2 发布时发现两个新文件从没进 git ★★

`PptInkPresentationId.cs` 和 `PptInkSlideCountPrompt.cs` 从来没提交过。

原因：一直用 `git add -u`，它只跟踪**已跟踪文件**的改动，新文件不会被带进去。

**判据**：写完新文件之后看一眼 `git status` 里有没有 `??`。
或者用 `git add -A`。

## 5.3 翻页栏「?」是漏测的场景 ★★

11-20 改 PPT 链时，我只测了「翻页后写不了字」，没测「进放映第一眼看到什么」。

根因：`OnPPTSlideShowBegin` 里只记了 `_previousSlideID`，
**从来没调 `UpdateCurrentSlideNumber`**。所以页码一直是初始值 0，显示「?」。

**判据**：改一条链（A→B→C）时，要测的不是只有「B 坏了没有」，
还有「A 和 C 的边界」。

## 5.4 包内环境一直没验 ★

前面几版包都只跑构建目录的冒烟，11-20 才发现**包内（空目录冷启动）会卡死**。

原因：探针里 `Dispatcher.Invoke` 同步等 UI 线程、读正在写的日志文件、
冷启动期改 `Visibility` 引发布局。

**判据**：打包后必须解压到空目录跑一次。

## 5.5 写了计划但没审 ★★

11-30 写完上游差异评估的阶段计划，回头审发现**六处不成立**：

- P0-1 影响面写小了（不是旋转手柄缺触摸，是整个控件 6 个交互点全缺）
- 阶段 3 完全错了（96 行是一条提交的量，实际上游改了 9 次累计 1615 行；
  cherry-pick 不成立，是架构不同）
- 1.1/1.2 不该拆（改同一个文件）
- 判据不可执行（「不抖」没法测）
- 排序理由在猜意图（「你说过别忘了触摸屏」其实你说的是页面滚动）
- 没标注谁能验

**判据**：写完计划先自审一遍，问三件事：
① 数字是自己查的还是抄的 ② 判据能不能执行 ③ 谁验

## 5.6 第一遍查上游漏了模块 ★★

第一遍按标题关键词过滤 → 漏了整整几个模块。

漏的原因：「improve:UI」「代码优化」「add:issue #624」这类标题里
**一个关键词都没有**，但 diff 里改的是触摸事件和命中区。

**判据**：查「某个外部仓库改了什么」时，不能只按标题过滤。
要按**文件**归组，逐个模块看完全部标题。

---

# 六、环境事实

```
仓库      E:/B1807/Documents/icc-lts/src
主项目    .../src/Ink Canvas
SDK       /c/Program Files/dotnet/dotnet.exe
TFM       net11.0-windows10.0.19041.0
产物      bin/Release/x64/net11.0-windows10.0.19041.0/
```

## Git

**远端**

```
origin   https://gh-proxy.com/https://github.com/InkCanvasForClass/community.git  ← 上游
fork     https://gh-proxy.com/https://github.com/Baimacao/community-ltsc.git       ← 我们的
```

**推送必须带显式 URL**（全局有 `insteadOf` 会改写成只读代理）：

```bash
GIT_ASKPASS=/e/DSH/tmp/git-askpass.sh \
  git push "https://Baimacao@github.com/Baimacao/community-ltsc.git" ltsc
```

网络会抖（`Connection was reset`），写重试循环。
**判断成功要看 `$?`**，不要 `git push | tail -3` 然后信 `if`——
那判断的是 `tail` 的退出码。

超时坑：单个 bash 调用 120 秒上限。推送 + tag 一起做容易超，
拆成两个后台 job。

## 绝对不能动

```
AppUserModelID = "InkCanvasForClass.LTSC"
互斥体名       = "InkCanvasForClass CE LTSC"
```

改 `AppUserModelID` 会导致任务栏图标合并（和上游版本冲突）。

## 版本号

改 `InkCanvasForClass.csproj` 里 `SetAssemblyInformationalVersion` 那个 Target：

```xml
<AssemblyInformationalVersion>0.1X-daily+$(_ShortSha7)</AssemblyInformationalVersion>
```

**顶层写 `<FileVersion>` 无效**，被 NBGV 覆盖。

## 那 2 条 WFO2000 警告不要改

`WindowOverviewModel.Windows` 的 getter 在锁内复制一份返回。
改了会引 `InvalidOperationException: Collection was modified`。

---

# 七、ta 的规矩（原话）

> 「不能留代码债，以后每次完成后必须进行测试，尽可能计算可能性，
>   确保软件的极端稳定性与性能」

> 「肯定要改，只要有技术债一定要改，没有不改的选项」

> 「别忘了触摸屏」+「去确保页面都可以使用触摸屏进行页面滚动」

具体落成：

1. **每改完必须实测**，不能只编译通过
2. **必须有暴力测试**：快速连点、连按翻页、乱切模式
3. **报「已完成」前先验证测量本身有效**
4. **要证明是我的代码起作用，必须有反向对照**
5. **改了几次没效果就先加日志打真实数值**，不要继续读代码猜
6. **打包只打程序本体**
7. **版本号和发 Release 只在 ta 说的时候做**

## ta 纠正过我的几件事

**退出批注的方法是点「鼠标」，不是再点一次「批注」。**

**改一个「用户抱怨会打扰他」的功能时，先问：他要的是「关掉这个功能」
还是「缩小它的作用范围」？**
11-20 我把「ESC 一直弹提示」理解成「拦截本身是错的」，把整个防误触关掉了，
ta 直接报「误触拦截功能失效」。

**跟 ta 说话不用 Markdown**（11-23 一天内被指出三次）。
表格、代码块、加粗小标题、项目符号列表，那是写文档的。
对着 ta 说话就直接写字，分段用换行。
**干活的时候**（看代码、报数据、写文件）表格该用还得用。

**不要堆标点**。ta 原话「分句怪怪的，不要用这么多标点符号」。

---

# 八、现在该做的第一件事

跑基线确认环境没坏：

```bash
taskkill //F //IM ICCCELite.exe 2>/dev/null | head -1
cd "E:/B1807/Documents/icc-lts/src/Ink Canvas"
"/c/Program Files/dotnet/dotnet.exe" build "InkCanvasForClass.csproj" \
  -c Release -p:Platform=x64 --nologo -v q
# 期望：0 错误，2 个 WFO2000

cd bin/Release/x64/net11.0-windows10.0.19041.0
rm -f Logs/*.txt
./ICCCELite.exe --smoke-test --skip-mutex-check &
sleep 100
grep "冒烟自测结束" "$(ls -t Logs/*.txt | head -1)"
# 期望：PASS=94 FAIL=0
taskkill //F //IM ICCCELite.exe
```

对得上再动手。

**然后按 §四 的执行顺序走**：先做那四件能自验的（2.1 / 2.2 / 4.2 / 4.4）。

---

# 九、文档索引

| 文件 | 内容 |
|---|---|
| `docs/UPSTREAM-GAP-2026-11-30.md` | **上游 840 提交全量差异 + 阶段计划（621 行）** |
| `docs/NEXT-SESSION-PROMPT.md` | 本文（11-20 版已被本文取代） |
| `docs/PPT-LINK-ROT-DIAGNOSIS.md` | PPT 联动腐烂的诊断记录 |

using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace Ink_Canvas.Helpers
{
    /// <summary>
    /// LTSC D-22：全应用统一的弹簧动画引擎。
    ///
    /// 模型照搬 codmtune 的 crates/motion（它本身是从 SwiftUI 的 spring 模型来的）：
    /// 一个值用「response + damping」描述它怎么动，
    ///   response —— 无阻尼振荡的周期（秒）。越小越快。
    ///   damping  —— 临界阻尼的比例。1 = 不过冲，小于 1 = 有回弹。
    /// 没有时长、没有 easing 曲线。
    ///
    /// 这个参数化的价值在于：同一组预设可以同时驱动「按钮按下」「翻页面板」
    /// 「进度条」而不会看起来像各自调过的——因为它们的物理性质是同一套。
    ///
    /// 三条设计纪律（照抄原实现，不改）：
    ///   1. **没有东西是"一直在跑"的。** step 返回"还有没有在动"，
    ///      调用方据此决定要不要下一帧。全部停稳就摘掉 Rendering 钩子，
    ///      否则就是一个常驻的空转渲染循环，笔记本上会一直耗电。
    ///   2. **固定子步长积分。** 一个大 dt 会被拆成若干 1/240s 的小步；
    ///      整步积分会把加速度当常量，直接冲过目标——那不是弹簧，是故障。
    ///   3. **数值推进和 WPF 属性分离。** 这个类只管算数，
    ///      落到 TranslateTransform / Opacity / Margin 由各处自己决定。
    /// </summary>
    internal static class SpringAnimator
    {
        // ── 预设 ────────────────────────────────────────────────
        // 名字和参数都照 codmtune，方便以后两边对齐。

        // ── 预设（每个都标了实测数字）────────────────────────────
        //
        // 数字来源：SPRING-3 断言（LtscProbe.cs），从 -800px 弹到 0、60fps 离散仿真，
        // 用的是真实的 Value.Step。**改任何参数都要重跑那条断言并更新这里的注释**，
        // 否则注释会变成没人维护的谎话。
        //
        // 为什么要标：之前六个预设的注释全是手感形容（"带一点轻过冲"），
        // 改阻尼时没有任何参照系 —— 把 NoOvershootPreset 的阻尼从 0.78 改成 1.0，
        // 理由写的是"超过 1.0 会过冲"，而那句话从来没被验证过。

        /// <summary>行与布局的位移，带一点轻过冲。<br/>
        /// 实测：800px 位移约 600ms 收敛，过冲 17.7px（2.2%）。</summary>
        internal static readonly SpringPreset Default = new SpringPreset(0.29f, 0.75f);

        /// <summary>整屏进出。<br/>
        /// 实测：800px 位移约 700ms 收敛，过冲 3.1px（0.4%），几乎看不出来。</summary>
        internal static readonly SpringPreset Smooth = new SpringPreset(0.39f, 0.85f);

        /// <summary>要紧跟目标的进度类。<br/>
        /// 实测：800px 位移约 633ms 收敛，过冲 8.5px（1.1%）。</summary>
        internal static readonly SpringPreset Snappy = new SpringPreset(0.31f, 0.8f);

        /// <summary>弹出、落地带"啪"的一下。<br/>
        /// 实测：800px 位移约 800ms 收敛，**过冲 157.7px（20%）**。<br/>
        /// 这个过冲很大，在 1080p 屏上接近屏幕高度的 15%。所以它只适合
        /// "从小变大"这类起点很小的场景；用在整条工具栏的位移上会甩出画面。<br/>
        /// 真要在大位移上用回弹感，把 Damping 提到 0.6 以上再看实测数字。</summary>
        internal static readonly SpringPreset Bouncy = new SpringPreset(0.25f, 0.45f);

        /// <summary>按键反馈：快，不回弹。<br/>
        /// 实测：800px 位移约 350ms 收敛，无过冲（阻尼 1.0 的意义在这里被验证过）。</summary>
        internal static readonly SpringPreset Interactive = new SpringPreset(0.14f, 1.0f);

        /// <summary>指数缓出，完全不过冲。<br/>
        /// 实测：800px 位移约 333ms 收敛，无过冲（走的是 exp 衰减分支，不是弹簧积分）。</summary>
        internal static readonly SpringPreset Ease = new SpringPreset(0.22f, 1.0f, true);

        /// <summary>积分子步长。固定值，保证掉帧时不会积分发散。</summary>
        private const float SubStep = 1.0f / 240.0f;

        /// <summary>
        /// 单个驱动器的存活上限（毫秒）。到点强制落地。
        ///
        /// 为什么需要：弹簧正常几百毫秒就收敛。如果一个 Driver 活了 8 秒还没停，
        /// 那不是「动画慢」，是数值或目标出了问题（发散、目标被反复改写、
        /// 或者某个 Value 的 precision 太小导致永远差一点点）。
        /// 这种时候让它继续挂在 CompositionTarget.Rendering 上只会持续烧 CPU，
        /// 而且会让「动画跑完了没」这个判断永远为假。
        ///
        /// 取值 8000：比最慢的正常动画（入场动画约 2.4 秒）还宽 3 倍多，
        /// 正常路径绝不会撞到，只有真出问题才触发。
        /// </summary>
        private const long MaxDriverLifetimeMs = 8000;

        /// <summary>单帧最多补多少子步，防止长时间挂起后一口气算几千步。</summary>
        private const int MaxSubStepsPerFrame = 240;

        /// <summary>一帧最多推进多少秒，超过就截断（切屏回来后 elapsed 会很大）。</summary>
        private const double MaxFrameSeconds = 0.25;

        // ── 单值弹簧 ────────────────────────────────────────────

        /// <summary>一个朝目标弹的标量值。零值即可用。</summary>
        internal sealed class Value
        {
            private float _current;
            private float _target;
            private float _velocity;
            private float _precision;
            private SpringPreset _preset = Default;

            internal Value() { }

            internal Value(float v) { _current = v; _target = v; }

            internal Value(float v, SpringPreset preset) { _current = v; _target = v; _preset = preset; }

            /// <summary>当前展示值。</summary>
            internal float Current => _current;

            /// <summary>目标值。</summary>
            internal float Target => _target;

            /// <summary>当前速度（px/s）。打断时它会被保留，这是手感的关键。</summary>
            internal float Velocity => _velocity;

            /// <summary>朝 x 弹过去。**不改速度**。</summary>
            internal void Set(float x) { _target = x; }

            /// <summary>立刻到 x 并停住。</summary>
            internal void Jump(float x) { _current = x; _target = x; _velocity = 0f; }

            /// <summary>额外给一个速度，用于"顶一下"的反馈。</summary>
            internal void Kick(float v) { _velocity += v; }

            /// <summary>停稳判据的精度。像素用默认 0.05，0..1 的进度值要更小。</summary>
            internal void SetPrecision(float p) { _precision = p; }

            /// <summary>
            /// 当前正在驱动本值的 Driver。Drive() 靠它去重：
            /// 同一个值被两个 Driver 各 Step 一次，动画速度就翻倍。
            /// </summary>
            internal Driver Owner;

            internal void SetPreset(SpringPreset preset) { _preset = preset; }

            internal bool Settled => _current == _target && _velocity == 0f;

            /// <summary>推进 dt 秒。返回"是否还在动"。</summary>
            internal bool Step(float dt)
            {
                float x = _current - _target;
                float vel = _velocity;

                if (_preset.Ease)
                {
                    // 指数衰减：第一帧就是全速，没有惯性带过目标。
                    float decay = (float)Math.Exp(-_preset.Rate * dt);
                    x *= decay;
                    vel = 0f;
                }
                else
                {
                    _preset.Coefficients(out float k, out float c);

                    // 固定子步长。整步积分会把加速度当常量，冲过目标。
                    int n = (int)(dt / SubStep) + 1;
                    if (n > MaxSubStepsPerFrame) n = MaxSubStepsPerFrame;
                    float h = dt / n;
                    for (int i = 0; i < n; i++)
                    {
                        vel += (-k * x - c * vel) * h;
                        x += vel * h;
                    }
                }

                float p = _precision == 0f ? 0.05f : _precision;
                if (Math.Abs(x) < p && Math.Abs(vel) < p * 10f)
                {
                    _current = _target;
                    _velocity = 0f;
                    return false;
                }

                _current = _target + x;
                _velocity = vel;
                return true;
            }
        }

        /// <summary>弹簧预设：无阻尼振荡周期（秒）+ 临界阻尼比。</summary>
        internal struct SpringPreset
        {
            internal readonly float Response;
            internal readonly float Damping;
            internal readonly bool Ease;

            internal SpringPreset(float response, float damping, bool ease = false)
            {
                Response = response <= 0f ? 0.01f : response;
                Damping = damping;
                Ease = ease;
            }

            internal float Rate => (float)(Math.PI * 2.0) / Response;

            internal void Coefficients(out float k, out float c)
            {
                float w = Rate;
                k = w * w;
                c = 2f * Damping * w;
            }
        }

        // ── 驱动 ────────────────────────────────────────────────

        /// <summary>一个受驱动的对象：一组 Value，加一个"算完之后怎么落地"的回调。</summary>
        internal sealed class Driver
        {
            internal readonly List<Value> Values = new List<Value>();
            internal Action OnStep;
            internal Action OnSettled;
            internal bool IsDisposed;

            /// <summary>
            /// 这个驱动器的预期完成时间（Environment.TickCount64 毫秒）。
            ///
            /// 用途：兜底。弹簧正常情况下几百毫秒就收敛，但只要有任何一个 Value
            /// 因为数值问题（发散、卡在极小步长、目标反复被改）迟迟不 settle，
            /// 这个 Driver 就会一直挂在 Rendering 上，每帧回调一次，
            /// 表现为「界面看起来正常但 CPU 一直涨」或者「动画永远不停」。
            ///
            /// 2026-12-06 那次冒烟卡死就是这么暴露出来的：入场动画的驱动器
            /// 与 DrainToIdle 互相等，谁也停不下来。那次根子在 DrainToIdle，
            /// 但也说明「驱动器没有上限」本身是个缺口。
            /// </summary>
            internal long DeadlineTicks;

            /// <summary>是否已经因为超时被强制落地过（避免重复记日志）。</summary>
            internal bool TimedOut;
        }

        private static readonly List<Driver> Drivers = new List<Driver>();
        private static bool _hooked;
        private static long _lastTicks;

        /// <summary>
        /// 注册一个驱动器。<paramref name="values"/> 里任一值在动就会持续出帧，
        /// 全部停稳后自动停表并调一次 finished。
        /// </summary>
        internal static Driver Drive(IEnumerable<Value> values, Action onStep, Action onSettled = null)
        {
            var list = new List<Value>();
            if (values != null) list.AddRange(values);

            // 复用：如果这批值本来就全挂在同一个还活着的 Driver 上，
            // 只换回调，不再新建。
            //
            // 不这么做的后果：同一个值被 N 个 Driver 每帧各 Step 一次，
            // dt 被累加 N 次，动画速度变成 N 倍。折叠一次要连续调十几次
            // AnimateScalar，连点三次折叠/展开就是 3 倍速，看着像跳帧。
            Driver shared = null;
            bool canShare = list.Count > 0;
            foreach (var v in list)
            {
                if (v.Owner == null || v.Owner.IsDisposed) { canShare = false; break; }
                if (shared == null) shared = v.Owner;
                else if (!ReferenceEquals(shared, v.Owner)) { canShare = false; break; }
            }

            if (canShare && shared != null)
            {
                shared.OnStep = onStep;
                shared.OnSettled = onSettled;
                if (!Drivers.Contains(shared))
                {
                    Drivers.Add(shared);
                    EnsureHooked();
                }
                return shared;
            }

            var d = new Driver
            {
                OnStep = onStep,
                OnSettled = onSettled,
                // 兜底上限：单个驱动器最多跑这么久。弹簧正常几百毫秒收敛，
                // 8 秒是「明显不正常」的量级 —— 到点强制落地并留痕，
                // 不让它无限挂在 Rendering 上。
                DeadlineTicks = Environment.TickCount64 + MaxDriverLifetimeMs
            };
            d.Values.AddRange(list);
            foreach (var v in list) v.Owner = d;
            Drivers.Add(d);
            EnsureHooked();
            return d;
        }

        /// <summary>把一个 Driver 从其值的 Owner 上摘下来，避免下次 Drive 误判为可复用。</summary>
        private static void DetachOwner(Driver d)
        {
            if (d == null) return;
            foreach (var v in d.Values)
            {
                if (ReferenceEquals(v.Owner, d)) v.Owner = null;
            }
        }

        /// <summary>注销一个驱动器（部件被销毁时调用，避免引用泄漏）。</summary>
        internal static void Release(Driver driver)
        {
            if (driver == null) return;
            driver.IsDisposed = true;
            DetachOwner(driver);
            driver.OnStep = null;
            driver.OnSettled = null;
            driver.Values.Clear();
            Drivers.Remove(driver);
        }

        /// <summary>把某个 Transform 的 X/Y 直接绑到弹簧上，最常用的一种落地方式。</summary>
        internal static void Animate(
            TranslateTransform transform,
            float targetX,
            float targetY,
            SpringPreset? presetX = null,
            SpringPreset? presetY = null,
            Action finished = null)
        {
            if (transform == null) return;

            if (AnimationsHelper.AnimationsDisabled)
            {
                transform.X = targetX;
                transform.Y = targetY;
                finished?.Invoke();
                return;
            }

            var (vx, vy) = GetOrCreateTransformPair(transform);

            vx.SetPreset(presetX ?? Default);
            vy.SetPreset(presetY ?? Default);
            vx.Set(targetX);
            vy.Set(targetY);

            Drive(new[] { vx, vy },
                () =>
                {
                    transform.X = vx.Current;
                    transform.Y = vy.Current;
                },
                finished);
        }

        // ── 任意标量属性驱动 ────────────────────────────────────
        // TranslateTransform 是最常见的场景，但淡入淡出、进度、缩放都要用同一套手感。
        // 这里提供一个通用入口：给一个 setter，弹簧每帧把值推给它。

        /// <summary>
        /// 标量弹簧的缓存。key 是「属性槽」（AnimKey 之类），Value 是弹簧状态。
        ///
        /// 2026-11-19：这里原来是个裸 Dictionary&lt;object, Value&gt;，静态、只增不减。
        /// 实测后果（设置页压力测试，5 轮）：内存 22MB → 185MB，严格线性，
        /// 每轮 +33MB，GC 完全收不掉。
        ///
        /// 根因：key 是 AnimKey，而 AnimKey 强引用它的 _owner——也就是控件本身。
        /// 静态字典 → AnimKey → 控件 → 整棵控件树，全被钉死。
        /// 设置页每构造一次，页内几十个控件各留一条，页面就再也回收不了。
        ///
        /// 修法：key 是弱引用，控件被回收后条目自动失效。
        /// 之所以不用 ConditionalWeakTable：那个表按引用相等，
        /// 而这里的 key 是值相等的 AnimKey（同一元素+同一通道要命中同一条），
        /// 换成按引用相等会退化成「每次调用一条」，反而更糟。
        /// </summary>
        private static readonly List<ScalarEntry> _scalarValues = new List<ScalarEntry>();

        /// <summary>一条标量弹簧缓存：弱引用 key + 弹簧状态。key 死了这条就该清掉。</summary>
        private sealed class ScalarEntry
        {
            internal readonly WeakReference KeyRef;
            internal readonly Value Value;
            internal ScalarEntry(object key, Value value)
            {
                KeyRef = new WeakReference(key);
                Value = value;
            }
        }

        /// <summary>
        /// 按值相等查找缓存条目，顺手把已经死掉的 key 清出去。
        /// 清理放在这里，是因为这是唯一的高频入口——不需要额外定时器。
        /// </summary>
        private static Value FindScalar(object key, bool createIfMissing)
        {
            Value found = null;
            for (int i = _scalarValues.Count - 1; i >= 0; i--)
            {
                var e = _scalarValues[i];
                var alive = e.KeyRef.Target;
                if (alive == null)
                {
                    // 控件已经被回收了，这条缓存没有意义了。
                    _scalarValues.RemoveAt(i);
                    continue;
                }
                if (found == null && alive.Equals(key)) found = e.Value;
            }

            if (found != null || !createIfMissing) return found;

            var v = new Value(0f);
            v.SetPrecision(0.001f);   // 0..1 的透明度要用更细的精度
            _scalarValues.Add(new ScalarEntry(key, v));
            return v;
        }

        /// <summary>
        /// 把一个标量属性挂到弹簧上。
        /// <paramref name="key"/> 是这个属性的稳定标识（用它自己最合适，例如控件实例），
        /// 同一个 key 重复调用会**保留当前速度**、只换目标——这正是"打断不断速"的来源。
        /// </summary>
        internal static void AnimateScalar(
            object key,
            double target,
            Action<double> setter,
            SpringPreset? preset = null,
            Action finished = null)
        {
            if (key == null || setter == null) return;

            if (AnimationsHelper.AnimationsDisabled)
            {
                setter(target);
                finished?.Invoke();
                return;
            }

            var v = FindScalar(key, true);

            v.SetPreset(preset ?? Default);
            v.Set((float)target);

            Drive(new[] { v },
                () => setter(v.Current),
                () =>
                {
                    setter(v.Current);
                    finished?.Invoke();
                });
        }

        /// <summary>外部直接改了标量属性之后，把弹簧内部值同步过来（避免下次跳变）。</summary>
        internal static void SyncScalar(object key, double actual)
        {
            if (key == null) return;
            var v = FindScalar(key, false);
            v?.Jump((float)actual);
        }

        /// <summary>停掉某个标量属性的弹簧。</summary>
        internal static void StopScalar(object key)
        {
            if (key == null) return;
            for (int i = _scalarValues.Count - 1; i >= 0; i--)
            {
                var alive = _scalarValues[i].KeyRef.Target;
                if (alive == null || alive.Equals(key)) _scalarValues.RemoveAt(i);
            }
        }

        /// <summary>
        /// 外部已经把 <paramref name="transform"/> 的 X/Y 直接改掉了（例如落地时归零），
        /// 这里必须把弹簧内部的值也同步过来。
        ///
        /// 不同步的后果（实测踩过）：下一次 Animate() 复用缓存里的 Value 时，
        /// 它还以为自己停在 226.5，于是从 226.5 继续推，把已经归零的 tt 又推上去，
        /// 视觉位置变成 目标 + 226.5，画面直接跳一下。
        /// </summary>
        internal static void SyncToTransform(TranslateTransform transform)
        {
            if (transform == null) return;
            if (!_transformPairs.TryGetValue(transform, out var pair)) return;

            pair.x.Jump((float)transform.X);
            pair.y.Jump((float)transform.Y);
        }

        /// <summary>停掉某个 Transform 上的弹簧并落位。</summary>
        internal static void Stop(TranslateTransform transform)
        {
            if (transform == null) return;
            if (_transformPairs.TryGetValue(transform, out var pair))
            {
                pair.x.Jump(pair.x.Target);
                pair.y.Jump(pair.y.Target);
                transform.X = pair.x.Current;
                transform.Y = pair.y.Current;
            }
        }

        private static readonly Dictionary<TranslateTransform, (Value x, Value y)> _transformPairs =
            new Dictionary<TranslateTransform, (Value x, Value y)>();

        private static (Value x, Value y) GetOrCreateTransformPair(TranslateTransform t)
        {
            if (_transformPairs.TryGetValue(t, out var pair)) return pair;
            // 从当前实际位移起步，不重置速度已经是 0，第一帧不会跳
            pair = (new Value((float)t.X), new Value((float)t.Y));
            _transformPairs[t] = pair;
            return pair;
        }

        private static void EnsureHooked()
        {
            if (_hooked) return;
            _hooked = true;
            _lastTicks = 0;
            CompositionTarget.Rendering += OnRendering;
        }

        private static void OnRendering(object sender, EventArgs e)
        {
            long now = DateTime.UtcNow.Ticks;
            if (_lastTicks == 0) { _lastTicks = now; return; }

            double elapsed = (now - _lastTicks) / (double)TimeSpan.TicksPerSecond;
            _lastTicks = now;
            if (elapsed <= 0) return;
            if (elapsed > MaxFrameSeconds) elapsed = MaxFrameSeconds;

            float dt = (float)elapsed;
            bool anyMoving = false;

            for (int i = Drivers.Count - 1; i >= 0; i--)
            {
                var d = Drivers[i];
                if (d.IsDisposed) { DetachOwner(d); Drivers.RemoveAt(i); continue; }

                // ── 发散检测（2026-12-06）──
                //
                // 只要有一个 Value 出现 NaN / Infinity，整个驱动器立刻钉死。
                // 不做的话，NaN 会在积分里一直传播下去（任何算术遇上 NaN 都是 NaN），
                // 位置永远「不等于目标」，Step 永远返回 true —— 动画永远不停。
                // 而 WPF 那边拿到 NaN 的 Transform 值会静默忽略，画面看着像"停住了"，
                // 实际上每帧还在算。这种状态最难查。
                bool diverged = false;
                for (int j = 0; j < d.Values.Count; j++)
                {
                    var v = d.Values[j];
                    if (float.IsNaN(v.Current) || float.IsInfinity(v.Current)
                        || float.IsNaN(v.Target) || float.IsInfinity(v.Target))
                    {
                        diverged = true;
                        break;
                    }
                }
                if (diverged)
                {
                    LogHelper.WriteLogToFile(
                        "[弹簧] 检测到数值发散（NaN/Infinity），强制落地并回收驱动器",
                        LogHelper.LogType.Error);
                    AnimationLog.Write("SpringDiverged", "发散，已强制落地并回收");
                    for (int j = 0; j < d.Values.Count; j++)
                    {
                        try { d.Values[j].Jump(float.IsNaN(d.Values[j].Target) ? 0f : d.Values[j].Target); }
                        catch { }
                    }
                    var cbDiv = d.OnSettled;
                    d.OnSettled = null;
                    try { cbDiv?.Invoke(); } catch { }
                    DetachOwner(d);
                    Drivers.RemoveAt(i);
                    continue;
                }

                bool moving = false;
                for (int j = 0; j < d.Values.Count; j++)
                {
                    if (d.Values[j].Step(dt)) moving = true;
                }

                try { d.OnStep?.Invoke(); } catch { }

                // ── 存活上限（2026-12-06）──
                //
                // 见 MaxDriverLifetimeMs 的注释。放在 OnStep 之后、settle 判断之前：
                // 这一帧的视觉已经落地了，再决定要不要强制收尾，不会出现"跳一下"。
                if (moving && !d.TimedOut && Environment.TickCount64 > d.DeadlineTicks)
                {
                    d.TimedOut = true;
                    LogHelper.WriteLogToFile(
                        "[弹簧] 驱动器超过 " + MaxDriverLifetimeMs + "ms 仍未收敛，强制落地（剩余位移会直接跳到位）",
                        LogHelper.LogType.Warning);
                    AnimationLog.Write("SpringTimeout", "超过 " + MaxDriverLifetimeMs + "ms 未收敛，已强制落地");
                    for (int j = 0; j < d.Values.Count; j++)
                    {
                        try { d.Values[j].Jump(d.Values[j].Target); } catch { }
                    }
                    try { d.OnStep?.Invoke(); } catch { }
                    var cbTo = d.OnSettled;
                    d.OnSettled = null;
                    try { cbTo?.Invoke(); } catch { }
                    DetachOwner(d);
                    Drivers.RemoveAt(i);
                    continue;
                }

                if (!moving)
                {
                    AnimationLog.Write("SpringSettled",
                        "驱动器收敛，剩余驱动器=" + (Drivers.Count - 1));
                    var cb = d.OnSettled;
                    d.OnSettled = null;
                    try { cb?.Invoke(); } catch { }
                    DetachOwner(d);
                    Drivers.RemoveAt(i);
                }
                else
                {
                    anyMoving = true;
                }
            }

            if (!anyMoving)
            {
                AnimationLog.Write("SpringIdle", "全部停稳，摘掉 Rendering 钩子");
                CompositionTarget.Rendering -= OnRendering;
                _hooked = false;
                _lastTicks = 0;
                _transformPairs.Clear();
            }
        }
    }
}

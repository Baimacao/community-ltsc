using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Ink_Canvas.Helpers
{
    /// <summary>
    /// 动画专用日志。和通用 LogHelper 分开，因为两者关注的东西不一样。
    ///
    /// 为什么不能直接用 LogHelper：
    ///   · 它每次写都要捕调用栈（拿文件名/行号）+ 走一遍文件权限检查 + 开关判定，
    ///     开销比写一行文本本身大得多；
    ///   · 动画路径是「每帧可能触发」的高频路径，一旦往里面塞通用日志，
    ///     帧率会直接掉下来。上游注释里明确写过「此前就发生过」。
    ///
    /// 所以这里做三条约束：
    ///   1. **只记状态变化点**（开始/结束/打断/异常/退化），绝不逐帧记录。
    ///      调用的方法名本身就说明了这一点，别拿它当 printf 用。
    ///   2. **每个 key 每秒最多 N 条**，超了静默丢弃。
    ///      用户快速连点折叠展开时，状态点会密集触发，不限流就是刷屏。
    ///   3. **默认关闭**，由设置项打开；关着的时候判一个 bool 就返回，零分配。
    ///
    /// 2026-12-06 加。起因：调弹簧参数时只能靠肉眼看，没有一条时间线能说明
    /// 「这次折叠到底动了几次、被谁打断、最后落在哪」。
    /// </summary>
    internal static class AnimationLog
    {
        /// <summary>是否启用。默认关闭，由设置控制。</summary>
        internal static bool Enabled { get; private set; }

        /// <summary>同一个 key 每秒最多写几条。8 条足够记录一次操作的全过程。</summary>
        private const int MaxLinesPerSecondPerKey = 8;

        /// <summary>
        /// 限流表：key → (这一秒的起始 tick, 已写条数)。
        ///
        /// 用 Environment.TickCount64 的「秒」做窗口而不是滑动窗口：
        /// 动画日志是诊断用的，精度要求不高，按秒切最简单也最便宜。
        /// 不用 Dictionary 的 Clear 而是懒清理已过期的项，避免在热路径上做全表扫描。
        /// </summary>
        private static readonly Dictionary<string, (long second, int count)> RateGuard
            = new Dictionary<string, (long second, int count)>(StringComparer.Ordinal);

        /// <summary>
        /// 从设置同步启用状态。启动时和设置页改动时各调一次。
        ///
        /// 为什么不在 Write 里直接读 Settings：那个属性链是
        /// SettingsManager.Settings?.Advanced?.IsAnimationLogEnabled，
        /// 每次判三个空值；虽然关着的时候也会提前返回，但放在每帧路径上仍不划算。
        /// 同步一次、之后只判一个 bool，是最省的做法。
        /// </summary>
        internal static void SyncFromSettings()
        {
            try
            {
                var s = Ink_Canvas.Windows.SettingsViews.Helpers.SettingsManager.Settings;
                var enabled = s?.Advanced?.IsAnimationLogEnabled ?? false;
                if (enabled != Enabled) SetEnabled(enabled);
            }
            catch { }
        }

        /// <summary>打开或关闭。状态没变时直接返回，避免每次启动都写一条。</summary>
        public static void SetEnabled(bool enabled)
        {
            if (Enabled == enabled) return;

            Enabled = enabled;
            // 切换时清空限流表：否则重新打开后的第一秒会沿用旧的「这一秒已经写过」，丢掉首批日志。
            RateGuard.Clear();

            LogHelper.WriteLogToFile(
                enabled ? "[动画日志] 已开启" : "[动画日志] 已关闭",
                LogHelper.LogType.Info);
        }

        /// <summary>
        /// 记一条。key 建议用「动画名的稳定标识」，例如 "FloatingBarFold"。
        /// 关着的时候第一步判 bool 就返回，不产生任何分配。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Write(string key, string message)
        {
            if (!Enabled) return;

            try
            {
                long second = Environment.TickCount64 / 1000;

                if (RateGuard.TryGetValue(key, out var entry))
                {
                    if (entry.second == second)
                    {
                        if (entry.count >= MaxLinesPerSecondPerKey) return;   // 超限，静默丢弃
                        RateGuard[key] = (second, entry.count + 1);
                    }
                    else
                    {
                        RateGuard[key] = (second, 1);
                    }
                }
                else
                {
                    RateGuard[key] = (second, 1);
                }

                LogHelper.WriteLogToFile(
                    "[动画][" + key + "] " + message,
                    LogHelper.LogType.Trace);
            }
            catch
            {
                // 日志绝不能因为自己出错而影响动画
            }
        }

        /// <summary>限流表条目过多时清一次（正常用不到，防的是 key 拼错导致无限增长）。</summary>
        internal static void TrimIfNeeded()
        {
            if (RateGuard.Count <= 64) return;
            RateGuard.Clear();
        }
    }
}

using System;
using System.IO;
using System.Text;

namespace Ink_Canvas.Helpers
{
    /// <summary>
    /// 原子写文件的统一入口。
    ///
    /// 为什么需要它：File.WriteAllText / bitmap.Save 这类写法是「先按需要截断目标，
    /// 再往里写」。写到一半失败（磁盘满、进程被结束、杀毒软件正在扫这个文件、
    /// 退出保险丝超时强杀）就留下一个半截文件 —— 大小不为 0，看起来像写成功了，
    /// 下次读的时候才炸。
    ///
    /// 做法的三段：写临时文件 → 同一个卷内 Move 覆盖 → 失败删临时文件。
    /// 临时文件必须和目标同目录：跨卷 Move 不是原子操作，会退化成复制。
    /// 临时文件名带随机后缀：同一个路径被两处并发保存时不能撞名。
    ///
    /// 这条不是"将来可能有用"。2026-12-01 查配置写入路径时发现
    /// Settings.json / StartupCount / 笔迹文件全走的是非原子写，
    /// 而退出保险丝（App.ArmExitFuse）会在清理链卡住时强杀进程 ——
    /// 时序上正好能撞进这个窗口。
    /// </summary>
    public static class AtomicFile
    {
        /// <summary>
        /// 把内容原子地写到 destination。save 拿到一个临时路径，往里写就行。
        /// </summary>
        public static void Write(string destination, Action<string> save)
        {
            if (string.IsNullOrEmpty(destination)) throw new ArgumentNullException(nameof(destination));
            if (save == null) throw new ArgumentNullException(nameof(save));

            string directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            string tmp = destination + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            try
            {
                save(tmp);
                File.Move(tmp, destination, true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }

        /// <summary>
        /// 文本版本的快捷键。encoding 传 null 时用无 BOM 的 UTF-8。
        /// </summary>
        public static void WriteAllText(string destination, string text, Encoding encoding = null)
        {
            encoding ??= new UTF8Encoding(false);
            Write(destination, tmp => File.WriteAllText(tmp, text, encoding));
        }
    }
}

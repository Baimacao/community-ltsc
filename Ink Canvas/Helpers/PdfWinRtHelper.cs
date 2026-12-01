using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Ink_Canvas.Helpers
{
    /// <summary>
    /// 使用 Windows.Data.Pdf（WinRT）将 PDF 页渲染为 WPF 可用的位图。
    /// </summary>
    internal static class PdfWinRtHelper
    {
        /// <summary>
        /// 从任意本地路径加载 PDF。
        ///
        /// LTSC（2026-12-01 班测「导入 PDF 显示路径错误」）：
        ///
        /// 原来用的是 StorageFile.GetFileFromPathAsync(path)。那个 API 受 WinRT 的
        /// 应用容器限制 —— 它只能读「库」里的东西（文档、图片、下载等已知文件夹），
        /// 或者应用自己有权访问的位置。老师从桌面、U 盘、或者 D 盘某个文件夹里
        /// 选 PDF，这条就会抛 UnauthorizedAccessException，界面上看到的是
        /// 「路径错误」，实际上路径是对的，是权限模型不接受。
        ///
        /// 改成自己开文件流构造 RandomAccessStream，再交给 PdfDocument：
        /// 走的是普通 .NET 文件 IO，只受 NTFS 权限约束，和用户双击打开一致。
        ///
        /// 顺手把异常吞掉换成返回 null —— 调用方据此提示「打不开」而不是崩。
        /// </summary>
        /// <summary>
        /// 已加载的 PDF 文档 + 它依赖的流。
        ///
        /// LTSC（2026-12-01 18:30 班测「PDF 导入后没有内容」）：
        ///
        /// 上一版写成 `using (fs) using (ras) { return LoadFromStreamAsync(ras) }`，
        /// 两个 using 在 return 之后立刻释放流。但 PdfDocument 不是把整个文件读完
        /// 就完事——它之后每次 GetPage / RenderToStreamAsync 都还要从这条流读。
        /// 流关掉之后页数能读到（那一瞬间还没释放），但渲染直接返回 null，
        /// 于是控件建出来了、侧边栏有页码、页面却是空白。
        ///
        /// 所以流必须活到文档用完为止。这里把「文档 + 它依赖的流」放一起，
        /// 由调用方在 finally 里整体释放。
        /// </summary>
        internal sealed class LoadedPdf : IDisposable
        {
            internal PdfDocument Document { get; }
            private readonly Stream _backing;

            internal LoadedPdf(PdfDocument document, Stream backing)
            {
                Document = document;
                _backing = backing;
            }

            public void Dispose()
            {
                // PdfDocument 是 WinRT 类型，编译期不实现 IDisposable，
                // 但运行时是 IClosable，可以当 IDisposable 释放。
                try { ((object)Document as IDisposable)?.Dispose(); } catch { }
                try { _backing?.Dispose(); } catch { }
            }
        }

        private static async Task<LoadedPdf> LoadFromPathAsync(string pdfPath)
        {
            FileStream fs = null;
            MemoryStream copy = null;
            try
            {
                // 先整个读进内存：
                //   · PDF 通常几 MB，读进内存代价可接受；
                //   · 读完就能关掉原文件，老师之后挪走/删除文件也不影响已插入的页面；
                //   · MemoryStream 可以随意 Seek，WinRT 的 PDF 渲染器要反复读它。
                fs = new FileStream(pdfPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                copy = new MemoryStream();
                await fs.CopyToAsync(copy);
                copy.Position = 0;

                var ras = copy.AsRandomAccessStream();
                var doc = await PdfDocument.LoadFromStreamAsync(ras).AsTask();

                // 流的所有权交给 LoadedPdf，它负责一起释放。
                var owned = copy;
                copy = null;
                return new LoadedPdf(doc, owned);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile(
                    "PDF 加载失败：" + pdfPath + " — " + ex.GetType().Name + ": " + ex.Message,
                    LogHelper.LogType.Warning);
                try { copy?.Dispose(); } catch { }
                return null;
            }
            finally
            {
                try { fs?.Dispose(); } catch { }
            }
        }

        public static async Task<uint> GetPageCountAsync(string pdfPath)
        {
            if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
                return 0;

            var loaded = await LoadFromPathAsync(pdfPath);
            if (loaded == null) return 0;
            try
            {
                if (loaded.Document.IsPasswordProtected)
                    return 0;
                return loaded.Document.PageCount;
            }
            finally
            {
                loaded.Dispose();
            }
        }

        public static async Task<BitmapSource> RenderPageToBitmapSourceAsync(string pdfPath, uint pageIndex)
        {
            if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
                return null;

            var loaded = await LoadFromPathAsync(pdfPath);
            if (loaded == null) return null;
            try
            {
                var doc = loaded.Document;
                if (doc.IsPasswordProtected)
                    return null;
                if (pageIndex >= doc.PageCount)
                    return null;

                return await RenderPageCoreAsync(doc, pageIndex);
            }
            finally
            {
                // 流必须活到渲染完。上一次就是在渲染前把流关了，页面空白。
                loaded.Dispose();
            }
        }

        private static async Task<BitmapSource> RenderPageCoreAsync(PdfDocument doc, uint pageIndex)
        {
            var page = doc.GetPage(pageIndex);
            try
            {
                using (var ras = new InMemoryRandomAccessStream())
                {
                    await page.RenderToStreamAsync(ras).AsTask();
                    ras.Seek(0);

                    var ms = new MemoryStream();
                    using (var netStream = ras.AsStreamForRead())
                        netStream.CopyTo(ms);
                    ms.Position = 0;

                    try
                    {
                        return await Application.Current.Dispatcher.InvokeAsync(() =>
                        {
                            var bi = new BitmapImage();
                            bi.BeginInit();
                            bi.StreamSource = ms;
                            bi.CacheOption = BitmapCacheOption.OnLoad;
                            bi.EndInit();
                            bi.Freeze();
                            return (BitmapSource)bi;
                        });
                    }
                    finally
                    {
                        ms.Dispose();
                    }
                }
            }
            finally
            {
                (page as IDisposable)?.Dispose();
            }
        }
    }
}

using Ink_Canvas.Helpers;
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Ink;
using System.Windows.Media.Imaging;

namespace Ink_Canvas
{
    public partial class MainWindow : Ink_Canvas.Helpers.PerformanceTransparentWin
    {
        /// <summary>
        /// 在切页/加页场景下使用：先捕获当前画面到内存并克隆墨迹，然后立即返回；截图与墨迹保存在后台异步执行，不阻塞切页。
        /// 调用方应在调用本方法后立即执行 SaveStrokes、ClearStrokes、切页、RestoreStrokes 等逻辑。
        /// </summary>
        /// <param name="isHideNotification">是否隐藏保存成功通知</param>
        /// <param name="fileName">截图文件名（可选）</param>
        private void CaptureAndEnqueueScreenshotSave(bool isHideNotification, string fileName = null)
        {
            var savePath = Settings.Automation.IsSaveScreenshotsInDateFolders
                ? GetDateFolderPath(fileName)
                : GetDefaultFolderPath();

            System.Drawing.Bitmap bitmap = null;
            StrokeCollection strokesToSave = null;
            int pageIndexForStrokes = 0;
            string strokeSavePath = null;

            try
            {
                bitmap = CaptureScreenshotToBitmap();
                if (bitmap == null) return;

                if (Settings.Automation.IsAutoSaveStrokesAtScreenshot && inkCanvas.Strokes.Count > 0)
                {
                    strokesToSave = inkCanvas.Strokes.Clone();
                    pageIndexForStrokes = CurrentWhiteboardIndex;
                    var basePath = Settings.Automation.AutoSavedStrokesLocation
                        + @"\Auto Saved - BlackBoard Strokes";
                    if (!Directory.Exists(basePath)) Directory.CreateDirectory(basePath);
                    string stem;
                    if (Settings.Automation.IsUseCustomSaveFileName)
                    {
                        stem = SaveFileNameHelper.Render(Settings.Automation.CustomSaveFileNameTemplate,
                            new SaveFileNameContext
                            {
                                Mode = "BlackBoard",
                                Type = "Auto",
                                Page = pageIndexForStrokes,
                                Count = strokesToSave.Count
                            });
                    }
                    else
                    {
                        stem = $"{DateTime.Now:yyyy-MM-dd HH-mm-ss-fff} Page-{pageIndexForStrokes} StrokesCount-{strokesToSave.Count}";
                    }
                    strokeSavePath = Path.Combine(basePath, stem + ".icstk");
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"CaptureAndEnqueueScreenshotSave 捕获失败: {ex}", LogHelper.LogType.Error);
                bitmap?.Dispose();
                return;
            }

            var bitmapToSave = bitmap;
            var path = savePath;
            var hideNotification = isHideNotification;

            _ = Task.Run(async () =>
            {
                try
                {
                    if (bitmapToSave != null)
                    {
                        // 原子写：不再直接 bitmap.Save(path)，见 WriteFileAtomically。
                        // 注意 bitmap 要在 Save 里用，Dispose 必须放到 finally，
                        // 否则写失败时这张位图就漏了（原来 catch 里也有一次 Dispose，
                        // 但正常路径失败会走到两处都调，逻辑绕）。
                        try
                        {
                            WriteFileAtomically(path, tmp => bitmapToSave.Save(tmp, ImageFormat.Png));
                        }
                        finally
                        {
                            bitmapToSave.Dispose();
                        }
                    }

                    if (strokesToSave != null && !string.IsNullOrEmpty(strokeSavePath))
                    {
                        // 同一条链上的笔迹文件：原来是 FileMode.Create 直接截断再写，
                        // 中途失败会留下 0 字节的 .icstk，下次读取直接报错。
                        WriteFileAtomically(strokeSavePath, tmp =>
                        {
                            using (var fs = new FileStream(tmp, FileMode.Create))
                            {
                                strokesToSave.Save(fs);
                            }
                        });
                    }

                    if (!hideNotification && !string.IsNullOrEmpty(path))
                    {
                        Dispatcher.Invoke(() => ShowNotification(string.Format(Properties.MainWindowStrings.Main_Screenshot_SaveSuccess, path)));
                    }

                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"后台保存截图/墨迹失败: {ex}", LogHelper.LogType.Error);
                    bitmapToSave?.Dispose();
                }
            });
        }

        /// <summary>
        /// 把 PNG 原子地写到磁盘：先写同目录下的 .tmp，成功后再整体替换。
        ///
        /// LTSC（2026-11-30）：原来直接 bitmap.Save(path) —— GDI+ 会先按需要
        /// 截断目标文件再往里写。写到一半失败（磁盘满、进程被结束、杀毒软件
        /// 正在扫描同一个文件）就留下一个半截的 png：
        ///   · 大小不为 0，看起来像存成功了
        ///   · 实际打不开，而且它会占用那个文件名，下一次同名保存直接撞上
        ///
        /// 老师说「截图存坏了」时，坏的就是这种文件 —— 从名字和大小都看不出来。
        ///
        /// 为什么用 File.Move(tmp, dest, true) 而不是 File.Replace：
        /// Replace 要求目标**已经存在**，且会牵扯备份文件；Move 的覆盖重载
        /// 走的是 MoveFileEx(MOVEFILE_REPLACE_EXISTING)，同卷上同样是原子的，
        /// 而且目标存在与不存在两种情况都能处理。
        /// </summary>
        /// <param name="save">真正写文件的动作，参数是临时文件路径。</param>
        /// <param name="destination">最终路径。</param>
        private static void WriteFileAtomically(string destination, Action<string> save)
        {
            if (string.IsNullOrEmpty(destination)) throw new ArgumentNullException(nameof(destination));
            if (save == null) throw new ArgumentNullException(nameof(save));

            // 临时文件必须和目标在同一个目录：跨卷 Move 不是原子的，还会变成复制。
            string directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            // 加 Guid 后缀：同一个路径被并发保存两次时，临时文件名不能撞。
            string tmp = destination + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";

            try
            {
                save(tmp);
                File.Move(tmp, destination, true);
            }
            catch
            {
                // 失败就把半成品清掉。清不掉也不能盖住原来的异常。
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }

        /// <summary>
        /// 将当前屏幕内容捕获为位图（仅内存，不写文件）。调用方或后台任务负责 Dispose。
        /// </summary>
        private System.Drawing.Bitmap CaptureScreenshotToBitmap()
        {
            var rc = SystemInformation.VirtualScreen;
            var bitmap = new System.Drawing.Bitmap(rc.Width, rc.Height, PixelFormat.Format32bppArgb);
            using (var memoryGraphics = Graphics.FromImage(bitmap))
            {
                memoryGraphics.CompositingQuality = CompositingQuality.HighQuality;
                memoryGraphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                memoryGraphics.SmoothingMode = SmoothingMode.HighQuality;
                memoryGraphics.CompositingMode = CompositingMode.SourceOver;
                memoryGraphics.CopyFromScreen(rc.X, rc.Y, 0, 0, rc.Size, CopyPixelOperation.SourceCopy);
            }
            return bitmap;
        }

        /// <summary>
        /// 保存截图
        /// </summary>
        /// <param name="isHideNotification">是否隐藏通知</param>
        /// <param name="fileName">文件名</param>
        /// <remarks>
        /// 该方法会：
        /// 1. 根据设置确定保存路径
        /// 2. 调用CaptureAndSaveScreenshot方法捕获并保存截图
        /// 3. 如果设置了自动保存墨迹，调用SaveInkCanvasStrokes方法保存墨迹
        /// </remarks>
        private void SaveScreenShot(bool isHideNotification, string fileName = null)
        {
            var savePath = Settings.Automation.IsSaveScreenshotsInDateFolders
                ? GetDateFolderPath(fileName)
                : GetDefaultFolderPath();

            CaptureAndSaveScreenshot(savePath, isHideNotification);

            if (Settings.Automation.IsAutoSaveStrokesAtScreenshot)
                SaveInkCanvasStrokes(false);
        }

        /// <summary>
        /// 保存截图到桌面
        /// </summary>
        /// <remarks>
        /// 该方法会：
        /// 1. 生成桌面路径和文件名
        /// 2. 调用CaptureAndSaveScreenshot方法捕获并保存截图到桌面
        /// 3. 如果设置了自动保存墨迹，调用SaveInkCanvasStrokes方法保存墨迹
        /// </remarks>
        internal void SaveScreenShotToDesktop()
        {
            var desktopPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                $"{GetScreenshotFileNameStem()}.png");

            CaptureAndSaveScreenshot(desktopPath, false);

            if (Settings.Automation.IsAutoSaveStrokesAtScreenshot)
                SaveInkCanvasStrokes(false);
        }

        internal async Task SaveAreaScreenShotToDesktop()
        {
            var originalVisibility = Visibility;
            try
            {
                var inkOverlayPreview = CreateInkOverlayPreviewBitmapSource();
                Visibility = Visibility.Hidden;
                await Task.Delay(200);

                var screenshotResult = await ShowScreenshotSelector(inkOverlayPreview);

                if (!screenshotResult.HasValue)
                {
                    ShowNotification(Properties.MainWindowStrings.Main_Screenshot_Cancelled);
                    return;
                }

                if (screenshotResult.Value.AddToWhiteboard)
                {
                    await AddScreenshotToNewWhiteboardPage(screenshotResult.Value);
                    return;
                }

                if (screenshotResult.Value.Area.Width <= 0 || screenshotResult.Value.Area.Height <= 0)
                {
                    ShowNotification(Properties.MainWindowStrings.Main_Screenshot_NoValidArea);
                    return;
                }

                var desktopPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    $"{GetScreenshotFileNameStem()}.png");

                using (var originalBitmap = CaptureScreenArea(screenshotResult.Value.Area))
                {
                    if (originalBitmap == null)
                    {
                        ShowNotification(Properties.MainWindowStrings.Main_Screenshot_Failed);
                        return;
                    }

                    Bitmap finalBitmap = originalBitmap;
                    bool needDisposeFinalBitmap = false;

                    try
                    {
                        if (screenshotResult.Value.IncludeInk && screenshotResult.Value.InkOverlayBitmapSource != null)
                        {
                            var withInkBitmap = OverlayInkOnCapturedBitmap(finalBitmap, screenshotResult.Value.Area, screenshotResult.Value.InkOverlayBitmapSource);
                            if (withInkBitmap != null && withInkBitmap != finalBitmap)
                            {
                                if (needDisposeFinalBitmap && finalBitmap != originalBitmap)
                                {
                                    finalBitmap.Dispose();
                                }
                                finalBitmap = withInkBitmap;
                                needDisposeFinalBitmap = true;
                            }
                        }

                        if (screenshotResult.Value.Path != null && screenshotResult.Value.Path.Count > 0)
                        {
                            var maskedBitmap = ApplyShapeMask(finalBitmap, screenshotResult.Value.Path, screenshotResult.Value.Area);
                            if (maskedBitmap != null && maskedBitmap != finalBitmap)
                            {
                                if (needDisposeFinalBitmap && finalBitmap != originalBitmap)
                                {
                                    finalBitmap.Dispose();
                                }
                                finalBitmap = maskedBitmap;
                                needDisposeFinalBitmap = true;
                            }
                        }

                        WriteFileAtomically(desktopPath, tmp => finalBitmap.Save(tmp, ImageFormat.Png));
                        ShowNotification(string.Format(Properties.MainWindowStrings.Main_Screenshot_SaveSuccess, desktopPath));
                    }
                    finally
                    {
                        if (needDisposeFinalBitmap && finalBitmap != originalBitmap)
                        {
                            finalBitmap.Dispose();
                        }
                    }
                }

                if (Settings.Automation.IsAutoSaveStrokesAtScreenshot)
                    SaveInkCanvasStrokes(false);
            }
            catch (Exception ex)
            {
                ShowNotification(string.Format(Properties.MainWindowStrings.Main_Screenshot_FailedWithError, ex.Message));
            }
            finally
            {
                Visibility = originalVisibility;
            }
        }

        private async Task AddScreenshotToNewWhiteboardPage(ScreenshotResult screenshotResult)
        {
            // 先在当前场景准备截图数据，再进白板，避免误截到白板页面
            BitmapSource bitmapSourceForClipboard = null;

            // 摄像头截图（BitmapSource）
            if (screenshotResult.CameraBitmapSource != null)
            {
                bitmapSourceForClipboard = screenshotResult.CameraBitmapSource;
            }
            // 摄像头截图（Bitmap）
            else if (screenshotResult.CameraImage != null)
            {
                bitmapSourceForClipboard = ConvertBitmapToBitmapSource(screenshotResult.CameraImage);
            }
            else
            {
                if (screenshotResult.Area.Width <= 0 || screenshotResult.Area.Height <= 0)
                {
                    ShowNotification(Properties.MainWindowStrings.Main_Screenshot_NoValidArea);
                    return;
                }

                using (var originalBitmap = CaptureScreenArea(screenshotResult.Area))
                {
                    if (originalBitmap == null)
                    {
                        ShowNotification(Properties.MainWindowStrings.Main_Screenshot_Failed);
                        return;
                    }

                    Bitmap finalBitmap = originalBitmap;
                    bool needDisposeFinalBitmap = false;

                    try
                    {
                        if (screenshotResult.IncludeInk && screenshotResult.InkOverlayBitmapSource != null)
                        {
                            var withInkBitmap = OverlayInkOnCapturedBitmap(finalBitmap, screenshotResult.Area, screenshotResult.InkOverlayBitmapSource);
                            if (withInkBitmap != null && withInkBitmap != finalBitmap)
                            {
                                if (needDisposeFinalBitmap && finalBitmap != originalBitmap)
                                {
                                    finalBitmap.Dispose();
                                }
                                finalBitmap = withInkBitmap;
                                needDisposeFinalBitmap = true;
                            }
                        }

                        if (screenshotResult.Path != null && screenshotResult.Path.Count > 0)
                        {
                            var maskedBitmap = ApplyShapeMask(finalBitmap, screenshotResult.Path, screenshotResult.Area);
                            if (maskedBitmap != null && maskedBitmap != finalBitmap)
                            {
                                if (needDisposeFinalBitmap && finalBitmap != originalBitmap)
                                {
                                    finalBitmap.Dispose();
                                }
                                finalBitmap = maskedBitmap;
                                needDisposeFinalBitmap = true;
                            }
                        }

                        bitmapSourceForClipboard = ConvertBitmapToBitmapSource(finalBitmap);
                    }
                    finally
                    {
                        if (needDisposeFinalBitmap && finalBitmap != originalBitmap)
                        {
                            finalBitmap.Dispose();
                        }
                    }
                }
            }

            if (bitmapSourceForClipboard == null)
            {
                ShowNotification(Properties.MainWindowStrings.Main_Screenshot_ConvertFailed);
                return;
            }

            // 图像已拷贝到内存后再进入白板
            bitmapSourceForClipboard.Freeze();

            if (currentMode != 1)
            {
                SwitchToBoardMode();
                await Task.Delay(150);
            }

            BtnWhiteBoardAdd_Click(null, new RoutedEventArgs());

            await InsertBitmapSourceToCanvas(bitmapSourceForClipboard);
        }

        /// <summary>
        /// 提取公共的截图和保存逻辑
        /// </summary>
        /// <param name="savePath">保存路径</param>
        /// <param name="isHideNotification">是否隐藏通知</param>
        /// <remarks>
        /// 该方法会：
        /// 1. 获取虚拟屏幕边界
        /// 2. 创建位图并设置高质量渲染
        /// 3. 从屏幕复制内容到位图
        /// 4. 确保保存目录存在
        /// 5. 保存为PNG格式
        /// 6. 如果不隐藏通知，显示保存成功通知
        /// 7. 异步上传截图到Dlass
        /// </remarks>
        private void CaptureAndSaveScreenshot(string savePath, bool isHideNotification)
        {
            var rc = SystemInformation.VirtualScreen;

            using (var bitmap = new Bitmap(rc.Width, rc.Height, PixelFormat.Format32bppArgb))
            using (var memoryGraphics = Graphics.FromImage(bitmap))
            {
                // 设置高质量渲染
                memoryGraphics.CompositingQuality = CompositingQuality.HighQuality;
                memoryGraphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                memoryGraphics.SmoothingMode = SmoothingMode.HighQuality;
                memoryGraphics.CompositingMode = CompositingMode.SourceOver;

                memoryGraphics.CopyFromScreen(rc.X, rc.Y, 0, 0, rc.Size, CopyPixelOperation.SourceCopy);

                // 使用PNG格式保存，确保透明度信息不丢失。
                // 原子写：写一半失败不会留下半截 png 占着文件名。
                WriteFileAtomically(savePath, tmp => bitmap.Save(tmp, ImageFormat.Png));
            }

            if (!isHideNotification)
            {
                Task.Delay(100).ContinueWith(t =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        ShowNotification(string.Format(Properties.MainWindowStrings.Main_Screenshot_SaveSuccess, savePath));
                    });
                });
            }
        }

        /// <summary>
        /// 获取日期文件夹路径
        /// </summary>
        /// <param name="fileName">文件名</param>
        /// <returns>日期文件夹路径</returns>
        /// <remarks>
        /// 该方法会：
        /// 1. 如果文件名为空，使用当前时间作为文件名
        /// 2. 获取基础路径和日期文件夹名
        /// 3. 组合路径并返回
        /// </remarks>
        private string GetDateFolderPath(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = Settings.Automation.IsUseCustomSaveFileName
                    ? SaveFileNameHelper.Render(Settings.Automation.CustomSaveFileNameTemplate,
                        new SaveFileNameContext { Mode = "Screenshot", Type = "Auto", Count = inkCanvas?.Strokes?.Count })
                    : DateTime.Now.ToString("HH-mm-ss");
            }

            var basePath = Settings.Automation.AutoSavedStrokesLocation;
            var dateFolder = DateTime.Now.ToString("yyyyMMdd");
            var safeRelativePath = SanitizeScreenshotRelativePath(fileName);

            return Path.Combine(
                basePath,
                "Auto Saved - Screenshots",
                dateFolder,
                safeRelativePath + ".png");
        }

        private static string SanitizeScreenshotRelativePath(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return DateTime.Now.ToString("HH-mm-ss");

            var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
            var parts = relativePath
                .Split(separators, StringSplitOptions.RemoveEmptyEntries)
                .Select(SanitizePathPart)
                .Where(part => !string.IsNullOrWhiteSpace(part));

            var sanitized = Path.Combine(parts.ToArray());
            return string.IsNullOrWhiteSpace(sanitized) ? DateTime.Now.ToString("HH-mm-ss") : sanitized;
        }

        private static string SanitizePathPart(string pathPart)
        {
            var invalidChars = Path.GetInvalidFileNameChars();
            var chars = pathPart.Select(c => invalidChars.Contains(c) ? '_' : c).ToArray();
            var sanitized = new string(chars).Trim().TrimEnd('.', ' ');
            return sanitized == "." || sanitized == ".." ? "_" : sanitized;
        }

        /// <summary>
        /// 获取默认文件夹路径
        /// </summary>
        /// <returns>默认文件夹路径</returns>
        /// <remarks>
        /// 该方法会：
        /// 1. 获取基础路径
        /// 2. 组合截图文件夹路径
        /// 3. 确保截图文件夹存在
        /// 4. 生成文件名并组合完整路径返回
        /// </remarks>
        private string GetDefaultFolderPath()
        {
            var basePath = Settings.Automation.AutoSavedStrokesLocation;
            var screenshotsFolder = Path.Combine(basePath, "Auto Saved - Screenshots");

            if (!Directory.Exists(screenshotsFolder))
            {
                Directory.CreateDirectory(screenshotsFolder);
            }

            return Path.Combine(
                screenshotsFolder,
                $"{GetScreenshotFileNameStem()}.png");
        }

        private string GetScreenshotFileNameStem()
        {
            if (Settings.Automation.IsUseCustomSaveFileName)
            {
                return SaveFileNameHelper.Render(Settings.Automation.CustomSaveFileNameTemplate,
                    new SaveFileNameContext { Mode = "Screenshot", Type = "Auto", Count = inkCanvas?.Strokes?.Count });
            }
            return DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        }
    }
}

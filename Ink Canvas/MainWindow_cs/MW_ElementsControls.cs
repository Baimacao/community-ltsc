using Ink_Canvas.Controls;
using Ink_Canvas.Helpers;
using Ink_Canvas.Properties;
using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Path = System.IO.Path;

namespace Ink_Canvas
{
    public partial class MainWindow : Ink_Canvas.Helpers.PerformanceTransparentWin
    {
        /// <summary>
        /// 当前选中的可操作元素
        /// </summary>
        private FrameworkElement currentSelectedElement;

        /// <summary>
        /// 是否正在拖动
        /// </summary>
        private bool isDragging;

        /// <summary>
        /// 拖动起始点
        /// </summary>
        private Point dragStartPoint;

        /// <summary>页码侧栏当前订阅 <see cref="PdfEmbeddedView.PageNavigationStateChanged"/> 的 PDF 视图。</summary>
        private PdfEmbeddedView _pdfPageSidebarEventSource;

        private bool _pdfSidebarPositionRefreshPending;

        /// <summary>为 true 时，下一次成功算出 PDF 边界后的侧栏定位使用宿主 Visual 变换（仅用于刚插入/恢复 PDF 的首帧对齐）。</summary>
        private bool _pdfSidebarNextPositionUseHostTransform;

        #region Image
        /// <summary>
        /// 处理图片插入按钮点击事件
        /// </summary>
        /// <param name="sender">事件发送者</param>
        /// <param name="e">事件参数</param>
        /// <remarks>
        /// - 打开文件选择对话框，选择图片文件
        /// - 创建并压缩图片
        /// - 设置图片属性，避免被InkCanvas选择系统处理
        /// - 初始化InkCanvas选择设置
        /// - 添加图片到画布
        /// - 等待图片加载完成后进行后续处理
        /// - 初始化TransformGroup
        /// - 居中缩放图片
        /// - 绑定事件处理器
        /// - 提交到时间机器历史记录
        /// - 插入图片后切换到选择模式并刷新浮动栏高光显示
        /// </remarks>
        private async void BtnImageInsert_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog openFileDialog = new OpenFileDialog();
            openFileDialog.Filter = MainWindowStrings.Main_FileInsert_OpenDialogFilter;

            if (openFileDialog.ShowDialog() == true)
            {
                string filePath = openFileDialog.FileName;
                string extension = Path.GetExtension(filePath);

                FrameworkElement element = IsSupportedMediaExtension(extension)
                    ? await CreateMediaElementAsync(filePath)
                    : await CreateAndCompressImageAsync(filePath);

                if (element != null)
                {
                    string timestamp = IsCanvasMediaElement(element)
                        ? "media_" + DateTime.Now.ToString("yyyyMMdd_HH_mm_ss_fff")
                        : "img_" + DateTime.Now.ToString("yyyyMMdd_HH_mm_ss_fff");
                    if (string.IsNullOrEmpty(element.Name)) element.Name = timestamp;

                    // 设置图片属性，避免被InkCanvas选择系统处理
                    element.IsHitTestVisible = true;
                    element.Focusable = false;

                    // 初始化InkCanvas选择设置
                    InitializeInkCanvasSelectionSettings();

                    // 先添加到画布
                    inkCanvas.Children.Add(element);

                    // 等待图片加载完成后再进行后续处理
                    element.Loaded += (s, args) =>
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            // 初始化TransformGroup
                            InitializeElementTransform(element);

                            // 居中缩放
                            CenterAndScaleElement(element);

                            // 最后绑定事件处理器
                            BindElementEvents(element);

                            if (element is PdfEmbeddedView)
                                _pdfSidebarNextPositionUseHostTransform = true;
                            SyncPdfPageSidebarWithCanvas();

                            LogHelper.WriteLogToFile($"图片插入完成: {element.Name}");
                        }), DispatcherPriority.Loaded);
                    };

                    timeMachine.CommitElementInsertHistory(element);

                    // 插入图片后切换到选择模式并刷新浮动栏高光显示
                    SetCurrentToolMode(InkCanvasEditingMode.Select);
                    UpdateCurrentToolMode("select");
                    HideSubPanels("select");
                }
            }
        }

        /// <summary>
        /// 初始化元素的TransformGroup
        /// </summary>
        /// <param name="element">要初始化的元素</param>
        /// <remarks>
        /// - 创建TransformGroup
        /// - 添加ScaleTransform、TranslateTransform和RotateTransform
        /// - 设置元素的RenderTransform
        /// </remarks>
        private void InitializeElementTransform(FrameworkElement element)
        {
            var transformGroup = new TransformGroup();
            transformGroup.Children.Add(new ScaleTransform(1, 1));
            transformGroup.Children.Add(new TranslateTransform(0, 0));
            transformGroup.Children.Add(new RotateTransform(0));
            element.RenderTransform = transformGroup;
        }

        /// <summary>
        /// 绑定元素事件处理器
        /// </summary>
        /// <param name="element">要绑定事件的元素</param>
        /// <remarks>
        /// - 绑定鼠标事件（MouseLeftButtonDown、MouseLeftButtonUp、MouseMove、MouseWheel）
        /// - 启用触摸操作
        /// - 绑定触摸事件（ManipulationDelta、ManipulationCompleted）
        /// - 设置光标为手形
        /// - 禁用InkCanvas对图片的选择处理
        /// </remarks>
        private void BindElementEvents(FrameworkElement element)
        {
            if (element is CanvasMediaControl mediaControl)
            {
                mediaControl.RegisterSelectHandler(Element_MouseLeftButtonDown);
                mediaControl.RegisterTouchSelectHandler(Element_TouchDown);
            }
            else
            {
                element.MouseLeftButtonDown += Element_MouseLeftButtonDown;
                element.TouchDown += Element_TouchDown;
            }

            element.MouseLeftButtonUp += Element_MouseLeftButtonUp;
            element.MouseMove += Element_MouseMove;
            element.MouseWheel += Element_MouseWheel;
            element.TouchUp += Element_TouchUp;

            // 触摸事件
            element.IsManipulationEnabled = true;
            element.ManipulationDelta += Element_ManipulationDelta;
            element.ManipulationCompleted += Element_ManipulationCompleted;

            // 设置光标
            element.Cursor = Cursors.Hand;

            // 禁用InkCanvas对图片的选择处理
            element.IsHitTestVisible = true;
            element.Focusable = false;
        }

        /// <summary>
        /// 处理元素鼠标左键按下事件
        /// </summary>
        /// <param name="sender">事件发送者</param>
        /// <param name="e">事件参数</param>
        /// <remarks>
        /// - 检查编辑模式是否为选择模式
        /// - 取消之前选中的元素
        /// - 选中当前元素
        /// - 开始拖动
        /// - 捕获鼠标
        /// - 设置光标为全尺寸光标
        /// </remarks>
        private void Element_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (TryBlockFrozenPageMutation("移动图片"))
            {
                e.Handled = true;
                return;
            }
            if (sender is FrameworkElement element)
            {
                if (element is CanvasMediaControl && CanvasMediaControl.IsInteractiveChildTarget(e.OriginalSource as DependencyObject))
                {
                    e.Handled = false;
                    return;
                }
                if (inkCanvas.EditingMode != InkCanvasEditingMode.Select)
                {
                    e.Handled = false;
                    return;
                }

                // 取消之前选中的元素
                if (currentSelectedElement != null && currentSelectedElement != element)
                {
                    // 保存当前编辑模式
                    var previousEditingMode = inkCanvas.EditingMode;
                    UnselectElement(currentSelectedElement);
                    // 恢复编辑模式
                    inkCanvas.EditingMode = previousEditingMode;
                }

                // 选中当前元素
                SelectElement(element);

                // 开始拖动
                isDragging = true;
                dragStartPoint = e.GetPosition(inkCanvas);
                element.CaptureMouse();
                element.Cursor = Cursors.SizeAll;

                e.Handled = true;
            }
        }

        /// <summary>
        /// 处理元素鼠标左键释放事件
        /// </summary>
        /// <param name="sender">事件发送者</param>
        /// <param name="e">事件参数</param>
        /// <remarks>
        /// - 停止拖动
        /// - 释放鼠标捕获
        /// - 恢复光标为手形
        /// </remarks>
        private void Element_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement element)
            {
                isDragging = false;
                element.ReleaseMouseCapture();
                element.Cursor = Cursors.Hand;

                e.Handled = true;
            }
        }

        /// <summary>
        /// 处理元素触摸释放事件
        /// </summary>
        /// <param name="sender">事件发送者</param>
        /// <param name="e">事件参数</param>
        /// <remarks>
        /// - 停止拖动
        /// - 释放触摸捕获
        /// - 恢复光标为手形
        /// </remarks>
        private void Element_TouchUp(object sender, TouchEventArgs e)
        {
            if (sender is FrameworkElement element)
            {
                isDragging = false;
                element.ReleaseTouchCapture(e.TouchDevice);
                element.Cursor = Cursors.Hand;

                e.Handled = true;
            }
        }

        /// <summary>
        /// 处理元素鼠标移动事件
        /// </summary>
        /// <param name="sender">事件发送者</param>
        /// <param name="e">事件参数</param>
        /// <remarks>
        /// - 检查是否正在拖动且鼠标已捕获
        /// - 获取当前鼠标位置
        /// - 应用鼠标拖动变换
        /// - 如果是图片元素，更新工具栏位置
        /// - 如果是图片元素，更新选择点位置
        /// - 更新拖动起始点
        /// </remarks>
        private void Element_MouseMove(object sender, MouseEventArgs e)
        {
            if (sender is FrameworkElement element && isDragging && element.IsMouseCaptured)
            {
                var currentPoint = e.GetPosition(inkCanvas);

                // 使用鼠标拖动的完整实现机制
                ApplyMouseDragTransform(element, currentPoint, dragStartPoint);

                // 如果是图片元素，更新工具栏位置
                if (IsBitmapLikeCanvasElement(element) && BorderImageSelectionControl?.Visibility == Visibility.Visible)
                {
                    UpdateImageSelectionToolbarPosition(element);
                }

                // 如果是图片元素，更新选择点位置
                if (IsBitmapLikeCanvasElement(element) && ImageSelectionOverlay?.Visibility == Visibility.Visible)
                {
                    UpdateImageResizeHandlesPosition(GetElementActualBounds(element));
                }

                dragStartPoint = currentPoint;
                e.Handled = true;
            }
        }

        /// <summary>
        /// 处理元素鼠标滚轮事件 - 缩放
        /// </summary>
        /// <param name="sender">事件发送者</param>
        /// <param name="e">事件参数</param>
        /// <remarks>
        /// - 应用滚轮缩放变换
        /// - 如果是图片元素，更新工具栏位置
        /// - 如果是图片元素，更新选择点位置
        /// </remarks>
        private void Element_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (TryBlockFrozenPageMutation("缩放图片"))
            {
                e.Handled = true;
                return;
            }
            if (sender is FrameworkElement element)
            {


                // 使用滚轮缩放的核心机制
                ApplyWheelScaleTransform(element, e);

                // 如果是图片元素，更新工具栏位置
                if (IsBitmapLikeCanvasElement(element) && BorderImageSelectionControl?.Visibility == Visibility.Visible)
                {
                    UpdateImageSelectionToolbarPosition(element);
                }

                // 如果是图片元素，更新选择点位置
                if (IsBitmapLikeCanvasElement(element) && ImageSelectionOverlay?.Visibility == Visibility.Visible)
                {
                    UpdateImageResizeHandlesPosition(GetElementActualBounds(element));
                }

                e.Handled = true;
            }
        }

        /// <summary>
        /// 处理元素触摸按下事件
        /// </summary>
        /// <param name="sender">事件发送者</param>
        /// <param name="e">事件参数</param>
        /// <remarks>
        /// - 检查编辑模式是否为选择模式
        /// - 取消之前选中的元素
        /// - 选中当前元素
        /// - 开始拖动
        /// - 捕获触摸
        /// - 设置光标为全尺寸光标
        /// </remarks>
        private void Element_TouchDown(object sender, TouchEventArgs e)
        {
            if (TryBlockFrozenPageMutation("移动图片"))
            {
                e.Handled = true;
                return;
            }
            if (sender is FrameworkElement element)
            {
                if (element is CanvasMediaControl && CanvasMediaControl.IsInteractiveChildTarget(e.OriginalSource as DependencyObject))
                {
                    e.Handled = false;
                    return;
                }
                if (inkCanvas.EditingMode != InkCanvasEditingMode.Select)
                {
                    e.Handled = false;
                    return;
                }

                // 取消之前选中的元素
                if (currentSelectedElement != null && currentSelectedElement != element)
                {
                    // 保存当前编辑模式
                    var previousEditingMode = inkCanvas.EditingMode;
                    UnselectElement(currentSelectedElement);
                    // 恢复编辑模式
                    inkCanvas.EditingMode = previousEditingMode;
                }

                // 选中当前元素
                SelectElement(element);

                // 开始拖动
                isDragging = true;
                dragStartPoint = e.GetTouchPoint(inkCanvas).Position;
                element.CaptureTouch(e.TouchDevice);
                element.Cursor = Cursors.SizeAll;

                e.Handled = true;
            }
        }

        /// <summary>
        /// 处理元素触摸操作事件
        /// </summary>
        /// <param name="sender">事件发送者</param>
        /// <param name="e">事件参数</param>
        /// <remarks>
        /// - 检查是否是双指手势
        /// - 双指手势时，让画布级别的手势处理
        /// - 单指手势时，应用触摸拖动变换
        /// - 如果是图片元素，更新工具栏位置
        /// - 如果是图片元素，更新选择点位置
        /// </remarks>
        private void Element_ManipulationDelta(object sender, ManipulationDeltaEventArgs e)
        {
            if (TryBlockFrozenPageMutation("移动或缩放图片"))
            {
                e.Handled = true;
                return;
            }
            if (sender is FrameworkElement element)
            {
                // 检查是否是双指手势
                if (e.Manipulators.Count() >= 2)
                {
                    // 双指手势时，不处理单个元素的手势，让画布级别的手势处理
                    // 这样可以实现图片与墨迹的同步移动
                    e.Handled = false;
                    return;
                }

                // 单指手势时，使用触摸拖动的完整实现
                ApplyTouchManipulationTransform(element, e);

                // 如果是图片元素，更新工具栏位置
                if (IsBitmapLikeCanvasElement(element) && BorderImageSelectionControl?.Visibility == Visibility.Visible)
                {
                    UpdateImageSelectionToolbarPosition(element);
                }

                // 如果是图片元素，更新选择点位置
                if (IsBitmapLikeCanvasElement(element) && ImageSelectionOverlay?.Visibility == Visibility.Visible)
                {
                    UpdateImageResizeHandlesPosition(GetElementActualBounds(element));
                }

                e.Handled = true;
            }
        }

        /// <summary>
        /// 处理元素触摸操作完成事件
        /// </summary>
        /// <param name="sender">事件发送者</param>
        /// <param name="e">事件参数</param>
        /// <remarks>
        /// - 可以在这里添加操作完成后的处理逻辑
        /// </remarks>
        private void Element_ManipulationCompleted(object sender, ManipulationCompletedEventArgs e)
        {
            // 可以在这里添加操作完成后的处理逻辑
        }

        /// <summary>
        /// 应用平移变换到元素
        /// </summary>
        /// <param name="element">要变换的元素</param>
        /// <param name="deltaX">X轴偏移量</param>
        /// <param name="deltaY">Y轴偏移量</param>
        /// <remarks>
        /// - 获取元素的TransformGroup
        /// - 查找TranslateTransform
        /// - 应用平移变换
        /// </remarks>
        private void ApplyTranslateTransform(FrameworkElement element, double deltaX, double deltaY)
        {
            if (element.RenderTransform is TransformGroup transformGroup)
            {
                var translateTransform = transformGroup.Children.OfType<TranslateTransform>().FirstOrDefault();
                if (translateTransform != null)
                {
                    translateTransform.X += deltaX;
                    translateTransform.Y += deltaY;
                }
            }
        }

        /// <summary>
        /// 应用缩放变换到元素
        /// </summary>
        /// <param name="element">要变换的元素</param>
        /// <param name="scaleFactor">缩放因子</param>
        /// <param name="center">缩放中心</param>
        /// <remarks>
        /// - 获取元素的TransformGroup
        /// - 查找ScaleTransform
        /// - 设置缩放中心
        /// - 应用缩放
        /// - 限制缩放范围（0.1到5.0）
        /// </remarks>
        private void ApplyScaleTransform(FrameworkElement element, double scaleFactor, Point center)
        {
            if (element is CanvasMediaControl mediaControl)
            {
                ResizeCanvasMediaControlByScale(mediaControl, scaleFactor);
                return;
            }

            if (element.RenderTransform is TransformGroup transformGroup)
            {
                var scaleTransform = transformGroup.Children.OfType<ScaleTransform>().FirstOrDefault();
                if (scaleTransform != null)
                {
                    // 设置缩放中心
                    scaleTransform.CenterX = center.X;
                    scaleTransform.CenterY = center.Y;

                    // 应用缩放
                    scaleTransform.ScaleX *= scaleFactor;
                    scaleTransform.ScaleY *= scaleFactor;

                    // 限制缩放范围
                    scaleTransform.ScaleX = Math.Max(0.1, Math.Min(scaleTransform.ScaleX, 5.0));
                    scaleTransform.ScaleY = Math.Max(0.1, Math.Min(scaleTransform.ScaleY, 5.0));
                }
            }
        }

        private void ResizeCanvasMediaControlByScale(CanvasMediaControl mediaControl, double scaleFactor)
        {
            if (mediaControl == null || scaleFactor <= 0) return;
            if (!(mediaControl.RenderTransform is TransformGroup transformGroup)) return;

            var scaleTransform = transformGroup.Children.OfType<ScaleTransform>().FirstOrDefault();
            var translateTransform = transformGroup.Children.OfType<TranslateTransform>().FirstOrDefault();
            var rotateTransform = transformGroup.Children.OfType<RotateTransform>().FirstOrDefault();
            if (translateTransform == null) return;

            if (scaleTransform != null && (Math.Abs(scaleTransform.ScaleX - 1) > 0.001 || Math.Abs(scaleTransform.ScaleY - 1) > 0.001))
            {
                double baseWidth = mediaControl.Width > 0 ? mediaControl.Width : mediaControl.ActualWidth;
                double baseHeight = mediaControl.Height > 0 ? mediaControl.Height : mediaControl.ActualHeight;
                if (baseWidth > 0) mediaControl.Width = baseWidth * scaleTransform.ScaleX;
                if (baseHeight > 0) mediaControl.Height = baseHeight * scaleTransform.ScaleY;
                scaleTransform.ScaleX = 1;
                scaleTransform.ScaleY = 1;
            }

            double currentWidth = mediaControl.Width > 0 ? mediaControl.Width : mediaControl.ActualWidth;
            double currentHeight = mediaControl.Height > 0 ? mediaControl.Height : mediaControl.ActualHeight;
            if (currentWidth <= 0 || currentHeight <= 0) return;

            double angle = rotateTransform?.Angle ?? 0;
            double left = InkCanvas.GetLeft(mediaControl); if (double.IsNaN(left)) left = 0;
            double top = InkCanvas.GetTop(mediaControl); if (double.IsNaN(top)) top = 0;
            double tx = translateTransform.X;
            double ty = translateTransform.Y;

            double newWidth = Math.Max(240, Math.Min(currentWidth * scaleFactor, 2400));
            double newHeight = Math.Max(120, Math.Min(currentHeight * scaleFactor, 1600));

            Point centerBefore = ApplyCanvasTransform(currentWidth / 2, currentHeight / 2,
                                                      currentWidth / 2, currentHeight / 2,
                                                      1, 1, tx, ty, angle, left, top);
            Point centerAfter = ApplyCanvasTransform(newWidth / 2, newHeight / 2,
                                                     newWidth / 2, newHeight / 2,
                                                     1, 1, tx, ty, angle, left, top);

            Vector canvasDrift = centerBefore - centerAfter;
            translateTransform.X += canvasDrift.X;
            translateTransform.Y += canvasDrift.Y;

            mediaControl.Width = newWidth;
            mediaControl.Height = newHeight;

            if (rotateTransform != null)
            {
                rotateTransform.CenterX = translateTransform.X + newWidth / 2;
                rotateTransform.CenterY = translateTransform.Y + newHeight / 2;
            }

            UpdateImageResizeHandlesPosition(default);
            if (BorderImageSelectionControl?.Visibility == Visibility.Visible)
                UpdateImageSelectionToolbarPosition(mediaControl);
        }

        private void ResizeCanvasMediaControlByCorner(CanvasMediaControl mediaControl, Vector canvasDelta,
                                                      ImageResizeCorner corner, bool lockAspect)
        {
            if (mediaControl == null) return;
            if (!(mediaControl.RenderTransform is TransformGroup transformGroup)) return;

            var scaleTransform = transformGroup.Children.OfType<ScaleTransform>().FirstOrDefault();
            var translateTransform = transformGroup.Children.OfType<TranslateTransform>().FirstOrDefault();
            var rotateTransform = transformGroup.Children.OfType<RotateTransform>().FirstOrDefault();
            if (translateTransform == null) return;

            if (scaleTransform != null && (Math.Abs(scaleTransform.ScaleX - 1) > 0.001 || Math.Abs(scaleTransform.ScaleY - 1) > 0.001))
            {
                double baseWidth = mediaControl.Width > 0 ? mediaControl.Width : mediaControl.ActualWidth;
                double baseHeight = mediaControl.Height > 0 ? mediaControl.Height : mediaControl.ActualHeight;
                if (baseWidth > 0) mediaControl.Width = baseWidth * scaleTransform.ScaleX;
                if (baseHeight > 0) mediaControl.Height = baseHeight * scaleTransform.ScaleY;
                scaleTransform.ScaleX = 1;
                scaleTransform.ScaleY = 1;
            }

            double currentWidth = mediaControl.Width > 0 ? mediaControl.Width : mediaControl.ActualWidth;
            double currentHeight = mediaControl.Height > 0 ? mediaControl.Height : mediaControl.ActualHeight;
            if (currentWidth <= 0 || currentHeight <= 0) return;

            double angle = rotateTransform?.Angle ?? 0;
            Vector local = CanvasVectorToLocal(canvasDelta, angle);

            double newWidth = currentWidth;
            double newHeight = currentHeight;
            double pivotFracX = 0;
            double pivotFracY = 0;

            switch (corner)
            {
                case ImageResizeCorner.TopLeft:
                    newWidth = currentWidth - local.X; newHeight = currentHeight - local.Y;
                    pivotFracX = 1; pivotFracY = 1;
                    break;
                case ImageResizeCorner.TopRight:
                    newWidth = currentWidth + local.X; newHeight = currentHeight - local.Y;
                    pivotFracX = 0; pivotFracY = 1;
                    break;
                case ImageResizeCorner.BottomLeft:
                    newWidth = currentWidth - local.X; newHeight = currentHeight + local.Y;
                    pivotFracX = 1; pivotFracY = 0;
                    break;
                case ImageResizeCorner.BottomRight:
                    newWidth = currentWidth + local.X; newHeight = currentHeight + local.Y;
                    pivotFracX = 0; pivotFracY = 0;
                    break;
            }

            if (lockAspect && currentWidth > 0 && currentHeight > 0)
            {
                double uniform = Math.Min(newWidth / currentWidth, newHeight / currentHeight);
                newWidth = currentWidth * uniform;
                newHeight = currentHeight * uniform;
            }

            newWidth = Math.Max(240, Math.Min(newWidth, 2400));
            newHeight = Math.Max(120, Math.Min(newHeight, 1600));

            double left = InkCanvas.GetLeft(mediaControl); if (double.IsNaN(left)) left = 0;
            double top = InkCanvas.GetTop(mediaControl); if (double.IsNaN(top)) top = 0;
            double tx = translateTransform.X;
            double ty = translateTransform.Y;

            Point pivotBefore = ApplyCanvasTransform(pivotFracX * currentWidth, pivotFracY * currentHeight,
                                                     currentWidth / 2, currentHeight / 2,
                                                     1, 1, tx, ty, angle, left, top);
            Point pivotAfter = ApplyCanvasTransform(pivotFracX * newWidth, pivotFracY * newHeight,
                                                    newWidth / 2, newHeight / 2,
                                                    1, 1, tx, ty, angle, left, top);

            Vector canvasDrift = pivotBefore - pivotAfter;
            translateTransform.X += canvasDrift.X;
            translateTransform.Y += canvasDrift.Y;

            mediaControl.Width = newWidth;
            mediaControl.Height = newHeight;

            if (rotateTransform != null)
            {
                rotateTransform.CenterX = translateTransform.X + newWidth / 2;
                rotateTransform.CenterY = translateTransform.Y + newHeight / 2;
            }

            UpdateImageResizeHandlesPosition(default);
            if (BorderImageSelectionControl?.Visibility == Visibility.Visible)
                UpdateImageSelectionToolbarPosition(mediaControl);
        }

        /// <param name="element">要变换的元素</param>
        /// <param name="angle">旋转角度</param>
        /// <remarks>
        /// - 获取元素的TransformGroup
        /// - 查找RotateTransform
        /// - 应用旋转变换
        /// </remarks>
        private void ApplyRotateTransform(FrameworkElement element, double angle)
        {
            if (element.RenderTransform is TransformGroup transformGroup)
            {
                var scaleTransform = transformGroup.Children.OfType<ScaleTransform>().FirstOrDefault();
                var translateTransform = transformGroup.Children.OfType<TranslateTransform>().FirstOrDefault();
                var rotateTransform = transformGroup.Children.OfType<RotateTransform>().FirstOrDefault();
                if (rotateTransform == null) return;

                var (ox, oy, visW, visH) = GetElementVisualBox(element);
                double sX = scaleTransform?.ScaleX ?? 1;
                double sY = scaleTransform?.ScaleY ?? 1;
                double tx = translateTransform?.X ?? 0;
                double ty = translateTransform?.Y ?? 0;

                // Rotate runs last in the group, so its Center is in post-scale/translate space —
                // i.e. the current visual center of the element.
                rotateTransform.CenterX = tx + (ox + visW / 2) * sX;
                rotateTransform.CenterY = ty + (oy + visH / 2) * sY;
                rotateTransform.Angle += angle;
            }
        }

        /// <summary>
        /// 选中元素
        /// </summary>
        /// <param name="element">要选中的元素</param>
        /// <remarks>
        /// - 设置当前选中元素
        /// - 根据元素类型显示不同的选择工具栏
        /// - 如果是图片元素，显示图片选择工具栏和缩放选择点
        /// - 如果不是图片元素，隐藏图片选择工具栏和缩放选择点
        /// - 确保选择框不显示，避免蓝色边框
        /// - 禁用InkCanvas的选择功能，去除控制点
        /// - 保持选择模式，这样用户可以直接点击墨迹来选择
        /// </remarks>
        private void SelectElement(FrameworkElement element)
        {
            currentSelectedElement = element;

            // 根据元素类型显示不同的选择工具栏
            if (IsBitmapLikeCanvasElement(element))
            {
                // 显示图片选择工具栏并设置位置
                if (BorderImageSelectionControl != null)
                {
                    // 计算工具栏位置（内部会同步 PDF 右侧栏位置）
                    UpdateImageSelectionToolbarPosition(element);
                    BorderImageSelectionControl.Visibility = Visibility.Visible;
                }

                // 显示图片缩放选择点
                ShowImageResizeHandles(element);

                // 墨迹选择工具栏通过GridInkCanvasSelectionCover的可见性来控制
                // 不需要直接设置BorderStrokeSelectionControl.Visibility
            }
            else
            {
                // 隐藏图片选择工具栏
                if (BorderImageSelectionControl != null)
                {
                    BorderImageSelectionControl.Visibility = Visibility.Collapsed;
                }

                // 隐藏图片缩放选择点
                HideImageResizeHandles();

                // 墨迹选择工具栏通过GridInkCanvasSelectionCover的可见性来控制
                // 不需要直接设置BorderStrokeSelectionControl.Visibility
            }

            // 确保选择框不显示，避免蓝色边框
            if (GridInkCanvasSelectionCover != null)
            {
                GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
            }

            // 禁用InkCanvas的选择功能，去除控制点
            if (inkCanvas != null)
            {
                // 清除当前选择
                inkCanvas.Select(new StrokeCollection());
                // 保持选择模式，这样用户可以直接点击墨迹来选择
                inkCanvas.EditingMode = InkCanvasEditingMode.Select;
            }

            SyncPdfPageSidebarWithCanvas();
        }

        /// <summary>
        /// 取消选中元素
        /// </summary>
        /// <param name="element">要取消选中的元素</param>
        /// <remarks>
        /// - 隐藏图片选择工具栏
        /// - 隐藏图片缩放选择点
        /// - 确保选择框隐藏
        /// - 确保InkCanvas处于选择模式，这样用户可以直接点击墨迹来选择
        /// </remarks>
        private void UnselectElement(FrameworkElement element)
        {
            // 去除选中效果

            // 隐藏图片选择工具栏
            if (BorderImageSelectionControl != null)
            {
                BorderImageSelectionControl.Visibility = Visibility.Collapsed;
            }

            // 隐藏图片缩放选择点
            HideImageResizeHandles();

            // 墨迹选择工具栏通过GridInkCanvasSelectionCover的可见性来控制
            // 不需要直接设置BorderStrokeSelectionControl.Visibility

            // 确保选择框隐藏
            if (GridInkCanvasSelectionCover != null)
            {
                GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
            }

            // 确保InkCanvas处于选择模式，这样用户可以直接点击墨迹来选择
            if (inkCanvas != null)
            {
                inkCanvas.EditingMode = InkCanvasEditingMode.Select;
            }

            SyncPdfPageSidebarWithCanvas();
        }

        /// <summary>
        /// 应用矩阵变换到元素
        /// </summary>
        /// <param name="element">要变换的元素</param>
        /// <param name="matrix">变换矩阵</param>
        /// <remarks>
        /// - 获取元素的RenderTransform，如果不存在则创建新的TransformGroup
        /// - 创建MatrixTransform
        /// - 将MatrixTransform添加到TransformGroup
        /// </remarks>
        private void ApplyElementMatrixTransform(FrameworkElement element, Matrix matrix)
        {
            if (element.RenderTransform is TransformGroup transformGroup)
            {
                // 创建MatrixTransform
                var matrixTransform = new MatrixTransform(matrix);

                // 将MatrixTransform添加到TransformGroup
                transformGroup.Children.Add(matrixTransform);
            }
        }

        /// <summary>
        /// 处理滚轮缩放的核心机制
        /// </summary>
        /// <param name="element">要缩放的元素</param>
        /// <param name="e">鼠标滚轮事件参数</param>
        /// <remarks>
        /// - 根据滚轮方向确定缩放比例（向上1.1倍，向下0.9倍）
        /// - 计算选中元素的中心点作为缩放中心
        /// - 创建 Matrix 对象并应用 ScaleAt 变换
        /// - 对选中的图片元素应用矩阵变换
        /// - 对选中的笔画应用 Transform 方法
        /// - 包含异常处理
        /// </remarks>
        private void ApplyWheelScaleTransform(FrameworkElement element, MouseWheelEventArgs e)
        {
            try
            {
                // 根据滚轮方向确定缩放比例（向上1.1倍，向下0.9倍）
                double scaleFactor = e.Delta > 0 ? 1.1 : 0.9;

                if (element is CanvasMediaControl mediaControl)
                {
                    ResizeCanvasMediaControlByScale(mediaControl, scaleFactor);
                    return;
                }

                // 计算选中元素的中心点作为缩放中心
                var elementCenter = new Point(element.ActualWidth / 2, element.ActualHeight / 2);

                // 创建 Matrix 对象并应用 ScaleAt 变换
                var matrix = new Matrix();
                matrix.ScaleAt(scaleFactor, scaleFactor, elementCenter.X, elementCenter.Y);

                // 对选中的图片元素调用 ApplyElementMatrixTransform
                ApplyElementMatrixTransform(element, matrix);

                // 对选中的笔画应用 Transform 方法（如果有选中的笔画）
                var selectedStrokes = inkCanvas.GetSelectedStrokes();
                foreach (var stroke in selectedStrokes)
                {
                    stroke.Transform(matrix, false);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"滚轮缩放失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>
        /// 矩阵变换的完整实现
        /// </summary>
        /// <param name="element">要变换的元素</param>
        /// <param name="matrix">变换矩阵</param>
        /// <param name="saveHistory">是否保存历史记录</param>
        /// <remarks>
        /// - 获取元素的 RenderTransform，如果不存在则创建新的 TransformGroup
        /// - 保存初始变换状态用于历史记录
        /// - 创建新的 TransformGroup 并添加 MatrixTransform
        /// - 将新的变换组添加到现有的变换组中
        /// - 如果启用了历史记录，提交变换历史
        /// - 包含异常处理
        /// </remarks>
        private void ApplyMatrixTransformToElement(FrameworkElement element, Matrix matrix, bool saveHistory = true)
        {
            try
            {
                // 获取元素的 RenderTransform，如果不存在则创建新的 TransformGroup
                TransformGroup transformGroup = element.RenderTransform as TransformGroup;
                if (transformGroup == null)
                {
                    transformGroup = new TransformGroup();
                    element.RenderTransform = transformGroup;
                }

                // 保存初始变换状态用于历史记录
                var initialTransform = transformGroup.Clone();

                // 创建新的 TransformGroup 并添加 MatrixTransform
                var newTransformGroup = new TransformGroup();
                newTransformGroup.Children.Add(new MatrixTransform(matrix));

                // 将新的变换组添加到现有的变换组中
                transformGroup.Children.Add(newTransformGroup);

                // 如果启用了历史记录，提交变换历史
                if (saveHistory)
                {
                    CommitTransformHistory(element, initialTransform, transformGroup);
                }


            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"矩阵变换失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>
        /// 鼠标拖动的完整实现机制
        /// </summary>
        /// <param name="element">要拖动的元素</param>
        /// <param name="currentPoint">当前鼠标位置</param>
        /// <param name="startPoint">起始鼠标位置</param>
        /// <remarks>
        /// - 计算鼠标移动的位移向量
        /// - 创建 Matrix 对象并应用 Translate 变换
        /// - 对选中的图片元素应用矩阵变换
        /// - 对选中的笔画应用变换
        /// - 更新选择框的位置（如果有选择框）
        /// - 包含异常处理
        /// </remarks>
        private void ApplyMouseDragTransform(FrameworkElement element, Point currentPoint, Point startPoint)
        {
            try
            {
                // 计算鼠标移动的位移向量
                var delta = currentPoint - startPoint;

                // 创建 Matrix 对象并应用 Translate 变换
                var matrix = new Matrix();
                matrix.Translate(delta.X, delta.Y);

                // 对选中的图片元素应用矩阵变换
                ApplyMatrixTransformToElement(element, matrix, false);

                // 对选中的笔画应用变换
                var selectedStrokes = inkCanvas.GetSelectedStrokes();
                foreach (var stroke in selectedStrokes)
                {
                    stroke.Transform(matrix, false);
                }

                // 更新选择框的位置（如果有选择框）
                UpdateSelectionBorderPosition(delta);


            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"鼠标拖动失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>
        /// 更新选择框位置
        /// </summary>
        /// <param name="delta">位移向量</param>
        /// <remarks>
        /// - 更新选择框位置的逻辑
        /// - 更新 BorderStrokeSelectionControl 的位置
        /// - 包含异常处理
        /// </remarks>
        private void UpdateSelectionBorderPosition(Vector delta)
        {
            try
            {
                // 这里可以添加更新选择框位置的逻辑
                // 例如更新 BorderStrokeSelectionControl 的位置
                if (BorderStrokeSelectionControl != null)
                {
                    var currentMargin = BorderStrokeSelectionControl.Margin;
                    BorderStrokeSelectionControl.Margin = new Thickness(
                        currentMargin.Left + delta.X,
                        currentMargin.Top + delta.Y,
                        currentMargin.Right,
                        currentMargin.Bottom
                    );
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"更新选择框位置失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>
        /// 提交变换历史
        /// </summary>
        /// <param name="element">变换的元素</param>
        /// <param name="initialTransform">初始变换</param>
        /// <param name="finalTransform">最终变换</param>
        /// <remarks>
        /// - 提交变换历史到时间机器的逻辑
        /// - 记录变换前后的状态
        /// - 包含异常处理
        /// </remarks>
        private void CommitTransformHistory(FrameworkElement element, TransformGroup initialTransform, TransformGroup finalTransform)
        {
            try
            {
                // 这里可以添加提交变换历史到时间机器的逻辑
                // 例如记录变换前后的状态
                LogHelper.WriteLogToFile($"变换历史已记录: 元素={element.Name}");
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"提交变换历史失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>
        /// 触摸拖动的完整实现
        /// </summary>
        /// <param name="element">要操作的元素</param>
        /// <param name="e">操作事件参数</param>
        /// <remarks>
        /// - 支持单指拖动和多指手势
        /// - 可以同时进行平移、旋转和缩放
        /// - 通过 ManipulationDelta 获取手势变化信息
        /// - 应用平移
        /// - 支持两指缩放和旋转操作
        /// - 应用变换到元素
        /// - 应用变换到选中的笔画
        /// - 包含异常处理
        /// </remarks>
        private void ApplyTouchManipulationTransform(FrameworkElement element, ManipulationDeltaEventArgs e)
        {
            try
            {
                var md = e.DeltaManipulation;
                var matrix = new Matrix();

                // 支持单指拖动和多指手势
                // 可以同时进行平移、旋转和缩放

                // 通过 ManipulationDelta 获取手势变化信息
                var translation = md.Translation;
                var rotation = md.Rotation;
                var scale = md.Scale;

                // 应用平移
                if (translation.X != 0 || translation.Y != 0)
                {
                    matrix.Translate(translation.X, translation.Y);
                }

                // 支持两指缩放和旋转操作
                if (e.Manipulators.Count() >= 2)
                {
                    var center = e.ManipulationOrigin;

                    // 应用缩放
                    if (scale.X != 1.0 || scale.Y != 1.0)
                    {
                        matrix.ScaleAt(scale.X, scale.Y, center.X, center.Y);
                    }

                    // 应用旋转
                    if (rotation != 0)
                    {
                        matrix.RotateAt(rotation, center.X, center.Y);
                    }
                }

                // 应用变换到元素
                ApplyMatrixTransformToElement(element, matrix, false);

                // 应用变换到选中的笔画
                var selectedStrokes = inkCanvas.GetSelectedStrokes();
                foreach (var stroke in selectedStrokes)
                {
                    stroke.Transform(matrix, false);
                }


            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"触摸操作失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>
        /// 创建并压缩图片
        /// </summary>
        /// <param name="filePath">图片文件路径</param>
        /// <returns>创建的Image对象</returns>
        /// <remarks>
        /// - 创建文件依赖目录
        /// - 复制文件到依赖目录
        /// - 创建BitmapImage
        /// - 如果图片尺寸大于1920x1080且设置了压缩图片，则压缩图片
        /// - 否则使用原始尺寸
        /// - 返回创建的Image对象
        /// </remarks>
        /// <summary>与图片选择工具栏、缩放控制点联动的画布位图类元素（普通图片、多页 PDF 嵌入或媒体控件）。</summary>
        private static bool IsBitmapLikeCanvasElement(FrameworkElement fe)
        {
            return fe is Image || fe is PdfEmbeddedView || fe is CanvasMediaControl;
        }

        private static bool IsCanvasMediaElement(FrameworkElement fe)
        {
            return fe is CanvasMediaControl || fe is MediaElement;
        }

        private static bool IsSupportedMediaExtension(string extension)
        {
            return string.Equals(extension, ".mp4", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".mkv", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".mkw", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".wmv", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".webm", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".flv", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".mov", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".avi", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".mp3", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".m4a", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".aac", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".flac", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".wav", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryGetMediaSourcePath(FrameworkElement element, out string sourcePath)
        {
            sourcePath = null;
            if (element is CanvasMediaControl mediaControl && !string.IsNullOrWhiteSpace(mediaControl.SourcePath))
            {
                sourcePath = mediaControl.SourcePath;
                return true;
            }

            if (element is MediaElement mediaElement && mediaElement.Source != null)
            {
                sourcePath = mediaElement.Source.IsFile ? mediaElement.Source.LocalPath : mediaElement.Source.OriginalString;
                return !string.IsNullOrWhiteSpace(sourcePath);
            }

            return false;
        }

        private void AttachMediaFailureNotification(MediaElement mediaElement)
        {
            mediaElement.MediaFailed += (_, args) =>
            {
                string message = args.ErrorException?.Message ?? "未知错误";
                LogHelper.WriteLogToFile($"媒体加载失败: {message}", LogHelper.LogType.Error);
                ShowNotification("媒体加载失败，可能是不支持的格式或缺少系统解码器。");
            };
        }

        private void AttachMediaFailureNotification(CanvasMediaControl mediaControl)
        {
            if (mediaControl?.MediaPlayer == null) return;
            AttachMediaFailureNotification(mediaControl.MediaPlayer);
        }

        private void PauseAllCanvasMediaPlayback()
        {
            if (inkCanvas == null) return;

            foreach (var mediaControl in inkCanvas.Children.OfType<CanvasMediaControl>())
            {
                mediaControl.PausePlayback();
            }
        }

        private async Task<FrameworkElement> CreateAndCompressImageAsync(string filePath)
        {
            string fileExtension = Path.GetExtension(filePath);
            if (string.Equals(fileExtension, ".pdf", StringComparison.OrdinalIgnoreCase))
                return await CreateAndCompressImageFromPdfAsync(filePath);

            string savePath = Path.Combine(Settings.Automation.AutoSavedStrokesLocation, "File Dependency");
            if (!Directory.Exists(savePath))
            {
                Directory.CreateDirectory(savePath);
            }

            string timestamp = "img_" + DateTime.Now.ToString("yyyyMMdd_HH_mm_ss_fff");
            // 归一成绝对路径再往下走。savePath 来自设置，可能是相对路径
            // （班测日志里就是 "File Dependency\img_....jpg" 没有盘符）。
            // 不归一的话，「复制到哪」和「从哪读」会按各自的相对基准解析，
            // 一旦工作目录不同就指向两个地方。
            string newFilePath = Path.GetFullPath(Path.Combine(savePath, timestamp + fileExtension));

            await Task.Run(() => File.Copy(filePath, newFilePath, true));

            return await Dispatcher.InvokeAsync(() =>
            {
                // LTSC（2026-12-01 班测崩溃）：
                //   System.UriFormatException: Invalid URI: The format of the URI could not be determined.
                //   栈: CreateAndCompressImageAsync → new Uri(...)
                //
                // 原因是 new Uri(string) 的两个坑叠在一起：
                //
                //   1. 不传 UriKind 时它按「相对或绝对」猜。文件名里带空格、
                //      中文、或者路径本身合法但被当成相对 URI 解析时，都会走到
                //      「格式无法确定」这条异常上。班机上用户目录是
                //      C:\Users\248班\Downloads\ICC-CE-Lite-0.1f-daily\...
                //      —— 里面有中文，正好踩中。
                //
                //   2. 扩展名不受 BitmapImage 支持时，就算 Uri 造出来了，
                //      后面 EndInit 也会抛。而这里 Copy 已经成功，崩在加载这一步，
                //      等于文件复制了一份、界面什么都没插进去。
                //
                // ── 第二次修（2026-12-01 18:30 班测，仍然失败）──
                //
                // 上一版改成 UriKind.Absolute 是错的方向。班测日志：
                //   无法加载 File Dependency\img_20261201_18_30_39_915.jpg
                // 路径是**相对的**（没有盘符），Absolute 对相对路径抛的正是同一个异常。
                //
                // 根子在于：这里根本不该用 Uri 去加载本地文件。
                // 只要路径是从设置里拼出来的，就可能是相对路径、可能带目录遍历、
                // 可能在不同工作目录下解析成不同地方 —— 而 Uri 对此非常挑剔。
                //
                // 改成直接开文件流读字节：
                //   · 相对路径也没问题，FileStream 按当前工作目录解析，与 File.Copy 一致
                //   · 不受 URI 转义规则影响（空格、中文、括号、# % 都不会再炸）
                //   · 文件被占用时能明确告诉用户，而不是抛一个「格式无法确定」
                BitmapImage bitmapImage;
                try
                {
                    // 先归一成绝对路径：和 Copy 那一步用的是同一个相对基准，
                    // 这样「复制到哪」和「从哪读」一定指向同一个文件。
                    string fullPath = Path.GetFullPath(newFilePath);

                    using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        bitmapImage = new BitmapImage();
                        bitmapImage.BeginInit();
                        bitmapImage.StreamSource = fs;
                        bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
                        bitmapImage.EndInit();
                    }
                    // 流已经读完（OnLoad），可以释放；位图不依赖它了。
                    bitmapImage.Freeze();
                }
                catch (Exception ex)
                {
                    // 走到这里说明这个文件 WPF 读不了（不支持的扩展名 / 文件损坏 /
                    // 磁盘上那份刚写完还没刷完）。记下路径和异常类型，然后告诉用户。
                    LogHelper.WriteLogToFile(
                        $"插入图片失败：无法加载 {newFilePath}（扩展名 {fileExtension}）: " +
                        $"{ex.GetType().Name}: {ex.Message}",
                        LogHelper.LogType.Error);

                    // 把刚复制出来的那份删掉：用户没插进去，留着只是垃圾。
                    try { File.Delete(newFilePath); } catch { }

                    // 注意不要复用 Main_PDF_InsertFailed —— 那是 PDF 的文案，
                    // 导入图片失败却提示「插入 PDF 失败」，班测直接报上来了（2026-12-01）。
                    ShowNotification("插入图片失败：" + ex.Message);
                    return null;
                }

                int width = bitmapImage.PixelWidth;
                int height = bitmapImage.PixelHeight;

                Image image = new Image();
                // 设置拉伸模式为Fill，支持任意比例缩放
                image.Stretch = Stretch.Fill;

                if (isLoaded && Settings.Canvas.IsCompressPicturesUploaded && (width > 1920 || height > 1080))
                {
                    double scaleX = 1920.0 / width;
                    double scaleY = 1080.0 / height;
                    double scale = Math.Min(scaleX, scaleY);

                    TransformedBitmap transformedBitmap = new TransformedBitmap(bitmapImage, new ScaleTransform(scale, scale));

                    image.Source = transformedBitmap;
                    image.Width = transformedBitmap.PixelWidth;
                    image.Height = transformedBitmap.PixelHeight;
                }
                else
                {
                    image.Source = bitmapImage;
                    image.Width = width;
                    image.Height = height;
                }

                return image;
            });
        }

        /// <summary>
        /// 插入完整 PDF：嵌入控件内可翻页，右下角显示页码（类似希沃白板交互）。
        /// </summary>
        private async Task<PdfEmbeddedView> CreateAndCompressImageFromPdfAsync(string filePath)
        {
            try
            {
                string savePath = Path.Combine(Settings.Automation.AutoSavedStrokesLocation, "File Dependency");
                if (!Directory.Exists(savePath))
                    Directory.CreateDirectory(savePath);

                string timestamp = "img_" + DateTime.Now.ToString("yyyyMMdd_HH_mm_ss_fff");
                string newFilePath = Path.Combine(savePath, timestamp + ".pdf");
                await Task.Run(() => File.Copy(filePath, newFilePath, true));

                uint pageCount = await PdfWinRtHelper.GetPageCountAsync(newFilePath);
                if (pageCount == 0)
                {
                    ShowNotification("无法打开 PDF（可能已加密、损坏或不支持）。");
                    return null;
                }

                bool compress = isLoaded && Settings.Canvas.IsCompressPicturesUploaded;
                var view = new PdfEmbeddedView();
                await view.InitializeAsync(newFilePath, pageCount, compress);
                WirePdfStrokePersistence(view);
                view.Tag = filePath;
                return view;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"插入 PDF 失败: {ex.Message}", LogHelper.LogType.Error);
                ShowNotification(string.Format(Properties.MainWindowStrings.Main_PDF_InsertFailed, ex.Message));
                return null;
            }
        }

        /// <summary>从保存的 <see cref="CanvasElementInfo"/> 恢复 PDF（与打开墨迹时的图片恢复流程一致，不单独写入时间轴）。</summary>
        private async Task RestorePdfFromElementInfoAsync(CanvasElementInfo info)
        {
            if (info == null || inkCanvas == null) return;
            if (!string.Equals(info.Type, "Pdf", StringComparison.OrdinalIgnoreCase)) return;
            if (string.IsNullOrEmpty(info.SourcePath) || !File.Exists(info.SourcePath)) return;

            try
            {
                uint pageCount = await PdfWinRtHelper.GetPageCountAsync(info.SourcePath);
                if (pageCount == 0) return;

                bool compress = isLoaded && Settings.Canvas.IsCompressPicturesUploaded;
                uint initial = 0;
                if (info.PdfCurrentPage.HasValue)
                    initial = (uint)Math.Max(0, Math.Min(info.PdfCurrentPage.Value, (int)pageCount - 1));

                var view = new PdfEmbeddedView
                {
                    Name = "pdf_" + DateTime.Now.ToString("yyyyMMdd_HH_mm_ss_fff")
                };
                await view.InitializeAsync(info.SourcePath, pageCount, compress, initial);
                WirePdfStrokePersistence(view);

                if (info.Width > 0) view.Width = info.Width;
                if (info.Height > 0) view.Height = info.Height;

                InkCanvas.SetLeft(view, info.Left);
                InkCanvas.SetTop(view, info.Top);

                InitializeElementTransform(view);
                BindElementEvents(view);
                inkCanvas.Children.Add(view);
                _pdfSidebarNextPositionUseHostTransform = true;
                SyncPdfPageSidebarWithCanvas();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"从 .elements.json 恢复 PDF 失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>为 PdfEmbeddedView 注入墨迹持久化回调，使墨迹跟随 PDF 翻页。</summary>
        private void WirePdfStrokePersistence(PdfEmbeddedView view)
        {
            if (view == null) return;

            view.EnableStrokesPersistence = true;
            view.CaptureStrokes = () =>
            {
                if (inkCanvas?.Strokes == null || inkCanvas.Strokes.Count == 0)
                    return null;
                var ms = new MemoryStream();
                inkCanvas.Strokes.Save(ms);
                ms.Position = 0;
                byte[] data = ms.ToArray();
                ms.Dispose();
                return data;
            };
            view.ApplyStrokes = (data) =>
            {
                if (data == null || data.Length <= 8) return;
                try
                {
                    var sc = new StrokeCollection(new MemoryStream(data));
                    if (sc.Count > 0)
                        inkCanvas.Strokes.Add(sc);
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"恢复 PDF 页墨迹失败: {ex.Message}", LogHelper.LogType.Warning);
                }
            };
            view.ClearAllStrokes = () =>
            {
                ClearStrokes(true);
                timeMachine.ClearStrokeHistory();
            };
        }

        #endregion

        /// <summary>
        /// 居中并缩放元素
        /// </summary>
        /// <param name="element">要居中缩放的元素</param>
        /// <remarks>
        /// - 确保元素已加载且有有效尺寸
        /// - 如果元素尺寸无效，等待加载完成后再处理
        /// - 获取画布的实际尺寸
        /// - 如果画布尺寸为0，使用窗口尺寸作为备选
        /// - 如果仍然为0，使用屏幕尺寸
        /// - 计算最大允许尺寸（画布的70%）
        /// - 获取元素的当前尺寸
        /// - 计算缩放比例
        /// - 如果元素本身比最大尺寸小，不进行缩放
        /// - 计算新的尺寸
        /// - 设置元素尺寸
        /// - 计算居中位置
        /// - 确保位置不为负数
        /// - 设置位置
        /// - 保持TransformGroup，不清除RenderTransform
        /// - 只有在没有TransformGroup时才创建
        /// - 包含异常处理
        /// </remarks>
        private void CenterAndScaleElement(FrameworkElement element)
        {
            try
            {
                // 确保元素已加载且有有效尺寸
                if (element == null || element.ActualWidth <= 0 || element.ActualHeight <= 0)
                {
                    // 如果元素尺寸无效，等待加载完成后再处理
                    element.Loaded += (sender, e) =>
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            CenterAndScaleElement(element);
                        }), DispatcherPriority.Loaded);
                    };
                    return;
                }

                // 获取画布的实际尺寸
                double canvasWidth = inkCanvas.ActualWidth;
                double canvasHeight = inkCanvas.ActualHeight;

                // 如果画布尺寸为0，使用窗口尺寸作为备选
                if (canvasWidth <= 0 || canvasHeight <= 0)
                {
                    canvasWidth = ActualWidth;
                    canvasHeight = ActualHeight;
                }

                // 如果仍然为0，使用屏幕尺寸
                if (canvasWidth <= 0 || canvasHeight <= 0)
                {
                    canvasWidth = SystemParameters.PrimaryScreenWidth;
                    canvasHeight = SystemParameters.PrimaryScreenHeight;
                }

                // 计算最大允许尺寸（画布的70%）
                double maxWidth = canvasWidth * 0.7;
                double maxHeight = canvasHeight * 0.7;

                // 获取元素的当前尺寸
                double elementWidth = element.ActualWidth;
                double elementHeight = element.ActualHeight;

                // 计算缩放比例
                double scaleX = maxWidth / elementWidth;
                double scaleY = maxHeight / elementHeight;
                double scale = Math.Min(scaleX, scaleY);

                // 如果元素本身比最大尺寸小，不进行缩放
                if (scale > 1.0)
                {
                    scale = 1.0;
                }

                // 计算新的尺寸
                double newWidth = elementWidth * scale;
                double newHeight = elementHeight * scale;

                // 设置元素尺寸
                element.Width = newWidth;
                element.Height = newHeight;

                // 计算居中位置
                double centerX = (canvasWidth - newWidth) / 2;
                double centerY = (canvasHeight - newHeight) / 2;

                // 确保位置不为负数
                centerX = Math.Max(0, centerX);
                centerY = Math.Max(0, centerY);

                // 设置位置
                InkCanvas.SetLeft(element, centerX);
                InkCanvas.SetTop(element, centerY);

                // 保持TransformGroup，不清除RenderTransform
                // 这样可以保持滚轮缩放和拖动功能
                if (element.RenderTransform == null || element.RenderTransform == Transform.Identity)
                {
                    // 只有在没有TransformGroup时才创建
                    InitializeElementTransform(element);
                }

                LogHelper.WriteLogToFile($"元素居中完成: 位置({centerX}, {centerY}), 尺寸({newWidth}x{newHeight})");
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"元素居中失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>
        /// 初始化InkCanvas选择设置
        /// </summary>
        /// <remarks>
        /// - 清除当前选择，避免显示控制点
        /// - 设置编辑模式为非选择模式
        /// </remarks>
        private void InitializeInkCanvasSelectionSettings()
        {
            if (inkCanvas != null)
            {
                // 清除当前选择，避免显示控制点
                inkCanvas.Select(new StrokeCollection());
                // 设置编辑模式为非选择模式
                inkCanvas.EditingMode = InkCanvasEditingMode.None;
            }
        }

        /// <summary>
        /// 更新图片选择工具栏位置
        /// </summary>
        /// <param name="element">图片元素</param>
        /// <remarks>
        /// - 获取元素的实际边界（考虑变换）
        /// - 计算工具栏位置（显示在图片下方）
        /// - 确保工具栏不超出画布边界
        /// - 设置工具栏位置
        /// - 包含异常处理
        /// </remarks>
        private void UpdateImageSelectionToolbarPosition(FrameworkElement element)
        {
            try
            {
                if (BorderImageSelectionControl == null || element == null) return;

                // 获取元素的实际边界（考虑变换）
                Rect elementBounds = GetElementActualBounds(element);

                // 计算工具栏位置（显示在图片下方）
                double toolbarLeft = elementBounds.Left + (elementBounds.Width / 2) - (BorderImageSelectionControl.ActualWidth / 2);
                double toolbarTop = elementBounds.Bottom + 10; // 图片下方10像素

                // 确保工具栏不超出画布边界
                double maxLeft = inkCanvas.ActualWidth - BorderImageSelectionControl.ActualWidth;
                double maxTop = inkCanvas.ActualHeight - BorderImageSelectionControl.ActualHeight;

                toolbarLeft = Math.Max(0, Math.Min(toolbarLeft, maxLeft));
                toolbarTop = Math.Max(0, Math.Min(toolbarTop, maxTop));

                // 设置工具栏位置
                BorderImageSelectionControl.Margin = new Thickness(toolbarLeft, toolbarTop, 0, 0);

                var pdfTarget = GetPdfSidebarTargetElement();
                if (pdfTarget != null && BorderPdfPageSidebar != null && BorderPdfPageSidebar.Visibility == Visibility.Visible)
                    UpdatePdfPageSidebarPosition(pdfTarget);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"更新图片选择工具栏位置失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        private const double PdfPageSidebarGap = 10;

        /// <summary>
        /// 侧栏绑定的 PDF：若当前选中的是 PDF 则用该项；否则用画布上最后一个 PdfEmbeddedView。
        /// </summary>
        private PdfEmbeddedView GetPdfSidebarTargetElement()
        {
            if (inkCanvas == null) return null;
            var pdfs = inkCanvas.Children.OfType<PdfEmbeddedView>().ToList();
            if (pdfs.Count == 0) return null;
            if (currentSelectedElement is PdfEmbeddedView sel && pdfs.Contains(sel))
                return sel;
            return pdfs[pdfs.Count - 1];
        }

        private void AttachPdfPageSidebarEvents(PdfEmbeddedView pdf)
        {
            if (pdf == null || _pdfPageSidebarEventSource == pdf) return;
            DetachPdfPageSidebarEvents();
            _pdfPageSidebarEventSource = pdf;
            _pdfPageSidebarEventSource.PageNavigationStateChanged += SelectedPdf_PageNavigationStateChanged;
            _pdfPageSidebarEventSource.LayoutUpdated += OnPdfSidebarTargetLayoutUpdated;
        }

        private void DetachPdfPageSidebarEvents()
        {
            if (_pdfPageSidebarEventSource != null)
            {
                _pdfPageSidebarEventSource.PageNavigationStateChanged -= SelectedPdf_PageNavigationStateChanged;
                _pdfPageSidebarEventSource.LayoutUpdated -= OnPdfSidebarTargetLayoutUpdated;
                _pdfPageSidebarEventSource = null;
            }
        }

        private void OnPdfSidebarTargetLayoutUpdated(object sender, EventArgs e)
        {
            if (BorderPdfPageSidebar?.Visibility != Visibility.Visible || inkCanvas == null) return;
            if (!(sender is PdfEmbeddedView p) || !ReferenceEquals(_pdfPageSidebarEventSource, p)) return;
            if (!inkCanvas.Children.Contains(p))
                SyncPdfPageSidebarWithCanvas();
            else
                RequestPdfSidebarPositionRefresh();
        }

        /// <summary>在下一帧合并更新侧栏位置（初始布局、翻页改尺寸后 ActualWidth 仍为 0 时尤其需要）。</summary>
        private void RequestPdfSidebarPositionRefresh()
        {
            if (_pdfSidebarPositionRefreshPending) return;
            _pdfSidebarPositionRefreshPending = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _pdfSidebarPositionRefreshPending = false;
                try
                {
                    var t = GetPdfSidebarTargetElement();
                    if (t == null || BorderPdfPageSidebar?.Visibility != Visibility.Visible)
                    {
                        SyncPdfPageSidebarWithCanvas();
                        return;
                    }

                    if (!inkCanvas.Children.Contains(t))
                    {
                        SyncPdfPageSidebarWithCanvas();
                        return;
                    }

                    t.UpdateLayout();
                    inkCanvas.UpdateLayout();
                    UpdatePdfPageSidebarPosition(t);
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"PDF 侧栏延迟定位失败: {ex.Message}", LogHelper.LogType.Warning);
                }
            }), DispatcherPriority.Render);
        }

        /// <summary>
        /// 画布上存在 PDF 时始终显示右侧页码栏并跟随目标 PDF；无任何 PDF 时隐藏。
        /// </summary>
        private void SyncPdfPageSidebarWithCanvas()
        {
            if (BorderPdfPageSidebar == null || inkCanvas == null) return;

            // 屏幕模式（已退出白板/黑板）下不显示侧栏，避免画布仍含 PDF 时栏残留在桌面上
            if (currentMode == 0)
            {
                DetachPdfPageSidebarEvents();
                BorderPdfPageSidebar.Visibility = Visibility.Collapsed;
                ResetPdfSidebarToIdle();
                return;
            }

            var pdf = GetPdfSidebarTargetElement();
            if (pdf == null)
            {
                DetachPdfPageSidebarEvents();
                BorderPdfPageSidebar.Visibility = Visibility.Collapsed;
                ResetPdfSidebarToIdle();
                return;
            }

            AttachPdfPageSidebarEvents(pdf);
            BorderPdfPageSidebar.Visibility = Visibility.Visible;
            UpdatePdfSidebarFromPdf(pdf);
            pdf.UpdateLayout();
            inkCanvas.UpdateLayout();
            UpdatePdfPageSidebarPosition(pdf);
            RequestPdfSidebarPositionRefresh();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var t = GetPdfSidebarTargetElement();
                if (t != null && BorderPdfPageSidebar?.Visibility == Visibility.Visible && inkCanvas.Children.Contains(t))
                    UpdatePdfPageSidebarPosition(t);
            }), DispatcherPriority.ContextIdle);
        }

        /// <summary>
        /// 将 PDF 专用页码栏贴在当前 PDF 右侧。常态与早期实现一致：画布坐标 + <c>Measure(Width, ∞)</c>；仅在 <see cref="_pdfSidebarNextPositionUseHostTransform"/> 为 true 时用宿主 Visual 变换对齐首帧。
        /// </summary>
        private void UpdatePdfPageSidebarPosition(FrameworkElement element)
        {
            try
            {
                if (BorderPdfPageSidebar == null || inkCanvas == null || !(element is PdfEmbeddedView pdfEl))
                    return;

                if (!inkCanvas.Children.Contains(pdfEl))
                {
                    SyncPdfPageSidebarWithCanvas();
                    return;
                }

                bool wantHostOnce = _pdfSidebarNextPositionUseHostTransform;

                // 插入首帧：先布局再取界，便于 Transform 与墨迹一致；常态与最初 PDF 侧栏实现一致，不在此强制 UpdateLayout。
                if (wantHostOnce)
                    pdfEl.UpdateLayout();

                Rect b = GetElementActualBounds(pdfEl);
                if (b.Width <= 0 || b.Height <= 0 || double.IsNaN(b.Width) || double.IsNaN(b.Height))
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        var t = GetPdfSidebarTargetElement();
                        if (t is PdfEmbeddedView pe && inkCanvas.Children.Contains(pe) && BorderPdfPageSidebar?.Visibility == Visibility.Visible)
                            UpdatePdfPageSidebarPosition(pe);
                    }), DispatcherPriority.Loaded);
                    return;
                }

                Visual sidebarHost = VisualTreeHelper.GetParent(BorderPdfPageSidebar) as Visual;
                double left = 0, top = 0, maxLeft = 0, maxTop = 0;
                bool hostOk = false;

                if (wantHostOnce && sidebarHost != null)
                {
                    BorderPdfPageSidebar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    double sidebarW = BorderPdfPageSidebar.DesiredSize.Width;
                    double sidebarH = BorderPdfPageSidebar.DesiredSize.Height;
                    if (sidebarW <= 0)
                        sidebarW = BorderPdfPageSidebar.Width;
                    if (sidebarH <= 0)
                        sidebarH = BorderPdfPageSidebar.ActualHeight;
                    if (sidebarH <= 0)
                        sidebarH = 220;

                    try
                    {
                        GeneralTransform inkToHost = inkCanvas.TransformToVisual(sidebarHost);
                        Point tl = inkToHost.Transform(new Point(b.Left, b.Top));
                        Point br = inkToHost.Transform(new Point(b.Right, b.Bottom));
                        double rightX = Math.Max(tl.X, br.X);
                        double midY = (tl.Y + br.Y) * 0.5;
                        left = rightX + PdfPageSidebarGap;
                        top = midY - sidebarH * 0.5;

                        var feHost = sidebarHost as FrameworkElement;
                        double hostW = feHost != null && feHost.ActualWidth > 0 ? feHost.ActualWidth : inkCanvas.ActualWidth;
                        double hostH = feHost != null && feHost.ActualHeight > 0 ? feHost.ActualHeight : inkCanvas.ActualHeight;
                        maxLeft = Math.Max(0, hostW - sidebarW);
                        maxTop = Math.Max(0, hostH - sidebarH);

                        if (left > maxLeft)
                        {
                            double leftEdge = Math.Min(tl.X, br.X);
                            double leftAlt = leftEdge - PdfPageSidebarGap - sidebarW;
                            if (leftAlt >= 0)
                                left = leftAlt;
                        }

                        hostOk = true;
                    }
                    catch
                    {
                        hostOk = false;
                    }
                }

                if (!hostOk)
                {
                    // 与 ea74592「PDF 侧栏」初版一致：固定宽度测量竖向所需高度，再按墨迹边界与 inkCanvas 尺寸夹紧。
                    BorderPdfPageSidebar.Measure(new Size(BorderPdfPageSidebar.Width, double.PositiveInfinity));
                    double sidebarW = BorderPdfPageSidebar.DesiredSize.Width;
                    double sidebarH = BorderPdfPageSidebar.DesiredSize.Height;
                    if (sidebarW <= 0)
                        sidebarW = BorderPdfPageSidebar.Width;
                    if (sidebarH <= 0)
                        sidebarH = BorderPdfPageSidebar.ActualHeight;
                    if (sidebarH <= 0)
                        sidebarH = 220;

                    left = b.Right + PdfPageSidebarGap;
                    top = b.Top + (b.Height * 0.5) - (sidebarH * 0.5);
                    maxLeft = Math.Max(0, inkCanvas.ActualWidth - sidebarW);
                    maxTop = Math.Max(0, inkCanvas.ActualHeight - sidebarH);
                    if (left > maxLeft)
                    {
                        double leftAlt = b.Left - PdfPageSidebarGap - sidebarW;
                        if (leftAlt >= 0)
                            left = leftAlt;
                    }
                }

                if (wantHostOnce)
                    _pdfSidebarNextPositionUseHostTransform = false;

                left = Math.Max(0, Math.Min(left, maxLeft));
                top = Math.Max(0, Math.Min(top, maxTop));

                BorderPdfPageSidebar.Margin = new Thickness(left, top, 0, 0);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"更新 PDF 右侧页码栏位置失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        /// <summary>
        /// 获取元素的实际边界（考虑变换）
        /// </summary>
        /// <param name="element">要获取边界的元素</param>
        /// <returns>元素的实际边界</returns>
        /// <remarks>
        /// - 获取元素的Left和Top位置
        /// - 如果值为NaN，设为0
        /// - 获取元素的宽度和高度
        /// - 检查是否有RenderTransform
        /// - 如果有变换，使用变换后的边界
        /// - 变换失败时回退到简单计算
        /// - 没有变换时直接使用位置和大小
        /// - 包含异常处理
        /// - 回退到基本计算
        /// </remarks>
        private Rect GetElementActualBounds(FrameworkElement element)
        {
            try
            {
                var left = InkCanvas.GetLeft(element);
                var top = InkCanvas.GetTop(element);

                if (double.IsNaN(left)) left = 0;
                if (double.IsNaN(top)) top = 0;

                var width = element.ActualWidth > 0 ? element.ActualWidth : element.Width;
                var height = element.ActualHeight > 0 ? element.ActualHeight : element.Height;

                // 检查是否有RenderTransform
                if (element.RenderTransform != null && element.RenderTransform != Transform.Identity)
                {
                    try
                    {
                        // 如果有变换，使用变换后的边界
                        var transform = element.TransformToAncestor(inkCanvas);
                        var elementBounds = new Rect(0, 0, width, height);
                        var transformedBounds = transform.TransformBounds(elementBounds);
                        return transformedBounds;
                    }
                    catch
                    {
                        // 变换失败时回退到简单计算
                        return new Rect(left, top, width, height);
                    }
                }

                // 没有变换时直接使用位置和大小
                return new Rect(left, top, width, height);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"获取元素实际边界失败: {ex.Message}", LogHelper.LogType.Error);
                // 回退到基本计算
                var left = InkCanvas.GetLeft(element);
                var top = InkCanvas.GetTop(element);
                if (double.IsNaN(left)) left = 0;
                if (double.IsNaN(top)) top = 0;
                return new Rect(left, top, element.ActualWidth, element.ActualHeight);
            }
        }

    }
}

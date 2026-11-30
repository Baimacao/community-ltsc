using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Ink_Canvas.Controls
{
    public enum ImageResizeCorner
    {
        TopLeft,
        TopRight,
        BottomLeft,
        BottomRight
    }

    public class ImageResizeDeltaEventArgs : EventArgs
    {
        public ImageResizeCorner Corner { get; }
        public Vector CanvasDelta { get; }
        public bool LockAspectRatio { get; }

        public ImageResizeDeltaEventArgs(ImageResizeCorner corner, Vector canvasDelta, bool lockAspect)
        {
            Corner = corner;
            CanvasDelta = canvasDelta;
            LockAspectRatio = lockAspect;
        }
    }

    public class ImageMoveDeltaEventArgs : EventArgs
    {
        public Vector CanvasDelta { get; }
        public ImageMoveDeltaEventArgs(Vector delta) { CanvasDelta = delta; }
    }

    public class ImageRotateDeltaEventArgs : EventArgs
    {
        public double AngleDelta { get; }
        public ImageRotateDeltaEventArgs(double angleDelta) { AngleDelta = angleDelta; }
    }

    public partial class ImageSelectionOverlay : UserControl
    {
        private const double HandleSize = 12;
        private const double RotationHandleSize = 14;
        private const double RotationHandleOffset = 28;

        public event EventHandler<ImageResizeDeltaEventArgs> ResizeDelta;
        public event EventHandler<ImageMoveDeltaEventArgs> MoveDelta;
        public event EventHandler<ImageRotateDeltaEventArgs> RotateDelta;
        public event EventHandler InteractionStarted;
        public event EventHandler InteractionEnded;

        public IInputElement CoordinateSource { get; set; }

        private Point _rotationCenterCanvas;
        private readonly RotateTransform _overlayRotation = new RotateTransform(0);

        private bool _isResizing;
        private bool _isRotating;
        private bool _isMoving;
        private ImageResizeCorner _activeCorner;
        private Point _lastPoint;
        private double _lastRotationAngle;

        /// <summary>
        /// 触摸命中区边长。指尖接触面约 9mm（34px @96DPI），28px 是「能稳稳点中」
        /// 的下限；再大就会盖住隔壁手柄（图上小图时四个角会挤在一起）。
        /// </summary>
        private const double HitAreaSize = 28;

        /// <summary>
        /// 当前是否有触摸正在操作这个选择框。
        ///
        /// LTSC（2026-11-30）：触摸屏上系统会同时派发 Touch 事件和**合成的鼠标事件**。
        /// 两套事件都接的话，一次触摸会走两遍状态机 —— 手指移动一毫米，
        /// 缩放和移动各算一次，表现是画面抖、跳、越缩越小。
        ///
        /// 所以要互斥：触摸开始后设位，鼠标路径看到这个位就直接退出，
        /// 等触摸结束再放开。
        /// </summary>
        private bool _touchActive;

        /// <summary>
        /// 当前这轮交互是被触摸驱动的。鼠标路径要用它排除「触摸合成的鼠标事件」。
        /// </summary>
        private bool IsSyntheticMouseDuringTouch => _touchActive;

        public ImageSelectionOverlay()
        {
            InitializeComponent();
            RenderTransform = _overlayRotation;

            // ── 鼠标路径 ──
            // 事件挂在 28×28 的透明命中区上（见 XAML），不是可见的小圆点。
            TopLeftHit.MouseLeftButtonDown += (s, e) => BeginResize(ImageResizeCorner.TopLeft, e.GetPosition(GetSourceOrSelf()), TopLeftHit, e);
            TopRightHit.MouseLeftButtonDown += (s, e) => BeginResize(ImageResizeCorner.TopRight, e.GetPosition(GetSourceOrSelf()), TopRightHit, e);
            BottomLeftHit.MouseLeftButtonDown += (s, e) => BeginResize(ImageResizeCorner.BottomLeft, e.GetPosition(GetSourceOrSelf()), BottomLeftHit, e);
            BottomRightHit.MouseLeftButtonDown += (s, e) => BeginResize(ImageResizeCorner.BottomRight, e.GetPosition(GetSourceOrSelf()), BottomRightHit, e);

            TopLeftHit.MouseMove += ResizeMove;
            TopRightHit.MouseMove += ResizeMove;
            BottomLeftHit.MouseMove += ResizeMove;
            BottomRightHit.MouseMove += ResizeMove;

            TopLeftHit.MouseLeftButtonUp += EndResize;
            TopRightHit.MouseLeftButtonUp += EndResize;
            BottomLeftHit.MouseLeftButtonUp += EndResize;
            BottomRightHit.MouseLeftButtonUp += EndResize;

            RotationHit.MouseLeftButtonDown += BeginRotate;
            RotationHit.MouseMove += RotateMove;
            RotationHit.MouseLeftButtonUp += EndRotate;

            MoveSurface.MouseLeftButtonDown += BeginMove;
            MoveSurface.MouseMove += MoveMove;
            MoveSurface.MouseLeftButtonUp += EndMove;

            // ── 触摸路径（同一批逻辑，只是事件的取点方式不同）──
            TopLeftHit.TouchDown += (s, e) => BeginResizeTouch(ImageResizeCorner.TopLeft, e.GetTouchPoint(GetSourceOrSelf()).Position, TopLeftHit, e);
            TopRightHit.TouchDown += (s, e) => BeginResizeTouch(ImageResizeCorner.TopRight, e.GetTouchPoint(GetSourceOrSelf()).Position, TopRightHit, e);
            BottomLeftHit.TouchDown += (s, e) => BeginResizeTouch(ImageResizeCorner.BottomLeft, e.GetTouchPoint(GetSourceOrSelf()).Position, BottomLeftHit, e);
            BottomRightHit.TouchDown += (s, e) => BeginResizeTouch(ImageResizeCorner.BottomRight, e.GetTouchPoint(GetSourceOrSelf()).Position, BottomRightHit, e);

            TopLeftHit.TouchMove += ResizeTouchMove;
            TopRightHit.TouchMove += ResizeTouchMove;
            BottomLeftHit.TouchMove += ResizeTouchMove;
            BottomRightHit.TouchMove += ResizeTouchMove;

            TopLeftHit.TouchUp += EndResizeTouch;
            TopRightHit.TouchUp += EndResizeTouch;
            BottomLeftHit.TouchUp += EndResizeTouch;
            BottomRightHit.TouchUp += EndResizeTouch;

            RotationHit.TouchDown += BeginRotateTouch;
            RotationHit.TouchMove += RotateTouchMove;
            RotationHit.TouchUp += EndRotateTouch;

            MoveSurface.TouchDown += BeginMoveTouch;
            MoveSurface.TouchMove += MoveTouchMove;
            MoveSurface.TouchUp += EndMoveTouch;
        }

        private IInputElement GetSourceOrSelf() => GetSource() ?? this;

        /// <summary>
        /// Position overlay so its logical rect (width × height) is centered at centerCanvas,
        /// then rotated by rotationAngleDegrees around that center to match the target element.
        /// </summary>
        public void UpdateFrame(Point centerCanvas, double width, double height, double rotationAngleDegrees)
        {
            if (width <= 0 || height <= 0) return;

            _rotationCenterCanvas = centerCanvas;

            double left = centerCanvas.X - width / 2;
            double top = centerCanvas.Y - height / 2;
            Margin = new Thickness(left, top, 0, 0);
            Width = width;
            Height = height;

            RenderTransformOrigin = new Point(0, 0);
            _overlayRotation.Angle = rotationAngleDegrees;
            _overlayRotation.CenterX = width / 2;
            _overlayRotation.CenterY = height / 2;

            FrameBorder.Width = width;
            FrameBorder.Height = height;
            System.Windows.Controls.Canvas.SetLeft(FrameBorder, 0);
            System.Windows.Controls.Canvas.SetTop(FrameBorder, 0);

            MoveSurface.Width = width;
            MoveSurface.Height = height;
            System.Windows.Controls.Canvas.SetLeft(MoveSurface, 0);
            System.Windows.Controls.Canvas.SetTop(MoveSurface, 0);

            double h = HandleSize / 2;
            System.Windows.Controls.Canvas.SetLeft(TopLeftHandle, -h);
            System.Windows.Controls.Canvas.SetTop(TopLeftHandle, -h);
            System.Windows.Controls.Canvas.SetLeft(TopRightHandle, width - h);
            System.Windows.Controls.Canvas.SetTop(TopRightHandle, -h);
            System.Windows.Controls.Canvas.SetLeft(BottomLeftHandle, -h);
            System.Windows.Controls.Canvas.SetTop(BottomLeftHandle, height - h);
            System.Windows.Controls.Canvas.SetLeft(BottomRightHandle, width - h);
            System.Windows.Controls.Canvas.SetTop(BottomRightHandle, height - h);

            double rh = RotationHandleSize / 2;
            double midX = width / 2;
            System.Windows.Controls.Canvas.SetLeft(RotationHandle, midX - rh);
            System.Windows.Controls.Canvas.SetTop(RotationHandle, -RotationHandleOffset - rh);

            // 命中区盖在可见圆点正中间（28 的中心对齐 12/14 的中心）。
            double hit = HitAreaSize / 2;
            System.Windows.Controls.Canvas.SetLeft(TopLeftHit, -hit);
            System.Windows.Controls.Canvas.SetTop(TopLeftHit, -hit);
            System.Windows.Controls.Canvas.SetLeft(TopRightHit, width - hit);
            System.Windows.Controls.Canvas.SetTop(TopRightHit, -hit);
            System.Windows.Controls.Canvas.SetLeft(BottomLeftHit, -hit);
            System.Windows.Controls.Canvas.SetTop(BottomLeftHit, height - hit);
            System.Windows.Controls.Canvas.SetLeft(BottomRightHit, width - hit);
            System.Windows.Controls.Canvas.SetTop(BottomRightHit, height - hit);

            System.Windows.Controls.Canvas.SetLeft(RotationHit, midX - hit);
            System.Windows.Controls.Canvas.SetTop(RotationHit, -RotationHandleOffset - hit);

            RotationLine.X1 = midX;
            RotationLine.Y1 = 0;
            RotationLine.X2 = midX;
            RotationLine.Y2 = -RotationHandleOffset;
        }

        private IInputElement GetSource() => CoordinateSource ?? (IInputElement)Parent;

        #region 交互核心（鼠标 / 触摸共用）

        /// <summary>
        /// 交互开始。三条路径（鼠标 / 触摸 / 触控笔）都从这里进，只是取点方式不同。
        /// </summary>
        /// <param name="kind">resize / rotate / move</param>
        /// <param name="point">在 <see cref="CoordinateSource"/> 坐标系里的起点。</param>
        /// <param name="corner">resize 时的角，其它忽略。</param>
        private void BeginInteraction(ImageInteractionKind kind, Point point)
        {
            // 一次只允许一种交互在跑。触摸屏上同时来两路（触摸 + 合成鼠标）
            // 会让状态机同时进两条腿，delta 被算两遍 —— 画面抖就是这么来的。
            if (_isResizing || _isRotating || _isMoving) return;

            switch (kind)
            {
                case ImageInteractionKind.Resize:
                    _isResizing = true;
                    break;
                case ImageInteractionKind.Rotate:
                    _isRotating = true;
                    _lastRotationAngle = AngleFromCenter(point);
                    break;
                case ImageInteractionKind.Move:
                    _isMoving = true;
                    break;
            }

            _lastPoint = point;
            InteractionStarted?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>交互进行中：算出这一帧的增量并派发出去。</summary>
        private bool StepInteraction(Point current, bool lockAspect)
        {
            var delta = current - _lastPoint;
            _lastPoint = current;

            if (_isResizing)
            {
                ResizeDelta?.Invoke(this, new ImageResizeDeltaEventArgs(_activeCorner, delta, lockAspect));
                return true;
            }

            if (_isRotating)
            {
                double angle = AngleFromCenter(current);
                double angleDelta = angle - _lastRotationAngle;
                // 跨越 ±180° 时不要跳一整圈
                if (angleDelta > 180) angleDelta -= 360;
                else if (angleDelta < -180) angleDelta += 360;
                _lastRotationAngle = angle;
                RotateDelta?.Invoke(this, new ImageRotateDeltaEventArgs(angleDelta));
                return true;
            }

            if (_isMoving)
            {
                MoveDelta?.Invoke(this, new ImageMoveDeltaEventArgs(delta));
                return true;
            }

            return false;
        }

        /// <summary>交互结束。重复调用是安全的（没在交互就什么都不做）。</summary>
        private void EndInteractionCore()
        {
            if (!_isResizing && !_isRotating && !_isMoving) return;

            _isResizing = false;
            _isRotating = false;
            _isMoving = false;

            _touchActive = false;
            ReleaseAllCaptures();

            InteractionEnded?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// 把鼠标、触摸、触控笔三种捕获全松开。
        ///
        /// 为什么要三种都松：触摸屏上手指按下时系统会同时给一个合成的鼠标事件，
        /// 那一路也会 CaptureMouse。只松当前这一个的话，另一路的捕获会留在原地，
        /// 下一次交互永远进不来（表现为「用过一次之后就点不动了」）。
        /// </summary>
        private void ReleaseAllCaptures()
        {
            // 注意类型是 UIElement，不是 IInputElement —— 触摸捕获那几个方法
            // （CaptureTouch / ReleaseAllTouchCaptures / AreAnyTouchesCaptured）
            // 定义在 UIElement 上，IInputElement 接口里没有。
            foreach (var el in new UIElement[]
            {
                TopLeftHit, TopRightHit, BottomLeftHit, BottomRightHit,
                RotationHit, MoveSurface
            })
            {
                if (el == null) continue;
                try { if (el.IsMouseCaptured) el.ReleaseMouseCapture(); } catch { }
                try { if (el.AreAnyTouchesCaptured) el.ReleaseAllTouchCaptures(); } catch { }
                try { if (el.IsStylusCaptured) el.ReleaseStylusCapture(); } catch { }
            }
        }

        private enum ImageInteractionKind { Resize, Rotate, Move }

        #endregion

        #region 鼠标

        private void BeginResize(ImageResizeCorner corner, Point point, UIElement hitArea, MouseButtonEventArgs e)
        {
            // 触摸合成的鼠标事件：这时触摸那条腿已经在跑，鼠标这条必须退开。
            if (IsSyntheticMouseDuringTouch) { return; }
            _activeCorner = corner;
            BeginInteraction(ImageInteractionKind.Resize, point);
            hitArea.CaptureMouse();
            e.Handled = true;
        }

        private void ResizeMove(object sender, MouseEventArgs e)
        {
            if (!_isResizing || IsSyntheticMouseDuringTouch) return;
            var source = GetSourceOrSelf();
            bool lockAspect = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            if (StepInteraction(e.GetPosition(source), lockAspect)) e.Handled = true;
        }

        private void EndResize(object sender, MouseButtonEventArgs e)
        {
            if (!_isResizing || IsSyntheticMouseDuringTouch) return;
            EndInteractionCore();
            e.Handled = true;
        }

        private void BeginRotate(object sender, MouseButtonEventArgs e)
        {
            if (IsSyntheticMouseDuringTouch) return;
            BeginInteraction(ImageInteractionKind.Rotate, e.GetPosition(GetSourceOrSelf()));
            RotationHit.CaptureMouse();
            e.Handled = true;
        }

        private void RotateMove(object sender, MouseEventArgs e)
        {
            if (!_isRotating || IsSyntheticMouseDuringTouch) return;
            if (StepInteraction(e.GetPosition(GetSourceOrSelf()), false)) e.Handled = true;
        }

        private void EndRotate(object sender, MouseButtonEventArgs e)
        {
            if (!_isRotating || IsSyntheticMouseDuringTouch) return;
            EndInteractionCore();
            e.Handled = true;
        }

        private void BeginMove(object sender, MouseButtonEventArgs e)
        {
            if (IsSyntheticMouseDuringTouch) return;
            BeginInteraction(ImageInteractionKind.Move, e.GetPosition(GetSourceOrSelf()));
            MoveSurface.CaptureMouse();
            e.Handled = true;
        }

        private void MoveMove(object sender, MouseEventArgs e)
        {
            if (!_isMoving || IsSyntheticMouseDuringTouch) return;
            if (StepInteraction(e.GetPosition(GetSourceOrSelf()), false)) e.Handled = true;
        }

        private void EndMove(object sender, MouseButtonEventArgs e)
        {
            if (!_isMoving || IsSyntheticMouseDuringTouch) return;
            EndInteractionCore();
            e.Handled = true;
        }

        #endregion

        #region 触摸

        /// <summary>
        /// 触摸开始。**先设 _touchActive 再进核心逻辑** —— 顺序反了的话，
        /// 系统紧接着派发的合成鼠标事件会抢在标记之前进来，互斥就失效了。
        /// </summary>
        private void BeginTouchCore(ImageInteractionKind kind, Point point, UIElement hitArea, TouchEventArgs e)
        {
            if (_isResizing || _isRotating || _isMoving) return;
            _touchActive = true;
            BeginInteraction(kind, point);
            hitArea.CaptureTouch(e.TouchDevice);
            e.Handled = true;
        }

        private void BeginResizeTouch(ImageResizeCorner corner, Point point, UIElement hitArea, TouchEventArgs e)
        {
            _activeCorner = corner;
            BeginTouchCore(ImageInteractionKind.Resize, point, hitArea, e);
        }

        private void ResizeTouchMove(object sender, TouchEventArgs e)
        {
            if (!_isResizing || !_touchActive) return;
            // 触摸没有 Shift 键，默认保持宽高比 —— 手指不可能一边按角一边按修饰键。
            // 想要自由拉伸可以按比例另设（这里选择「手指默认等比」更符合直觉）。
            if (StepInteraction(e.GetTouchPoint(GetSourceOrSelf()).Position, true)) e.Handled = true;
        }

        private void EndResizeTouch(object sender, TouchEventArgs e)
        {
            if (!_isResizing || !_touchActive) return;
            EndInteractionCore();
            e.Handled = true;
        }

        private void BeginRotateTouch(object sender, TouchEventArgs e)
        {
            BeginTouchCore(ImageInteractionKind.Rotate, e.GetTouchPoint(GetSourceOrSelf()).Position, RotationHit, e);
        }

        private void RotateTouchMove(object sender, TouchEventArgs e)
        {
            if (!_isRotating || !_touchActive) return;
            if (StepInteraction(e.GetTouchPoint(GetSourceOrSelf()).Position, false)) e.Handled = true;
        }

        private void EndRotateTouch(object sender, TouchEventArgs e)
        {
            if (!_isRotating || !_touchActive) return;
            EndInteractionCore();
            e.Handled = true;
        }

        private void BeginMoveTouch(object sender, TouchEventArgs e)
        {
            BeginTouchCore(ImageInteractionKind.Move, e.GetTouchPoint(GetSourceOrSelf()).Position, MoveSurface, e);
        }

        private void MoveTouchMove(object sender, TouchEventArgs e)
        {
            if (!_isMoving || !_touchActive) return;
            if (StepInteraction(e.GetTouchPoint(GetSourceOrSelf()).Position, false)) e.Handled = true;
        }

        private void EndMoveTouch(object sender, TouchEventArgs e)
        {
            if (!_isMoving || !_touchActive) return;
            EndInteractionCore();
            e.Handled = true;
        }

        #endregion

        private double AngleFromCenter(Point p)
        {
            double dx = p.X - _rotationCenterCanvas.X;
            double dy = p.Y - _rotationCenterCanvas.Y;
            return Math.Atan2(dy, dx) * 180.0 / Math.PI;
        }
    }
}
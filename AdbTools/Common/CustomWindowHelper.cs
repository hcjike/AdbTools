using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace AdbTools.Common
{
    /// <summary>
    /// 无边框窗口的公共实现：标题栏拖拽、最小化/最大化/关闭、边缘缩放，
    /// 以及把最大化范围限制在系统工作区（不遮挡任务栏）。
    /// 全部窗口共用一套逻辑，保证圆角、阴影与标题栏行为一致。
    /// </summary>
    internal static class CustomWindowHelper
    {
        private const int WM_GETMINMAXINFO = 0x0024;
        private const int WM_NCHITTEST = 0x0084;

        private const int HTCLIENT = 1;
        private const int HTLEFT = 10;
        private const int HTRIGHT = 11;
        private const int HTTOP = 12;
        private const int HTTOPLEFT = 13;
        private const int HTTOPRIGHT = 14;
        private const int HTBOTTOM = 15;
        private const int HTBOTTOMLEFT = 16;
        private const int HTBOTTOMRIGHT = 17;

        private const int MONITOR_DEFAULTTONEAREST = 2;

        private static readonly ConditionalWeakTable<Window, ChromeState> States =
            new ConditionalWeakTable<Window, ChromeState>();

        private sealed class ChromeState
        {
            public Window Window;
            public Grid Root;
            public Border Content;
            public Border TitleBar;
            public FrameworkElement ClipTarget;
            public bool EnableResize;
            public bool InsetEnabled = true;
            public double ShadowMargin;
            public double CornerRadius;
        }

        /// <summary>
        /// 给透明无边框窗口挂上完整自绘窗口行为：
        /// root 为外层留白 Grid（负责阴影边距），content 为圆角内容 Border，
        /// titleBar 为标题栏 Border（最大化时同步取消圆角）。
        /// </summary>
        public static void EnableCustomChrome(Window window, Grid root, Border content, Border titleBar,
            bool enableResize, double shadowMargin, double cornerRadius, FrameworkElement clipTarget = null)
        {
            if (window == null || root == null || content == null)
            {
                return;
            }

            ChromeState state = new ChromeState
            {
                Window = window,
                Root = root,
                Content = content,
                TitleBar = titleBar,
                ClipTarget = clipTarget,
                EnableResize = enableResize,
                ShadowMargin = shadowMargin,
                CornerRadius = cornerRadius
            };
            States.Remove(window);
            States.Add(window, state);

            window.SourceInitialized += (s, e) =>
            {
                HwndSource source = PresentationSource.FromVisual(window) as HwndSource;
                if (source != null)
                {
                    source.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                        WndProc(state, hwnd, msg, lParam, ref handled));
                }
            };

            window.StateChanged += (s, e) => ApplyChromeState(state);
            if (clipTarget != null)
            {
                clipTarget.SizeChanged += (s, e) => UpdateClip(state);
            }
            ApplyChromeState(state);
        }

        /// <summary>
        /// 把指定区域设为标题栏拖拽区：单击拖动窗口，双击切换最大化（仅 CanResize）。
        /// 点击区域内的按钮、输入框、图片等交互控件时不触发拖拽。
        /// </summary>
        public static void EnableTitleBarDrag(Window window, FrameworkElement dragArea)
        {
            if (window == null || dragArea == null)
            {
                return;
            }

            dragArea.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ButtonState != MouseButtonState.Pressed || IsInteractiveSource(e.OriginalSource))
                {
                    return;
                }

                if (e.ClickCount == 2 && window.ResizeMode == ResizeMode.CanResize)
                {
                    ToggleMaximize(window);
                    e.Handled = true;
                    return;
                }

                // 最大化状态下拖动标题栏不做处理，避免 DragMove 抛异常
                if (window.WindowState == WindowState.Maximized)
                {
                    return;
                }

                try
                {
                    window.DragMove();
                }
                catch (InvalidOperationException)
                {
                    // 鼠标已提前松开时 DragMove 会抛异常，忽略即可
                }
            };
        }

        public static void EnableMinimize(Window window, Button button)
        {
            if (window == null || button == null)
            {
                return;
            }
            button.Click += (s, e) => window.WindowState = WindowState.Minimized;
        }

        /// <summary>最大化/还原按钮：点击切换窗口状态，并在状态变化时同步图标与提示。</summary>
        public static void EnableMaximize(Window window, Button button,
            FrameworkElement maximizeIcon, FrameworkElement restoreIcon)
        {
            if (window == null || button == null)
            {
                return;
            }

            Action sync = () =>
            {
                bool maximized = window.WindowState == WindowState.Maximized;
                if (maximizeIcon != null)
                {
                    maximizeIcon.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
                }
                if (restoreIcon != null)
                {
                    restoreIcon.Visibility = maximized ? Visibility.Visible : Visibility.Collapsed;
                }
                button.ToolTip = maximized ? L.Get("S0651") : L.Get("S0022");
            };

            button.Click += (s, e) => ToggleMaximize(window);
            window.StateChanged += (s, e) => sync();
            sync();
        }

        public static void EnableClose(Window window, Button button)
        {
            if (window == null || button == null)
            {
                return;
            }
            // 走 Close()，让窗口自己的 Closing/Closed 逻辑（托盘、生命周期清理）正常生效
            button.Click += (s, e) => window.Close();
        }

        /// <summary>
        /// 控制是否保留阴影留白与圆角。1:1 等需要内容贴满屏幕的场景可临时关闭，
        /// 关闭后窗口直接以内容边缘为边界，不再在四周留透明空白。
        /// </summary>
        public static void SetChromeInsetEnabled(Window window, bool enabled)
        {
            ChromeState state;
            if (window == null || !States.TryGetValue(window, out state) || state.InsetEnabled == enabled)
            {
                return;
            }

            state.InsetEnabled = enabled;
            ApplyChromeState(state);
        }

        /// <summary>最大化与还原互切；窗口不允许缩放时不做处理。</summary>
        public static void ToggleMaximize(Window window)
        {
            if (window == null || window.ResizeMode == ResizeMode.NoResize ||
                window.ResizeMode == ResizeMode.CanMinimize)
            {
                return;
            }

            window.WindowState = window.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }

        /// <summary>最大化时去掉阴影留白与圆角，还原时恢复，保证最大化后严丝合缝贴住工作区。</summary>
        private static void ApplyChromeState(ChromeState state)
        {
            bool maximized = state.Window.WindowState == WindowState.Maximized;
            bool showInset = !maximized && state.InsetEnabled;

            // 留白可以关闭，圆角始终保留（最大化时按系统惯例为直角）
            double radius = maximized ? 0 : state.CornerRadius;
            state.Root.Margin = showInset ? new Thickness(state.ShadowMargin) : new Thickness(0);
            state.Content.CornerRadius = new CornerRadius(radius);

            if (state.TitleBar != null)
            {
                double titleRadius = Math.Max(0, radius - 1);
                state.TitleBar.CornerRadius = new CornerRadius(titleRadius, titleRadius, 0, 0);
            }

            UpdateClip(state);
        }

        /// <summary>内容圆角裁剪：Border 的 CornerRadius 不会裁剪子元素，视频等铺满内容需要手动裁。</summary>
        private static void UpdateClip(ChromeState state)
        {
            if (state.ClipTarget == null)
            {
                return;
            }

            double width = state.ClipTarget.ActualWidth;
            double height = state.ClipTarget.ActualHeight;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            bool maximized = state.Window.WindowState == WindowState.Maximized;
            double radius = maximized ? 0 : Math.Max(0, state.CornerRadius - 1);
            state.ClipTarget.Clip = new RectangleGeometry(new Rect(0, 0, width, height), radius, radius);
        }

        private static IntPtr WndProc(ChromeState state, IntPtr hwnd, int msg, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_GETMINMAXINFO && state.EnableResize)
            {
                ApplyWorkAreaToMaximizedBounds(hwnd, lParam);
                return IntPtr.Zero;
            }

            if (msg == WM_NCHITTEST && state.EnableResize && state.Window.WindowState == WindowState.Normal)
            {
                int hit = HitTestBorder(state, hwnd, lParam);
                if (hit != HTCLIENT)
                {
                    handled = true;
                    return new IntPtr(hit);
                }
            }

            return IntPtr.Zero;
        }

        /// <summary>把最大化尺寸/位置限制在窗口所在显示器的工作区，避免盖住任务栏。</summary>
        private static void ApplyWorkAreaToMaximizedBounds(IntPtr hwnd, IntPtr lParam)
        {
            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero)
            {
                return;
            }

            MONITORINFO info = new MONITORINFO();
            info.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
            if (!GetMonitorInfo(monitor, ref info))
            {
                return;
            }

            MINMAXINFO mmi = (MINMAXINFO)Marshal.PtrToStructure(lParam, typeof(MINMAXINFO));
            mmi.ptMaxPosition.X = info.rcWork.Left;
            mmi.ptMaxPosition.Y = info.rcWork.Top;
            mmi.ptMaxSize.X = info.rcWork.Right - info.rcWork.Left;
            mmi.ptMaxSize.Y = info.rcWork.Bottom - info.rcWork.Top;
            Marshal.StructureToPtr(mmi, lParam, false);
        }

        /// <summary>
        /// 命中窗口四边/四角时返回对应缩放命中码，其余交给 WPF 处理。
        /// 热区按“可见圆角边框”向内/向外各留一段，保证从看得见的边缘也能拖动缩放，
        /// 而不是只能拖窗口外的透明阴影。
        /// </summary>
        private static int HitTestBorder(ChromeState state, IntPtr hwnd, IntPtr lParam)
        {
            RECT rect;
            if (!GetWindowRect(hwnd, out rect))
            {
                return HTCLIENT;
            }

            long value = lParam.ToInt64();
            int screenX = unchecked((short)(value & 0xFFFF));
            int screenY = unchecked((short)((value >> 16) & 0xFFFF));

            double scale = 1.0;
            PresentationSource source = PresentationSource.FromVisual(state.Window);
            if (source != null && source.CompositionTarget != null)
            {
                scale = source.CompositionTarget.TransformToDevice.M11;
            }

            // 窗口外圈是透明阴影，可见内容从当前留白处开始（留白可能已关闭）
            int shadow = (int)Math.Round(state.Root.Margin.Left * scale);
            int innerZone = Math.Max(4, (int)Math.Round(6 * scale));
            int outerZone = Math.Max(3, (int)Math.Round(4 * scale));

            int contentLeft = rect.Left + shadow;
            int contentRight = rect.Right - shadow;
            int contentTop = rect.Top + shadow;
            int contentBottom = rect.Bottom - shadow;

            // 热区以可见边框为中心：向内 innerZone、向外 outerZone，
            // 不再覆盖整圈阴影，避免鼠标刚进阴影就被判定为缩放。
            bool left = screenX >= contentLeft - outerZone && screenX <= contentLeft + innerZone;
            bool right = screenX >= contentRight - innerZone && screenX <= contentRight + outerZone;
            bool top = screenY >= contentTop - outerZone && screenY <= contentTop + innerZone;
            bool bottom = screenY >= contentBottom - innerZone && screenY <= contentBottom + outerZone;

            if (left && top) return HTTOPLEFT;
            if (right && top) return HTTOPRIGHT;
            if (left && bottom) return HTBOTTOMLEFT;
            if (right && bottom) return HTBOTTOMRIGHT;
            if (left) return HTLEFT;
            if (right) return HTRIGHT;
            if (top) return HTTOP;
            if (bottom) return HTBOTTOM;
            return HTCLIENT;
        }

        /// <summary>判断点击源是否落在按钮、输入框等交互控件上（这类控件不能触发窗口拖拽）。</summary>
        private static bool IsInteractiveSource(object source)
        {
            DependencyObject current = source as DependencyObject;
            while (current != null)
            {
                if (current is ButtonBase || current is TextBoxBase || current is PasswordBox ||
                    current is ComboBox || current is Slider || current is ScrollBar ||
                    current is MenuItem || current is Image)
                {
                    return true;
                }
                current = GetParent(current);
            }
            return false;
        }

        private static DependencyObject GetParent(DependencyObject current)
        {
            Visual visual = current as Visual;
            if (visual != null)
            {
                return VisualTreeHelper.GetParent(visual);
            }
            return LogicalTreeHelper.GetParent(current);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public int dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    }
}

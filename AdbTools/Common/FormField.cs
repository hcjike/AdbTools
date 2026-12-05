using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AdbTools.Common
{
    /// <summary>
    /// 表单字段的轻量校验提示：控件描红边 + 紧贴其下插入一行红字说明，替代整窗 Dialog。
    /// <para>用法：<c>FormField.Check(pairCode, 条件, "请输入配对码")</c>，通过时自动清掉旧提示。</para>
    /// <para>用户一旦修改输入（文本框改字、下拉框换项），提示会自动消失，与 Web 表单一致。</para>
    /// 说明文字直接插进控件所在的面板（Panel），因此不做任何屏幕坐标换算：
    /// 早先用 Popup 实现时，在自绘的透明窗口上定位会落到主窗口位置，改用行内提示后彻底规避。
    /// </summary>
    public static class FormField
    {
        /// <summary>是否有错误：为 true 时输入框描红边，并在下方插入说明（由各输入框样式绘制红边）。</summary>
        public static readonly DependencyProperty HasErrorProperty = DependencyProperty.RegisterAttached(
            "HasError", typeof(bool), typeof(FormField), new PropertyMetadata(false, OnHasErrorChanged));

        /// <summary>错误说明文案。</summary>
        public static readonly DependencyProperty ErrorTextProperty = DependencyProperty.RegisterAttached(
            "ErrorText", typeof(string), typeof(FormField), new PropertyMetadata(string.Empty));

        /// <summary>插入到面板里的那一行说明，清理时按它移除。</summary>
        private static readonly DependencyProperty MessageProperty = DependencyProperty.RegisterAttached(
            "Message", typeof(FrameworkElement), typeof(FormField), new PropertyMetadata(null));

        /// <summary>是否已挂上「修改即清除」的监听，避免重复订阅。</summary>
        private static readonly DependencyProperty HookedProperty = DependencyProperty.RegisterAttached(
            "Hooked", typeof(bool), typeof(FormField), new PropertyMetadata(false));

        private static readonly SolidColorBrush ErrorBrush = Freeze(0xEF, 0x44, 0x44);
        private static readonly SolidColorBrush MessageBrush = Freeze(0xDC, 0x26, 0x26);

        /// <summary>显示错误：红边 + 说明。</summary>
        public static void SetError(FrameworkElement element, string message)
        {
            if (element == null) return;

            element.SetValue(ErrorTextProperty, message ?? string.Empty);
            element.SetValue(HasErrorProperty, true);
        }

        /// <summary>清除错误：红边与说明一起消失，占用的高度也一并收回。</summary>
        public static void ClearError(FrameworkElement element)
        {
            if (element == null) return;

            element.SetValue(HasErrorProperty, false);
        }

        /// <summary>
        /// 校验一个字段：不通过时描红边并提示，返回 false；通过时清掉旧提示，返回 true。
        /// 调用方只需 <c>if (!FormField.Check(x, 条件, "说明")) { x.Focus(); return; }</c>。
        /// </summary>
        public static bool Check(FrameworkElement element, bool valid, string message)
        {
            if (valid) ClearError(element);
            else SetError(element, message);
            return valid;
        }

        public static bool GetHasError(DependencyObject element)
        {
            return (bool)element.GetValue(HasErrorProperty);
        }

        public static void SetHasError(DependencyObject element, bool value)
        {
            element.SetValue(HasErrorProperty, value);
        }

        public static string GetErrorText(DependencyObject element)
        {
            return (string)element.GetValue(ErrorTextProperty);
        }

        public static void SetErrorText(DependencyObject element, string value)
        {
            element.SetValue(ErrorTextProperty, value);
        }

        private static void OnHasErrorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            FrameworkElement element = d as FrameworkElement;
            if (element == null) return;

            if (!(bool)e.NewValue)
            {
                RemoveMessage(element);
                return;
            }

            HookInput(element);
            ShowMessage(element, GetErrorText(element));
        }

        /// <summary>用户改了输入就自动撤销错误状态（红边与说明一起收起）。</summary>
        private static void HookInput(FrameworkElement element)
        {
            if ((bool)element.GetValue(HookedProperty)) return;
            element.SetValue(HookedProperty, true);

            // 控件离开可视树（窗口关闭）时把说明一起摘掉，避免残留
            element.Unloaded += (s, e) => RemoveMessage(s as FrameworkElement);

            TextBox textBox = element as TextBox;
            if (textBox != null)
            {
                textBox.TextChanged += (s, e) => ClearError(s as FrameworkElement);
                return;
            }

            ComboBox comboBox = element as ComboBox;
            if (comboBox != null)
            {
                comboBox.SelectionChanged += (s, e) => ClearError(s as FrameworkElement);
                // 可编辑下拉框：键盘改字时模板里的 PART_EditableTextBox 会冒泡 TextChanged
                comboBox.AddHandler(TextBoxBase.TextChangedEvent,
                    new TextChangedEventHandler((s, e) => ClearError(s as FrameworkElement)));
                return;
            }

            PasswordBox passwordBox = element as PasswordBox;
            if (passwordBox != null)
            {
                passwordBox.PasswordChanged += (s, e) => ClearError(s as FrameworkElement);
            }
        }

        /// <summary>
        /// 把说明插到控件正下方（控件父级是 Panel 才能插；否则只留红边）。
        /// 插在「控件后面一位」而不是面板末尾，避免面板里还有其它字段时说明跑到最下面。
        /// </summary>
        private static void ShowMessage(FrameworkElement target, string message)
        {
            if (string.IsNullOrEmpty(message)) return;

            Panel host = target.Parent as Panel;
            if (host == null) return;

            Panel existing = target.GetValue(MessageProperty) as Panel;
            if (existing != null)
            {
                // 已经插过：换文案就行，不重复插入（第 0 个是图标，第 1 个才是文字）
                TextBlock text = existing.Children.Count > 1 ? existing.Children[1] as TextBlock : null;
                if (text != null) text.Text = message;
                return;
            }

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(2, 5, 2, 1)
            };

            var icon = new Grid
            {
                Width = 13,
                Height = 13,
                Margin = new Thickness(0, 1, 5, 0),
                VerticalAlignment = VerticalAlignment.Top
            };
            icon.Children.Add(new Ellipse { Fill = ErrorBrush });
            icon.Children.Add(new TextBlock
            {
                Text = "!",
                Foreground = Brushes.White,
                FontSize = 9.5,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -1, 0, 0)
            });

            row.Children.Add(icon);
            row.Children.Add(new TextBlock
            {
                Text = message,
                Foreground = MessageBrush,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            });

            Grid grid = host as Grid;
            if (grid != null)
            {
                InsertIntoGridRow(grid, target, row);
            }
            else
            {
                int index = host.Children.IndexOf(target);
                if (index < 0) host.Children.Add(row);
                else host.Children.Insert(index + 1, row);
            }

            target.SetValue(MessageProperty, row);
        }

        /// <summary>
        /// 父级是 Grid 时：在目标所在行的下方插入一整行，说明横跨所有列。
        /// 直接塞进 Grid.Children 会落到 (0,0) 盖住同行控件，塞进半宽的那一列又会挤成多行。
        /// </summary>
        private static void InsertIntoGridRow(Grid grid, FrameworkElement target, FrameworkElement message)
        {
            int row = Grid.GetRow(target);
            int insertAt = row + Math.Max(1, Grid.GetRowSpan(target));

            // Grid 允许不声明行定义，这里统一按 Auto 补齐到插入点
            while (grid.RowDefinitions.Count < insertAt)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            grid.RowDefinitions.Insert(insertAt, new RowDefinition { Height = GridLength.Auto });

            // 原本在插入点及之后的内容整体下移一行
            foreach (UIElement child in grid.Children)
            {
                if (ReferenceEquals(child, target)) continue;

                int childRow = Grid.GetRow(child);
                if (childRow >= insertAt) Grid.SetRow(child, childRow + 1);
            }

            Grid.SetRow(message, insertAt);
            Grid.SetColumn(message, 0);
            Grid.SetColumnSpan(message, Math.Max(1, grid.ColumnDefinitions.Count));
            grid.Children.Add(message);
        }

        private static void RemoveMessage(FrameworkElement target)
        {
            if (target == null) return;

            FrameworkElement message = target.GetValue(MessageProperty) as FrameworkElement;
            if (message == null) return;

            target.ClearValue(MessageProperty);

            Panel host = message.Parent as Panel;
            if (host == null) return;

            // Grid：把占用的那一行删掉，并让下方内容升回去
            Grid grid = host as Grid;
            if (grid != null)
            {
                int row = Grid.GetRow(message);
                if (row >= 0 && row < grid.RowDefinitions.Count)
                {
                    grid.RowDefinitions.RemoveAt(row);
                    foreach (UIElement child in grid.Children)
                    {
                        if (ReferenceEquals(child, message)) continue;

                        int childRow = Grid.GetRow(child);
                        if (childRow > row) Grid.SetRow(child, childRow - 1);
                    }
                }
            }

            host.Children.Remove(message);
        }

        private static SolidColorBrush Freeze(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}

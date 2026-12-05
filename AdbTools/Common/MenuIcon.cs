using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace AdbTools.Common
{
    /// <summary>
    /// 菜单/按钮图标：以 16×16 画布上的矢量几何绘制，颜色自动跟随所在控件的 Foreground。
    /// <para>用法（XAML）：<c>common:MenuIcon.Data="{StaticResource IconRefresh}"</c>，
    /// 菜单项与下拉按钮的模板里已经预留了图标列，设了值就会显示。</para>
    /// <para>用法（代码）：<c>MenuIcon.SetIcon(item, "IconRefresh")</c>，按资源键取几何，无需手写 Path。</para>
    /// 之所以用附加属性而不是 MenuItem.Icon：这样菜单项、下拉按钮、代码创建的菜单项
    /// 可以共用同一套模板与同一份几何资源，避免各处重复画 Path 导致风格走样。
    /// </summary>
    public static class MenuIcon
    {
        /// <summary>图标几何数据（16×16 坐标系，画笔在模板里统一设置）。</summary>
        public static readonly DependencyProperty DataProperty = DependencyProperty.RegisterAttached(
            "Data", typeof(Geometry), typeof(MenuIcon), new PropertyMetadata(null));

        public static Geometry GetData(DependencyObject element)
        {
            return element == null ? null : (Geometry)element.GetValue(DataProperty);
        }

        public static void SetData(DependencyObject element, Geometry value)
        {
            if (element != null) element.SetValue(DataProperty, value);
        }

        /// <summary>按资源键设置图标（代码创建的菜单项用）。键不存在时保持无图标，不抛异常。</summary>
        public static void SetIcon(DependencyObject element, string resourceKey)
        {
            if (element == null || string.IsNullOrEmpty(resourceKey)) return;

            Application app = Application.Current;
            SetData(element, app == null ? null : app.TryFindResource(resourceKey) as Geometry);
        }

        /// <summary>
        /// 选中状态：为 true 时模板在最左侧画出对号（单选/多选项用）。
        /// 结构固定为「对号 + 图标 + 文字」，对号列未选中时整列收起。
        /// </summary>
        public static readonly DependencyProperty CheckedProperty = DependencyProperty.RegisterAttached(
            "Checked", typeof(bool), typeof(MenuIcon), new PropertyMetadata(false));

        public static bool GetChecked(DependencyObject element)
        {
            return element != null && (bool)element.GetValue(CheckedProperty);
        }

        public static void SetChecked(DependencyObject element, bool value)
        {
            if (element != null) element.SetValue(CheckedProperty, value);
        }
    }

    /// <summary>
    /// 图标列 / 对号列可见性：有几何数据或已被勾选 → Visible，否则 Collapsed（整列收起，文字自动贴左）。
    /// 用转换器而不是模板里的 DataTrigger：模板触发器的绑定在部分场景下不会随附加属性刷新，
    /// 而普通属性绑定能可靠地跟随 MenuIcon.Data / MenuIcon.Checked 变化。
    /// </summary>
    public sealed class MenuIconVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is Geometry) return Visibility.Visible;
            if (value is bool flag) return flag ? Visibility.Visible : Visibility.Collapsed;
            return Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }

    /// <summary>
    /// 对号列可见性：勾选 → Visible，未勾选 → Hidden（保留占位）。
    /// 用 Hidden 而不是 Collapsed：同一组单选项里，未选中的行也要占住对号那一格的宽度，
    /// 否则未选中行的图标会往左跑到对号的位置，同组图标就不齐了。
    /// </summary>
    public sealed class MenuIconCheckVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return value is bool flag && flag ? Visibility.Visible : Visibility.Hidden;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }
}

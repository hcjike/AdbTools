using System.Windows.Controls;

namespace AdbTools.CustomControl
{
    /// <summary>
    /// 菜单卡片容器（右键菜单、下拉弹层、首页菜单共用）。
    /// <para>之所以不直接用带 Effect 的 Border：Effect 会把整棵子树先画进一张离屏位图，
    /// 再加上卡片宽度常有小数、与屏幕像素不对齐，文字和图标会显得发虚。</para>
    /// <para>模板里把投影单独放在一层空 Border 上，内容层不参与栅格化，文字始终清晰。
    /// 外观（白底、圆角、描边、投影）全部在 ControlStyle.xaml 的隐式样式里统一定义。</para>
    /// </summary>
    public class MenuCard : ContentControl
    {
    }
}

using System.Windows;
using System.Windows.Input;

using AdbTools;
using AdbTools.Common;

namespace AdbTools.Windows
{
    /// <summary>
    /// UpdateWindow.xaml 的交互逻辑
    /// 新版本提示弹窗：立即更新 / 以后再说，说明文字中的链接可打开版本说明
    /// </summary>
    public partial class UpdateWindow : Window
    {
        private readonly string releasePageUrl;

        public UpdateWindow(string tagName, string releasePageUrl)
        {
            InitializeComponent();

            this.releasePageUrl = releasePageUrl;

            string version = (tagName ?? string.Empty).Trim().TrimStart('v', 'V');
            titleText.Text = L.Get("S0945") + version;

            // 没有发布页地址时隐藏链接，只保留纯说明文字
            releaseLink.IsEnabled = !string.IsNullOrEmpty(releasePageUrl);
        }

        /// <summary>用户选择立即下载并安装</summary>
        public bool StartUpdate { get; private set; }

        /// <summary>用户选择静默升级：安装程序带 --silent 参数运行，无安装界面</summary>
        public bool SilentUpdate { get; private set; }

        private void update_Click(object sender, RoutedEventArgs e)
        {
            SilentUpdate = false;
            StartUpdate = true;
            DialogResult = true;
        }

        private void silentUpdate_Click(object sender, RoutedEventArgs e)
        {
            SilentUpdate = true;
            StartUpdate = true;
            DialogResult = true;
        }

        private void releaseLink_Click(object sender, RoutedEventArgs e)
        {
            // 仅用浏览器打开版本说明，不关闭本窗口，用户看完仍可继续更新或稍后再说
            if (!string.IsNullOrEmpty(releasePageUrl))
            {
                CmdExecutor.StartExe(releasePageUrl);
            }
        }

        private void cancel_Click(object sender, RoutedEventArgs e)
        {
            StartUpdate = false;
            DialogResult = false;
        }

        /// <summary>无边框窗口的自绘标题栏：按住空白处拖动窗口。</summary>
        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed)
            {
                return;
            }

            try
            {
                DragMove();
            }
            catch
            {
                // 鼠标已经松开时 DragMove 会抛异常，忽略即可
            }
        }

        /// <summary>标题栏关闭按钮：等同于「以后再说」，不启动更新。</summary>
        private void closeButton_Click(object sender, RoutedEventArgs e)
        {
            StartUpdate = false;
            Close();
        }
    }
}

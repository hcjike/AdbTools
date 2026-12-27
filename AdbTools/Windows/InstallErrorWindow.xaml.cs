using AdbTools.bean;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;

using AdbTools;
using AdbTools.Common;

namespace AdbTools.Windows
{
    /// <summary>集中显示安装失败原因，支持复制原因和定位到安装列表项。</summary>
    public partial class InstallErrorWindow : Window
    {
        private readonly ApkInstallItem[] _items;

        public InstallErrorWindow(IEnumerable<ApkInstallItem> items, string title = null)
        {
            InitializeComponent();

            // 无边框窗口：顶部失败卡片兼作标题栏，右侧关闭走正常关闭流程
            CustomWindowHelper.EnableTitleBarDrag(this, titleBar);
            CustomWindowHelper.EnableClose(this, windowCloseButton);

            // 界面标题与任务栏标题保持同一名称
            Title = string.IsNullOrWhiteSpace(title) ? L.Get("S0910") : title;

            _items = items == null ? new ApkInstallItem[0] : items.ToArray();
            errorList.ItemsSource = _items;
            headerText.Text = L.Get("S0729") + " " + _items.Length + " " + L.Get("S0911");
            countText.Text = L.Get("S0729") + _items.Length + L.Get("S0912");
        }

        private void CopyReason_Click(object sender, RoutedEventArgs e)
        {
            ApkInstallItem item = GetItem(sender);
            if (item == null) return;

            try
            {
                Clipboard.SetText(item.ErrorText ?? string.Empty);
                countText.Text = L.Get("S0913") + item.DisplayName + L.Get("S0914");
            }
            catch (Exception)
            {
                countText.Text = L.Get("S0915");
            }
        }

        private void CopyAll_Click(object sender, RoutedEventArgs e)
        {
            var text = new StringBuilder();
            for (int i = 0; i < _items.Length; i++)
            {
                ApkInstallItem item = _items[i];
                if (i > 0) text.AppendLine().AppendLine();

                text.Append(i + 1).Append(". ").Append(item.DisplayName);
                if (!string.IsNullOrWhiteSpace(item.PackageName))
                    text.Append("（").Append(item.PackageName).Append("）");
                text.AppendLine();
                text.Append(item.ErrorText ?? L.Get("S0916"));
            }

            try
            {
                Clipboard.SetText(text.ToString());
                countText.Text = L.Get("S0917") + " " + _items.Length + " " + L.Get("S0918");
            }
            catch (Exception)
            {
                countText.Text = L.Get("S0919");
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private static ApkInstallItem GetItem(object sender)
        {
            FrameworkElement element = sender as FrameworkElement;
            return element == null ? null : element.DataContext as ApkInstallItem;
        }
    }
}

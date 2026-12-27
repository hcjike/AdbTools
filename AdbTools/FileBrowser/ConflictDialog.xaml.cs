using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AdbTools.FileBrowser
{
    /// <summary>
    /// 同名文件冲突询问（参照 Windows 的「替换或跳过文件」）。
    /// 默认不勾选「为所有冲突执行此操作」，每遇到一个冲突都会询问。
    /// </summary>
    internal partial class ConflictDialog : Window
    {
        // 端标识配色：设备端=紫，电脑端=蓝
        private static readonly Color DeviceChipBackground = Color.FromRgb(0xF3, 0xF0, 0xFF);
        private static readonly Color DeviceChipForeground = Color.FromRgb(0x5B, 0x21, 0xB6);
        private static readonly Color PcChipBackground = Color.FromRgb(0xEF, 0xF6, 0xFF);
        private static readonly Color PcChipForeground = Color.FromRgb(0x1E, 0x40, 0xAF);

        /// <summary>用户选择的处理方式。</summary>
        public ConflictAction Action { get; private set; }

        /// <summary>是否把本次选择应用到本批全部冲突。</summary>
        public bool ApplyToAll { get; private set; }

        /// <summary>用户点了取消（中止整批传输）。</summary>
        public bool Cancelled { get; private set; }

        public ConflictDialog(ConflictInfo info)
        {
            InitializeComponent();

            Action = ConflictAction.Skip;

            bool upload = info != null && info.Upload;
            bool targetIsDirectory = info != null && info.TargetIsDirectory;
            bool deviceToDevice = info != null && info.IsDeviceToDevice;
            bool samePath = info != null && info.SourceEqualsTarget;

            titleText.Text = samePath
                ? L.Get("S0659")
                : targetIsDirectory
                    ? L.Get("S0660")
                    : L.Get("S0011");

            // 明确方向，避免分不清「目标」是电脑还是设备
            if (deviceToDevice)
            {
                directionText.Text = (info.IsMove ? L.Get("S0661") : L.Get("S0112")) + L.Get("S0662");
            }
            else
            {
                directionText.Text = upload ? L.Get("S0663") : L.Get("S0664");
            }
            subtitleText.Text = samePath
                ? L.Get("S0665")
                : targetIsDirectory
                    ? L.Get("S0666")
                    : L.Get("S0667");

            if (deviceToDevice)
            {
                SetSideChip(sourceChip, sourceChipText, true);
                SetSideChip(targetChip, targetChipText, true);
            }
            else
            {
                SetSideChip(sourceChip, sourceChipText, !upload);   // 上传时源在电脑端
                SetSideChip(targetChip, targetChipText, upload);    // 上传时目标在设备端
            }

            sourceName.Text = Path.GetFileName(info != null ? info.SourcePath : string.Empty);
            sourceName.ToolTip = info != null ? info.SourcePath : null;
            sourceMeta.Text = FormatMeta(info != null ? info.SourceSize : 0,
                info != null ? info.SourceModified : DateTime.MinValue);

            targetName.Text = Path.GetFileName(info != null ? info.TargetPath : string.Empty);
            targetName.ToolTip = info != null ? info.TargetPath : null;
            targetMeta.Text = targetIsDirectory
                ? L.Get("S0069")
                : FormatMeta(info != null ? info.TargetSize : 0,
                    info != null ? info.TargetModified : DateTime.MinValue);

            // 类型不一致（目标处是文件夹）或源与目标同一路径时不提供「替换」
            overwriteButton.Visibility = targetIsDirectory || samePath
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private static void SetSideChip(Border chip, TextBlock text, bool isDevice)
        {
            chip.Background = new SolidColorBrush(isDevice ? DeviceChipBackground : PcChipBackground);
            text.Foreground = new SolidColorBrush(isDevice ? DeviceChipForeground : PcChipForeground);
            text.Text = isDevice ? L.Get("S0668") : L.Get("S0669");
        }

        private static string FormatMeta(long size, DateTime modified)
        {
            string sizeText = DeviceFileEntry.FormatSize(size);
            string timeText = modified == DateTime.MinValue
                ? L.Get("S0670")
                : modified.ToString("yyyy-MM-dd HH:mm");
            return sizeText + "  ·  " + timeText;
        }

        private void overwrite_Click(object sender, RoutedEventArgs e)
        {
            Close(ConflictAction.Overwrite);
        }

        private void skip_Click(object sender, RoutedEventArgs e)
        {
            Close(ConflictAction.Skip);
        }

        private void keepBoth_Click(object sender, RoutedEventArgs e)
        {
            Close(ConflictAction.KeepBoth);
        }

        private void cancel_Click(object sender, RoutedEventArgs e)
        {
            Cancelled = true;
            DialogResult = false;
        }

        /// <summary>无边框窗口的自绘标题栏：按住空白处拖动窗口。</summary>
        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;

            try
            {
                DragMove();
            }
            catch
            {
                // 鼠标已经松开时 DragMove 会抛异常，忽略即可
            }
        }

        private void Close(ConflictAction action)
        {
            Action = action;
            ApplyToAll = applyAllCheck.IsChecked == true;
            DialogResult = true;
        }
    }
}

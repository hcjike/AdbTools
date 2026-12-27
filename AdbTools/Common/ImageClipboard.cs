using System;
using System.Windows;
using System.Windows.Media.Imaging;

namespace AdbTools.Common
{
    /// <summary>
    /// 把本地图片文件放进系统剪贴板，供「截屏并复制」复用。
    /// 必须在 UI 线程调用：剪贴板 API 要求 STA，且位图对象不能跨线程使用。
    /// </summary>
    internal static class ImageClipboard
    {
        /// <summary>
        /// 读取 PNG 并复制为剪贴板图片。文件不存在、解码失败或剪贴板被其它程序占用时
        /// 返回 false，并通过 error 带回原因，调用方据此提示。
        /// </summary>
        public static bool TryCopyFile(string path, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(path))
            {
                error = L.Get("S0652");
                return false;
            }

            try
            {
                BitmapImage image = new BitmapImage();
                image.BeginInit();
                // OnLoad + IgnoreImageCache：立刻把文件读进内存，不占用文件句柄，
                // 之后文件被删除或覆盖也不会影响剪贴板里的这张图
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                image.UriSource = new Uri(path, UriKind.Absolute);
                image.EndInit();
                image.Freeze();

                Clipboard.SetImage(image);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }
}

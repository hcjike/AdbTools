using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AdbTools.FileBrowser
{
    /// <summary>
    /// 图片预览解码：把从设备取回的原始字节解成位图。
    /// 只用 WPF 自带的 WIC 解码器，WebP 交给项目里已有的 libwebp 封装，
    /// 不依赖任何第三方图像库。
    /// </summary>
    internal static class ImagePreview
    {
        /// <summary>
        /// 解码宽度上限：手机原图动辄 4000 像素宽，按原尺寸解一张就是几十 MB，
        /// 这里统一降到预览够用的宽度，避免悬停时内存与 CPU 抖动。
        /// </summary>
        private const int MaxDecodeWidth = 720;

        /// <summary>
        /// 解码图片并修正 EXIF 方向；数据损坏、格式不支持时返回 null。
        /// 返回的位图已冻结，可以跨线程交给界面使用。
        /// </summary>
        public static BitmapSource Decode(byte[] data)
        {
            if (data == null || data.Length < 32) return null;

            try
            {
                BitmapSource image = WebpDecoder.IsWebp(data) ? WebpDecoder.Decode(data) : DecodeByWic(data);
                if (image == null) return null;

                // 手机竖拍的照片像素是横着存的，靠 EXIF 里的方向标记来描述，
                // WPF 解码时不会自动应用，这里手工转一次，否则预览会躺着
                image = ApplyOrientation(image, ReadJpegOrientation(data));
                if (image != null && image.CanFreeze) image.Freeze();
                return image;
            }
            catch (Exception)
            {
                // 损坏、截断、编码不支持的图片：当作无法预览处理
                return null;
            }
        }

        /// <summary>用 WIC 解码，并按需降采样。</summary>
        private static BitmapSource DecodeByWic(byte[] data)
        {
            int width = ReadEncodedWidth(data);

            BitmapImage image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            // 只有确实超过上限才设置，否则小图会被放大解码
            if (width > MaxDecodeWidth) image.DecodePixelWidth = MaxDecodeWidth;
            image.StreamSource = new MemoryStream(data, false);
            image.EndInit();
            image.Freeze();
            return image;
        }

        /// <summary>
        /// 只取编码后的宽度（不解像素）：用 DelayCreation 让解码器停在文件头解析阶段。
        /// 失败返回 0，调用方按“不降采样”处理。
        /// </summary>
        private static int ReadEncodedWidth(byte[] data)
        {
            try
            {
                using (MemoryStream stream = new MemoryStream(data, false))
                {
                    BitmapDecoder decoder = BitmapDecoder.Create(stream,
                        BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    if (decoder.Frames.Count == 0) return 0;
                    return decoder.Frames[0].PixelWidth;
                }
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>按 EXIF 方向（1/3/6/8）旋转；镜像方向（2/4/5/7）不处理，保持原样。</summary>
        private static BitmapSource ApplyOrientation(BitmapSource image, int orientation)
        {
            double angle;
            switch (orientation)
            {
                case 3: angle = 180; break;
                case 6: angle = 90; break;
                case 8: angle = 270; break;
                default: return image;
            }

            try
            {
                var rotated = new TransformedBitmap(image, new RotateTransform(angle));
                rotated.Freeze();
                return rotated;
            }
            catch (Exception)
            {
                return image;
            }
        }

        /// <summary>
        /// 读 JPEG 的 EXIF 方向标记（IFD0 的 tag 0x0112）。非 JPEG 或没有该标记时返回 1。
        /// 只扫文件头部的段，不碰图像数据。
        /// </summary>
        private static int ReadJpegOrientation(byte[] data)
        {
            if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return 1;

            int pos = 2;
            while (pos + 4 <= data.Length)
            {
                if (data[pos] != 0xFF) return 1;

                int marker = data[pos + 1];

                // 无长度的标记：SOI、RSTn、TEM
                if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    pos += 2;
                    continue;
                }
                // 到了扫描数据（SOS）就说明元信息已经看完
                if (marker == 0xDA) return 1;

                int length = (data[pos + 2] << 8) | data[pos + 3];
                if (length < 2) return 1;

                // APP1 且以 "Exif\0\0" 开头
                if (marker == 0xE1 && length >= 8
                    && pos + 10 <= data.Length
                    && data[pos + 4] == 'E' && data[pos + 5] == 'x'
                    && data[pos + 6] == 'i' && data[pos + 7] == 'f')
                {
                    int tiff = pos + 10;
                    int orientation = ReadTiffOrientation(data, tiff, pos + 2 + length);
                    if (orientation > 0) return orientation;
                    return 1;
                }

                pos += 2 + length;
            }
            return 1;
        }

        /// <summary>在 TIFF 头 + IFD0 里找 0x0112（方向）；失败返回 0。</summary>
        private static int ReadTiffOrientation(byte[] data, int start, int limit)
        {
            if (start + 8 > data.Length || limit > data.Length) limit = data.Length;
            if (start + 8 > limit) return 0;

            bool littleEndian;
            if (data[start] == 'I' && data[start + 1] == 'I') littleEndian = true;
            else if (data[start] == 'M' && data[start + 1] == 'M') littleEndian = false;
            else return 0;

            if (ReadUInt16(data, start + 2, littleEndian) != 42) return 0;

            long ifdOffset = ReadUInt32(data, start + 4, littleEndian);
            long ifd = start + ifdOffset;
            if (ifd < start || ifd + 2 > limit) return 0;

            int count = ReadUInt16(data, (int)ifd, littleEndian);
            for (int i = 0; i < count; i++)
            {
                int entry = (int)ifd + 2 + i * 12;
                if (entry + 12 > limit) return 0;

                if (ReadUInt16(data, entry, littleEndian) != 0x0112) continue;

                // 方向是 SHORT，值直接存在条目的第 8 个字节起
                return ReadUInt16(data, entry + 8, littleEndian);
            }
            return 0;
        }

        private static int ReadUInt16(byte[] data, int offset, bool littleEndian)
        {
            if (offset + 2 > data.Length) return 0;
            return littleEndian
                ? data[offset] | (data[offset + 1] << 8)
                : (data[offset] << 8) | data[offset + 1];
        }

        private static long ReadUInt32(byte[] data, int offset, bool littleEndian)
        {
            if (offset + 4 > data.Length) return 0;
            return littleEndian
                ? (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24))
                : (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]);
        }
    }
}

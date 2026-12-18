using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

using AdbTools.Common;

namespace AdbTools.AppManagement
{
    /// <summary>
    /// 拆分安装包（.apks / .xapk / .apkm）的解包与清理：
    /// 这些格式本质是「zip 里放多个 APK」，需要先解出 base 与各个 split，再用 install-multiple 安装。
    /// </summary>
    internal static class SplitPackage
    {
        /// <summary>需要解包的扩展名（不区分大小写）。</summary>
        private static readonly string[] Extensions = { ".apks", ".xapk", ".apkm" };

        /// <summary>解包结果：base APK 用于解析名称与图标，其余 split 一起用于安装。</summary>
        internal sealed class Extracted
        {
            /// <summary>用于读取应用名、包名、最低 SDK 与图标的 base APK。</summary>
            public string BaseApkPath { get; set; }

            /// <summary>参与 install-multiple 的全部 APK（含 base）。</summary>
            public string[] ApkPaths { get; set; }

            /// <summary>解包目录，安装结束或窗口关闭时整体删除。</summary>
            public string Directory { get; set; }
        }

        /// <summary>是否为拆分安装包。</summary>
        internal static bool IsSplitPackage(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;

            string extension = Path.GetExtension(path);
            if (string.IsNullOrEmpty(extension)) return false;

            return Extensions.Any(e => string.Equals(e, extension, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 把拆分安装包解到缓存目录：拿到全部 APK，并按「含 base 名字优先、否则最大的一个」选出 base。
        /// 解包失败抛异常，由调用方决定如何提示。
        /// </summary>
        internal static Extracted Extract(string packagePath)
        {
            string workDir = Globals.GetCacheFilePath("split-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDir);
            try
            {
                return ExtractCore(packagePath, workDir);
            }
            catch
            {
                // 压缩包损坏、磁盘写入失败等中途异常也要清掉已解出的半成品
                TryDeleteDirectory(workDir);
                throw;
            }
        }

        private static Extracted ExtractCore(string packagePath, string workDir)
        {
            List<string> extracted = new List<string>();
            string basePath = null;
            long baseSize = -1;
            bool hasUniversal = false;

            using (ZipArchive archive = ZipFile.OpenRead(packagePath))
            {
                List<ZipArchiveEntry> candidates = archive.Entries
                    .Where(entry => entry.Length > 0 && IsWantedEntry(entry.FullName))
                    .ToList();

                // .apks 里若带 universal.apk，只装它即可，避免 split 与设备不匹配
                ZipArchiveEntry universal = candidates.FirstOrDefault(entry =>
                    string.Equals(Path.GetFileNameWithoutExtension(entry.FullName), "universal",
                        StringComparison.OrdinalIgnoreCase));
                if (universal != null)
                {
                    candidates = new List<ZipArchiveEntry> { universal };
                    hasUniversal = true;
                }
                else
                {
                    // standalones / instant / asset-slices 是替代方案，不能和 splits 一起安装
                    List<ZipArchiveEntry> splits = candidates
                        .Where(entry => entry.FullName.StartsWith("splits/", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (splits.Count > 0)
                    {
                        candidates = splits;
                    }
                }

                if (candidates.Count == 0)
                {
                    TryDeleteDirectory(workDir);
                    throw new InvalidOperationException("安装包里没有找到 APK 文件");
                }

                int index = 0;
                foreach (ZipArchiveEntry entry in candidates)
                {
                    index++;
                    string name = "split-" + index.ToString("D2") + ".apk";
                    string target = Path.Combine(workDir, name);
                    entry.ExtractToFile(target, true);
                    extracted.Add(target);

                    if (hasUniversal)
                    {
                        basePath = target;
                        continue;
                    }

                    string entryName = Path.GetFileNameWithoutExtension(entry.FullName) ?? string.Empty;
                    if (entryName.StartsWith("base", StringComparison.OrdinalIgnoreCase))
                    {
                        // base-master / base 优先于其它含 base 的条目
                        if (basePath == null
                            || entryName.IndexOf("master", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            basePath = target;
                            baseSize = entry.Length;
                        }
                    }
                    else if (basePath == null && entry.Length > baseSize)
                    {
                        baseSize = entry.Length;
                        basePath = target;
                    }
                }
            }

            if (basePath == null)
            {
                // 没有 base 命名的条目时用最大的一个兜底
                basePath = extracted
                    .OrderByDescending(path => new FileInfo(path).Length)
                    .First();
            }

            return new Extracted
            {
                BaseApkPath = basePath,
                ApkPaths = extracted.ToArray(),
                Directory = workDir
            };
        }

        /// <summary>只解 APK，且跳过 obb / 资源包这类非安装内容。</summary>
        private static bool IsWantedEntry(string fullName)
        {
            if (!fullName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) return false;

            string lower = fullName.ToLowerInvariant();
            if (lower.StartsWith("obb/") || lower.Contains("/obb/")) return false;
            if (lower.StartsWith("asset-slices/")) return false;
            if (lower.StartsWith("instant/")) return false;

            return true;
        }

        /// <summary>删除解包目录；失败时留给启动时的缓存清理。</summary>
        internal static void Cleanup(string directory)
        {
            TryDeleteDirectory(directory);
        }

        private static void TryDeleteDirectory(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) return;

            // 只删缓存目录下的临时解包结果，避免误删用户文件
            string cacheRoot = Globals.CacheDirectory.TrimEnd(Path.DirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (!directory.StartsWith(cacheRoot, StringComparison.OrdinalIgnoreCase)) return;

            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
            catch
            {
                // 被占用时跳过
            }
        }
    }
}

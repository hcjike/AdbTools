using AdbTools.bean;
using AdbTools.Common;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;

using AdbTools.Windows;

namespace AdbTools.AccessInterface
{

    public delegate void UpdateInfo(GithubReleases githubReleases);

    /// <summary>
    /// 网络请求
    /// </summary>
    public static class RequestJson
    {
        // 更新相关地址统一以 code.hcjike.com（自建 Gitea 镜像站）为准
        public const string SiteRoot = @"https://code.hcjike.com";
        public const string ReleasesApiUrl = SiteRoot + @"/api/v1/repos/hcjike/AdbTools/releases";
        // 发布页面地址（用于在浏览器查看指定版本的更新说明与附件）
        public const string ReleasesPageUrl = SiteRoot + @"/hcjike/AdbTools/releases";

        // GitHub 官方仓库：REST API 的 Releases 结构与 Gitea 一致（字段名大小写不同），
        // 作为「更新源」的可选项，镜像站不可用时切换过来
        public const string GithubSiteRoot = @"https://github.com/hcjike/AdbTools";
        public const string GithubReleasesApiUrl = @"https://api.github.com/repos/hcjike/AdbTools/releases";
        public const string GithubReleasesPageUrl = GithubSiteRoot + @"/releases";

        // 升级改为下载 Releases 中的安装程序附件（单文件 exe 安装器）
        // 兼容附件名带版本号（如 AdbToolsInstaller-1.5.2.exe）与旧的无版本名（AdbToolsInstaller.exe）
        public const string UpdateFilePrefix = "AdbToolsInstaller";

        // 安装程序的静默开关：与主程序的开机静默参数同一写法（--silent），
        // 全程不显示窗口，安装(升级)完成后自动打开主程序
        public const string SilentInstallArgument = "--silent";
        private static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer();

        /// <summary>
        /// 判断发布附件是否为安装程序：文件名以 AdbToolsInstaller 开头且以 .exe 结尾
        /// </summary>
        public static bool IsInstallerAsset(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }
            return name.StartsWith(UpdateFilePrefix, StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 获取指定版本（tag）的发布页面地址：Gitea 源走镜像站，GitHub 源走官方仓库
        /// </summary>
        public static string GetReleasePageUrl(string tagName)
        {
            string pageRoot = Globals.AppSettings.IS_GITHUB_UPDATE_SOURCE
                ? GithubReleasesPageUrl
                : ReleasesPageUrl;
            if (string.IsNullOrWhiteSpace(tagName))
            {
                return pageRoot;
            }
            return pageRoot + "/tag/" + Uri.EscapeDataString(tagName.Trim());
        }

        /// <summary>
        /// 下载地址：Gitea 源统一以 code.hcjike.com 为准（接口若返回 GitHub 域名则替换为镜像站）；
        /// 选了 GitHub 源就保持官方地址，不再改写到镜像站
        /// </summary>
        public static string GetDownloadUrl(string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                return url;
            }
            if (Globals.AppSettings.IS_GITHUB_UPDATE_SOURCE)
            {
                return url;
            }
            if (url.StartsWith(GithubSiteRoot, StringComparison.OrdinalIgnoreCase))
            {
                return SiteRoot + "/hcjike/AdbTools" + url.Substring(GithubSiteRoot.Length);
            }
            return url;
        }

        /// <summary>
        /// 检查更新，发现新版本时显示更新图标
        /// </summary>
        public static void UpdateCheck(MainWindow mainWindow, Image updateVersion)
        {
            UpdateCheck(mainWindow, githubReleases =>
            {
                updateVersion.Visibility = Visibility.Visible;
                updateVersion.Tag = githubReleases;
            });
        }

        /// <summary>
        /// 检查更新（异步），发现新版本时在主窗口线程回调action
        /// </summary>
        public static void UpdateCheck(MainWindow mainWindow, UpdateInfo action)
        {
            Thread thread = new Thread(() =>
            {
                GithubReleases githubReleases = Request();
                if (githubReleases == null || IsLatestVersion(githubReleases.tag_name))
                {
                    return;
                }
                if (githubReleases.Assets == null
                    || !githubReleases.Assets.Any(a => IsInstallerAsset(a.Name)))
                {
                    // 没有可供更新的安装包
                    return;
                }

                mainWindow.Dispatcher.Invoke(new Action(() =>
                {
                    action?.Invoke(githubReleases);
                }));
            })
            {
                IsBackground = true
            };
            thread.Start();
        }

        /// <summary>
        /// 检查更新（异步，结果必定回调）：有新版本走 onNewVersion，
        /// 已是最新版本或检查失败走 onNoUpdate——参数为 null 表示确实已是最新版本，
        /// 非空表示检查失败或该版本无法自动更新（原因文案）。
        /// </summary>
        public static void UpdateCheck(MainWindow mainWindow, Action<GithubReleases> onNewVersion,
            Action<string> onNoUpdate)
        {
            Thread thread = new Thread(() =>
            {
                // 记住本次请求用的源：失败提示要建议切到另一个源，而不是当前这个
                bool github = Globals.AppSettings.IS_GITHUB_UPDATE_SOURCE;
                GithubReleases releases = Request(out string failure);

                if (releases != null && !IsLatestVersion(releases.tag_name))
                {
                    bool hasInstaller = releases.Assets != null
                        && releases.Assets.Any(a => IsInstallerAsset(a.Name));
                    string message = hasInstaller ? null : L.Get("S0962");
                    Dispatch(mainWindow, () =>
                    {
                        if (hasInstaller)
                        {
                            onNewVersion?.Invoke(releases);
                        }
                        else
                        {
                            onNoUpdate?.Invoke(message);
                        }
                    });
                    return;
                }

                // releases 为空时失败原因一定已经填好；此时给出具体描述并建议换源，
                // 不要笼统提示“无更新”或只让用户检查网络
                string failureMessage = string.IsNullOrEmpty(failure) ? null : BuildFailureMessage(failure, github);
                Dispatch(mainWindow, () => onNoUpdate?.Invoke(failureMessage));
            })
            {
                IsBackground = true
            };
            thread.Start();
        }

        /// <summary>窗口已关闭时回调无处可去，直接丢弃，避免后台线程抛异常。</summary>
        private static void Dispatch(MainWindow mainWindow, Action action)
        {
            if (mainWindow == null || action == null)
            {
                return;
            }
            try
            {
                mainWindow.Dispatcher.Invoke(action);
            }
            catch (Exception)
            {
                // 窗口已销毁，忽略
            }
        }

        /// <summary>
        /// 判断版本号是否已是当前版本（兼容 “V1.2.3” 与 “1.2.3” 写法）
        /// </summary>
        private static bool IsLatestVersion(string tagName)
        {
            string latest = tagName?.Trim().TrimStart('v', 'V');
            return string.IsNullOrEmpty(latest)
                || App.Version.Equals(latest, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 请求发布列表：按全局配置的「更新源」选择 Gitea 镜像站或 GitHub 官方仓库，
        /// 返回最新的一条正式发布（跳过草稿与预发布）。
        /// 失败时返回 null，并用 failure 给出具体原因（网络、HTTP 状态、返回内容异常等），
        /// 而不是让上层笼统地提示“没有更新”。
        /// </summary>
        public static GithubReleases Request(out string failure)
        {
            failure = null;
            bool github = Globals.AppSettings.IS_GITHUB_UPDATE_SOURCE;
            string source = github ? "GitHub" : L.Get("S0963");
            string text;

            try
            {
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(
                    github ? GithubReleasesApiUrl : ReleasesApiUrl);
                request.UserAgent = github
                    ? "AdbTools/" + App.Version
                    : "User-Agent:Mozilla/5.0 (Windows NT 5.1) AppleWebKit/535.1 (KHTML, like Gecko) Chrome/14.0.835.202 Safari/535.1";
                if (github)
                {
                    // GitHub REST API 要求带上 Accept 版本头；公开仓库匿名可读，受速率限制
                    request.Accept = "application/vnd.github+json";
                }
                request.ContentType = "application/x-www-form-urlencoded";
                request.Credentials = CredentialCache.DefaultCredentials;
                request.Method = "GET";
                request.Proxy = null;
                request.Timeout = 60000;

                using (WebResponse response = request.GetResponse())
                using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    text = reader.ReadToEnd();
                }
            }
            catch (Exception ex)
            {
                failure = DescribeRequestFailure(ex, source);
                return null;
            }

            List<GithubReleases> releases;
            try
            {
                releases = Serializer.Deserialize<List<GithubReleases>>(text);
            }
            catch (Exception)
            {
                // 镜像站限流页、代理登录页、运营商错误页都会落到这里：返回的不是 JSON 数组
                failure = SourceName(source) + L.Get("S0964");
                return null;
            }

            GithubReleases latest = releases?
                .Where(r => !r.Draft && !r.Prerelease)
                .OrderByDescending(r => r.Id)
                .FirstOrDefault();
            if (latest == null)
            {
                failure = SourceName(source) + L.Get("S0965");
            }
            return latest;
        }

        /// <summary>不关心失败原因时使用的简化入口。</summary>
        public static GithubReleases Request()
        {
            return Request(out _);
        }

        /// <summary>
        /// 把检查更新的失败原因拼成给用户看的文案，并建议切换到另一个更新源
        /// （githubSource 是本次请求实际用的源，不在方法里重读全局配置）
        /// </summary>
        private static string BuildFailureMessage(string reason, bool githubSource)
        {
            string other = githubSource ? L.Get("S0963") : "GitHub";
            // 原因文案各分支结尾不统一（有的自带括号或标点），这里统一补一个句号，避免出现“。。”
            string detail = string.IsNullOrEmpty(reason) ? L.Get("S0753") : reason.Trim();
            if (!detail.EndsWith("。", StringComparison.Ordinal)
                && !detail.EndsWith("！", StringComparison.Ordinal)
                && !detail.EndsWith("？", StringComparison.Ordinal)
                && !detail.EndsWith(".", StringComparison.Ordinal))
            {
                detail += "。";
            }
            return L.Get("S0966") + detail + "\r\n\r\n"
                + L.Get("S0967")
                + SourceName(other) + L.Get("S0968");
        }

        /// <summary>
        /// 源名夹在中文句子中间时的写法：纯英文源名（GitHub）与汉字相邻时补一格空格，
        /// 本身已含中文的源名（Gitea 镜像站）直接相连，避免出现“镜像站 的域名”这种多余空格
        /// </summary>
        private static string SourceName(string source)
        {
            if (string.IsNullOrEmpty(source))
            {
                return "";
            }
            string name = source.Trim();
            bool asciiStart = name[0] <= 127;
            bool asciiEnd = name[name.Length - 1] <= 127;
            return (asciiStart ? " " : "") + name + (asciiEnd ? " " : "");
        }

        /// <summary>把网络异常翻译成具体原因（带当前更新源名称），避免只提示“检查网络”。</summary>
        private static string DescribeRequestFailure(Exception ex, string source)
        {
            WebException web = ex as WebException;
            if (web != null)
            {
                HttpWebResponse response = web.Response as HttpWebResponse;
                if (response != null)
                {
                    int code = (int)response.StatusCode;
                    if (code == 401 || code == 403)
                    {
                        return SourceName(source) + L.Get("S0969") + " " + code
                            + L.Get("S0970");
                    }
                    if (code == 404)
                    {
                        return SourceName(source) + L.Get("S0971");
                    }
                    if (code == 429)
                    {
                        return SourceName(source) + L.Get("S0972");
                    }
                    if (code >= 500)
                    {
                        return SourceName(source) + L.Get("S0973") + " " + code + "）";
                    }
                    return SourceName(source) + L.Get("S0974") + " " + code;
                }

                switch (web.Status)
                {
                    case WebExceptionStatus.Timeout:
                        return L.Get("S0561") + SourceName(source) + L.Get("S0322");
                    case WebExceptionStatus.NameResolutionFailure:
                        return L.Get("S0975") + SourceName(source) + L.Get("S0976");
                    case WebExceptionStatus.ProxyNameResolutionFailure:
                        return L.Get("S0977");
                    case WebExceptionStatus.ConnectFailure:
                        // 后接全角逗号，源名右侧不补空格，避免“GitHub ，”这种排版
                        return L.Get("S0978") + SourceName(source).TrimEnd() + L.Get("S0979");
                    case WebExceptionStatus.TrustFailure:
                    case WebExceptionStatus.SecureChannelFailure:
                        return L.Get("S0980") + SourceName(source) + L.Get("S0981");
                    case WebExceptionStatus.ReceiveFailure:
                    case WebExceptionStatus.KeepAliveFailure:
                        return L.Get("S0982") + SourceName(source) + L.Get("S0983");
                    case WebExceptionStatus.SendFailure:
                        return L.Get("S0984") + SourceName(source) + L.Get("S0985");
                }

                return L.Get("S0986") + SourceName(source) + L.Get("S0987") + web.Status + "）";
            }

            if (ex is UriFormatException || ex is NotSupportedException)
            {
                return L.Get("S0988");
            }

            return L.Get("S0986") + SourceName(source) + L.Get("S0989") + ex.Message + "）";
        }

    }
}

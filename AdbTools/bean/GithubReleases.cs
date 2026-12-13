using System.Collections.Generic;

namespace AdbTools.bean
{
    public class GithubReleases
    {
        public long Id { get; set; }

        /// <summary>
        /// 发布的名称
        /// </summary>
        public string tag_name { get; set; }

        /// <summary>
        /// 上传构件
        /// </summary>
        public List<GithubReleasesAssets> Assets { get; set; }

        /// <summary>
        /// 发布的说明，Markdown
        /// </summary>
        public string Body { get; set; }

        public string created_at { get; set; }

        /// <summary>
        /// 是否为预发布：Gitea 与 GitHub 都有该字段，检查更新时跳过，避免把测试版推给用户
        /// </summary>
        public bool Prerelease { get; set; }

        /// <summary>
        /// 是否为草稿：与预发布一起跳过
        /// </summary>
        public bool Draft { get; set; }

    }
}

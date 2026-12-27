using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace AdbTools.AppManagement
{
    /// <summary>一个 APK 的签名证书信息。</summary>
    public sealed class ApkCertificateInfo
    {
        /// <summary>证书 MD5 指纹（32 位小写十六进制、无冒号），微信开放平台/微信支付后台要求的「应用签名」。</summary>
        public string Md5Compact { get; set; }

        /// <summary>证书 MD5 指纹（大写带冒号，keytool 风格）。</summary>
        public string Md5 { get; set; }

        /// <summary>证书 SHA1 指纹（大写带冒号）。</summary>
        public string Sha1 { get; set; }

        /// <summary>证书 SHA256 指纹（大写带冒号）。</summary>
        public string Sha256 { get; set; }

        /// <summary>证书主题（签名者）。</summary>
        public string Subject { get; set; }

        /// <summary>证书颁发者。</summary>
        public string Issuer { get; set; }

        /// <summary>有效期起始（本地时间）。</summary>
        public string ValidFrom { get; set; }

        /// <summary>有效期截止（本地时间）。</summary>
        public string ValidTo { get; set; }

        /// <summary>证书序列号。</summary>
        public string SerialNumber { get; set; }

        /// <summary>证书签名算法。</summary>
        public string SignatureAlgorithm { get; set; }

        /// <summary>公钥算法与长度。</summary>
        public string PublicKey { get; set; }

        /// <summary>签名方案，如 v1、v2、v3。</summary>
        public string Schemes { get; set; }

        /// <summary>证书数量（多证书时展示第一张，这里记录总数）。</summary>
        public int CertificateCount { get; set; }
    }

    /// <summary>
    /// 纯托管读取 APK 的签名证书（无需 apksigner/keytool/openssl）：
    /// 优先解析 APK Signature Scheme v2/v3 的 Signing Block，回退 v1 的 META-INF/*.RSA/.DSA/.EC（PKCS#7）。
    /// </summary>
    public static class ApkSignatureReader
    {
        private const ulong V2BlockId = 0x7109871aUL;
        private const ulong V3BlockId = 0xf05368c0UL;
        private static readonly byte[] ApkSigBlockMagic = Encoding.ASCII.GetBytes("APK Sig Block 42");

        /// <summary>从本地 APK 文件读取签名证书信息；失败时返回 null。</summary>
        public static ApkCertificateInfo Read(string apkPath)
        {
            if (string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath)) return null;

            try
            {
                byte[] data = File.ReadAllBytes(apkPath);
                List<X509Certificate2> certs = new List<X509Certificate2>();
                HashSet<string> schemes = new HashSet<string>(StringComparer.Ordinal);

                ReadV2V3(data, certs, schemes);
                if (certs.Count == 0)
                {
                    ReadV1(apkPath, certs, schemes);
                }

                if (certs.Count == 0) return null;
                return Describe(certs, schemes);
            }
            catch
            {
                return null;
            }
        }

        private static void ReadV2V3(byte[] data, List<X509Certificate2> certs, HashSet<string> schemes)
        {
            long eocd = FindEocd(data);
            if (eocd < 0) return;

            // EOCD: 偏移 16 为 central directory 起始偏移；APK Signing Block 紧挨其之前
            long cdOffset = ReadUInt32(data, eocd + 16);
            if (cdOffset > data.Length || cdOffset < ApkSigBlockMagic.Length + 24) return;

            // Signing Block 末尾是固定 magic，紧邻 central directory
            long magicPos = cdOffset - ApkSigBlockMagic.Length;
            for (int i = 0; i < ApkSigBlockMagic.Length; i++)
            {
                if (data[magicPos + i] != ApkSigBlockMagic[i]) return;
            }

            // 结构：[size:8][pairs...][size:8][magic:16]，首尾 size 相等，值为从首 size 起到 magic 前的字节数
            long sizePos = magicPos - 8;
            ulong blockSize = ReadUInt64(data, sizePos);
            if (blockSize < 24 || blockSize > (ulong)(sizePos + 8)) return;

            long firstSizePos = sizePos + 8 - (long)blockSize;
            if (firstSizePos < 0 || ReadUInt64(data, firstSizePos) != blockSize) return;

            long pairsStart = firstSizePos + 8;
            long pairsEnd = sizePos;

            long pos = pairsStart;
            while (pos + 12 <= pairsEnd)
            {
                ulong pairLen = ReadUInt64(data, pos);
                if (pairLen < 4 || pos + 8 + (long)pairLen > pairsEnd) break;

                ulong id = ReadUInt32(data, pos + 8);
                long valueStart = pos + 12;
                long valueLen = (long)pairLen - 4;

                if (id == V2BlockId || id == V3BlockId)
                {
                    schemes.Add(id == V2BlockId ? "v2" : "v3");
                    List<X509Certificate2> found = ParseSigningBlockCertificates(data, valueStart, valueStart + valueLen);
                    certs.AddRange(found);
                }

                pos += 8 + (long)pairLen;
            }
        }

        /// <summary>
        /// 解析 v2/v3 block 的 value：外层为带 4 字节长度前缀的 signers 序列，
        /// 每个 signer 内先是以 4 字节长度前缀的 signed data，signed data 中依次是
        /// digests、certificates、additional attributes 等带长度前缀的序列。
        /// </summary>
        private static List<X509Certificate2> ParseSigningBlockCertificates(byte[] data, long start, long end)
        {
            List<X509Certificate2> result = new List<X509Certificate2>();
            long pos = start;

            // signers 是一个长度前缀字节序列（长度不含自身 4 字节）
            if (!TryReadLen(data, ref pos, end, out long signersLen)) return result;
            long signersEnd = pos + signersLen;
            if (signersEnd > end) return result;

            while (pos + 4 <= signersEnd)
            {
                if (!TryReadLen(data, ref pos, signersEnd, out long signerLen)) break;
                long signerEnd = pos + signerLen;
                if (signerEnd > signersEnd) break;

                // signer 第一项是 signed data
                if (!TryReadLen(data, ref pos, signerEnd, out long signedDataLen)) break;
                long signedDataEnd = pos + signedDataLen;
                if (signedDataEnd > signerEnd) break;

                // signed data 第一项是 digests（长度前缀序列）
                if (!TryReadLen(data, ref pos, signedDataEnd, out long digestsLen)) break;
                pos += digestsLen;
                if (pos > signedDataEnd) break;

                // 第二项即 certificates（长度前缀的证书 DER 序列）
                if (!TryReadLen(data, ref pos, signedDataEnd, out long certsLen)) break;
                long certsEnd = pos + certsLen;
                if (certsEnd > signedDataEnd) break;

                while (pos + 4 <= certsEnd)
                {
                    if (!TryReadLen(data, ref pos, certsEnd, out long certLen)) break;
                    if (certLen <= 0 || pos + certLen > certsEnd) break;

                    byte[] der = new byte[certLen];
                    Buffer.BlockCopy(data, (int)pos, der, 0, (int)certLen);
                    pos += certLen;

                    try { result.Add(new X509Certificate2(der)); } catch { }
                }

                if (result.Count > 0) return result;
            }

            return result;
        }

        private static void ReadV1(string apkPath, List<X509Certificate2> certs, HashSet<string> schemes)
        {
            try
            {
                using (ZipArchive zip = ZipFile.OpenRead(apkPath))
                {
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        string name = entry.FullName;
                        if (!name.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase) ||
                            name.IndexOf('/', 9) >= 0) continue;

                        string ext = Path.GetExtension(name);
                        if (!ext.Equals(".RSA", StringComparison.OrdinalIgnoreCase) &&
                            !ext.Equals(".DSA", StringComparison.OrdinalIgnoreCase) &&
                            !ext.Equals(".EC", StringComparison.OrdinalIgnoreCase)) continue;

                        using (Stream stream = entry.Open())
                        using (MemoryStream ms = new MemoryStream())
                        {
                            stream.CopyTo(ms);
                            SignedCms cms = new SignedCms();
                            cms.Decode(ms.ToArray());
                            foreach (X509Certificate2 cert in cms.Certificates)
                            {
                                certs.Add(new X509Certificate2(cert.RawData));
                            }
                        }
                    }
                }

                if (certs.Count > 0) schemes.Add("v1");
            }
            catch
            {
                // 读取失败不抛出，返回已有证书
            }
        }

        private static ApkCertificateInfo Describe(List<X509Certificate2> certs, HashSet<string> schemes)
        {
            X509Certificate2 cert = certs[0];
            byte[] raw = cert.RawData;

            string md5Compact = ToHex(MD5.Create().ComputeHash(raw)).Replace("-", "").ToLowerInvariant();
            string md5 = ToHex(MD5.Create().ComputeHash(raw));
            string sha1 = ToHex(SHA1.Create().ComputeHash(raw));
            string sha256 = ToHex(SHA256.Create().ComputeHash(raw));

            return new ApkCertificateInfo
            {
                Md5Compact = md5Compact,
                Md5 = md5,
                Sha1 = sha1,
                Sha256 = sha256,
                Subject = SimplifyName(cert.Subject),
                Issuer = SimplifyName(cert.Issuer),
                ValidFrom = cert.NotBefore.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                ValidTo = cert.NotAfter.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                SerialNumber = cert.SerialNumber,
                SignatureAlgorithm = cert.SignatureAlgorithm.FriendlyName ?? cert.SignatureAlgorithm.Value,
                PublicKey = DescribePublicKey(cert),
                Schemes = string.Join(" / ", schemes.OrderBy(s => s, StringComparer.Ordinal)),
                CertificateCount = certs.Count
            };
        }

        private static string DescribePublicKey(X509Certificate2 cert)
        {
            try
            {
                using (RSA rsa = cert.GetRSAPublicKey())
                {
                    if (rsa != null) return "RSA " + rsa.KeySize;
                }
            }
            catch { }

            try
            {
                using (ECDsa ec = cert.GetECDsaPublicKey())
                {
                    if (ec != null) return "ECDSA " + ec.KeySize;
                }
            }
            catch { }

            return cert.PublicKey == null ? "" : cert.PublicKey.Oid.FriendlyName ?? "";
        }

        private static string SimplifyName(string dn)
        {
            if (string.IsNullOrWhiteSpace(dn)) return "";
            // X500 名称转为单行 key=value，用逗号分隔；保留原始完整串信息量过大
            return dn.Replace("\r", " ").Replace("\n", " ");
        }

        private static string ToHex(byte[] bytes)
        {
            return BitConverter.ToString(bytes);
        }

        private static bool TryReadLen(byte[] data, ref long pos, long limit, out long length)
        {
            length = 0;
            if (pos + 4 > limit) return false;
            length = ReadUInt32(data, pos);
            pos += 4;
            return true;
        }

        private static long FindEocd(byte[] data)
        {
            int min = Math.Max(0, data.Length - 65557);
            for (int i = data.Length - 22; i >= min; i--)
            {
                if (data[i] == 0x50 && data[i + 1] == 0x4b && data[i + 2] == 0x05 && data[i + 3] == 0x06)
                {
                    // 校验注释长度是否吻合文件尾
                    int commentLen = (int)ReadUInt16(data, i + 20);
                    if (i + 22 + commentLen <= data.Length) return i;
                }
            }
            return -1;
        }

        private static uint ReadUInt16(byte[] data, long pos)
        {
            return (uint)(data[pos] | (data[pos + 1] << 8));
        }

        private static uint ReadUInt32(byte[] data, long pos)
        {
            return (uint)(data[pos] | (data[pos + 1] << 8) | (data[pos + 2] << 16) | (data[pos + 3] << 24));
        }

        private static ulong ReadUInt64(byte[] data, long pos)
        {
            return ReadUInt32(data, pos) | ((ulong)ReadUInt32(data, pos + 4) << 32);
        }
    }
}

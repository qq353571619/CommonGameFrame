#nullable enable

using System;
using System.IO;

namespace Frame.Core
{
    /// <summary>
    /// 热更包完整性校验。加载任何程序集之前必须跑一遍，防止半包、损坏包、被篡改的包进入进程。
    /// </summary>
    /// <remarks>
    /// 只做 SHA-256 比对，不做签名验证。也就是说它能发现「传输损坏」和「意外改动」，
    /// 但挡不住有意的恶意替换——需要安全级防篡改时必须在包外再加一层签名校验。
    /// </remarks>
    public static class HotUpdatePackageVerifier
    {
        /// <summary>校验清单中列出的全部文件是否存在且哈希一致。</summary>
        /// <param name="manifest">包清单。</param>
        /// <param name="packageDirectory">包所在目录。</param>
        /// <exception cref="FileNotFoundException">文件缺失。</exception>
        /// <exception cref="InvalidDataException">哈希不一致。</exception>
        public static void Verify(HotUpdateManifest manifest, string packageDirectory)
        {
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));
            if (string.IsNullOrWhiteSpace(packageDirectory))
                throw new ArgumentNullException(nameof(packageDirectory));

            // 元数据程序集必须和业务程序集一起校验：缺了元数据，泛型代码会在运行期才炸，
            // 那时候已经很难归因了。
            foreach (var metadata in manifest.Metadata)
                VerifyFile(packageDirectory, metadata.FileName, metadata.Sha256, metadata.AssemblyName);
            foreach (var assembly in manifest.Assemblies)
                VerifyFile(packageDirectory, assembly.FileName, assembly.Sha256, assembly.AssemblyName);
        }

        /// <summary>校验单个文件的存在性与哈希。</summary>
        /// <param name="packageDirectory">包根目录。</param>
        /// <param name="fileName">相对文件名；解析时会做路径越界防护。</param>
        /// <param name="expectedHash">清单中记录的 SHA-256。</param>
        /// <param name="assemblyName">程序集名，仅用于报错定位。</param>
        private static void VerifyFile(string packageDirectory, string fileName, string expectedHash, string assemblyName)
        {
            // 统一走路径解析：它会拒绝 ../ 之类的越界文件名，避免校验被绕到包外文件上。
            var path = HotUpdatePackagePaths.ResolvePackageFile(packageDirectory, fileName);

            // 先判存在：文件缺失比哈希不符更好定位（通常是打包漏了）。
            if (!File.Exists(path))
                throw new FileNotFoundException($"Hot update file for assembly '{assemblyName}' was not found.", path);

            var actualHash = HotUpdatePackagePaths.ComputeSha256(path);

            // 忽略大小写比较：清单可能来自不同工具链，十六进制大小写不统一。
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA256 verification failed for hot update assembly '{assemblyName}'.");
        }
    }
}

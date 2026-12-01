#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Frame.Editor
{
    /// <summary>
    /// 构建产物校验清单生成器。为输出文件（或输出目录）生成 <c>.sha256</c> 旁挂文件。
    /// </summary>
    /// <remarks>
    /// 存在的意义是「可验证的交付物」：包体一旦生成，后续任何分发、上传、拷贝环节都可能
    /// 悄悄改变字节（例如某些网盘会重写可执行文件的签名区）。留下哈希清单后，
    /// 发布环节只要重算一次就能确认手上这份与 CI 产出的那份完全一致。
    /// <para>
    /// 格式刻意采用 <c>sha256sum</c> 的通用格式（小写十六进制 + 两个空格 + 相对路径），
    /// 这样在任何平台上都能用系统自带的 <c>sha256sum -c</c> 直接校验，无需额外工具。
    /// </para>
    /// <para>
    /// 纯 Editor 工具：不参与任何运行期逻辑，也不注册 AssetDatabase 资产（<c>.sha256</c>
    /// 后缀不在 Unity 的资产识别范围内，不会产生 .meta）。
    /// </para>
    /// </remarks>
    public static class BuildArtifactChecksum
    {
        /// <summary>
        /// 为构建产物生成校验清单。传入文件则只算该文件，传入目录则递归算出全部文件。
        /// </summary>
        /// <param name="outputPath">构建产物路径：可以是单个文件（如 exe/apk），也可以是整个输出目录。</param>
        /// <exception cref="ArgumentException">路径为空或全是空白。</exception>
        /// <exception cref="InvalidOperationException">路径既不是文件也不是目录——通常是构建根本没产出东西。</exception>
        /// <remarks>
        /// 清单固定写在 <c>outputPath + ".sha256"</c>，与产物并排存放，方便随产物一起打包发布。
        /// </remarks>
        public static void Write(string outputPath)
        {
            // 先卡住空路径。这里不能容忍「默认当前目录」这种隐式行为，
            // 否则一次拼错路径就会把清单写到工程根目录去。
            if (string.IsNullOrWhiteSpace(outputPath))
                throw new ArgumentException("A build artifact path is required.", nameof(outputPath));

            // 单文件场景（最常见：一个 exe、一个 apk、一个 aab）。
            if (File.Exists(outputPath))
            {
                WriteFileChecksum(outputPath);
                return;
            }
            // 既不是文件也不是目录：说明构建失败或路径算错了，
            // 此时静默成功会让人误以为「校验清单已生成」，必须显式失败。
            if (!Directory.Exists(outputPath))
                throw new InvalidOperationException($"Build artifact does not exist: {outputPath}");

            // 目录场景：先转绝对路径，Path.GetRelativePath 需要两侧同为绝对或同为相对。
            var root = Path.GetFullPath(outputPath);

            // 排序是刚需而非洁癖：目录枚举顺序由文件系统决定，不排序的话
            // 同样的产物在不同机器上会生成内容不同的清单，diff 永远不干净。
            // 用 Ordinal 而不是文化相关比较，避免区域设置影响排序。
            var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();

            // 用 StringBuilder 累积：大目录可能有上千个文件，逐行拼接字符串会产生大量临时对象。
            var manifest = new StringBuilder();
            foreach (var file in files)
            {
                // 清单内一律使用正斜杠：Windows 构建出的清单也要能在 Linux/macOS 上被消费。
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');

                // 「哈希 + 两个空格 + 路径 + 换行」是 sha256sum 的既定格式，
                // 两个空格是关键：单空格会被解析为「文本模式」标记。
                manifest.Append(ComputeHash(file)).Append("  ").Append(relative).Append('\n');
            }

            // UTF8Encoding(false) 显式关闭 BOM：带 BOM 的文件第一行开头会多出三个字节，
            // 导致 sha256sum 把 BOM 当成哈希的一部分而解析失败。
            File.WriteAllText(outputPath + ".sha256", manifest.ToString(), new UTF8Encoding(false));
        }

        /// <summary>单个文件的校验清单：一行，文件名不带任何目录成分。</summary>
        /// <param name="outputPath">已存在的文件路径。</param>
        /// <remarks>
        /// 与目录版本的差别只在「记录的是文件名而不是相对路径」——单文件产物通常会被
        /// 改名后分发，用裸文件名能让清单在改名场景下依然可读。
        /// </remarks>
        private static void WriteFileChecksum(string outputPath)
        {
            var manifest = $"{ComputeHash(outputPath)}  {Path.GetFileName(outputPath)}\n";
            File.WriteAllText(outputPath + ".sha256", manifest, new UTF8Encoding(false));
        }

        /// <summary>流式计算文件的 SHA-256，返回不带分隔符的小写十六进制串。</summary>
        /// <param name="path">待计算的文件路径。</param>
        /// <returns>64 个字符的十六进制哈希。</returns>
        /// <remarks>
        /// 采用流式读取而非 <c>File.ReadAllBytes</c>：安装包动辄几百 MB，
        /// 整块读入会在 CI 机器上直接触发大对象堆分配甚至 OOM。
        /// <para>
        /// <see cref="BitConverter.ToString(byte[])"/> 产出的是 <c>AA-BB-CC</c> 形式（大写带横线），
        /// 因此必须去掉横线并转小写，才能和 <c>sha256sum</c> 的输出对齐。
        /// </para>
        /// </remarks>
        private static string ComputeHash(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty).ToLowerInvariant();
        }
    }
}

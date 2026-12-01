#nullable enable

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;
using Unity.Profiling;

namespace Frame.Performance
{
    /// <summary>
    /// 把性能快照写成 JSON 文件的报告器。默认写入 <c>persistentDataPath/PerformanceReports</c>。
    /// </summary>
    /// <remarks>
    /// 采用「先写临时文件、再改名/替换」的两步落盘，避免进程在写入中途被杀后留下半截 JSON。
    /// 文件名带 UTC 时间戳与 GUID，既便于按时间排序，也保证并发或同秒多次采集不会互相覆盖。
    /// </remarks>
    public sealed class JsonPerformanceReporter : IHotUpdatePerformanceReporter
    {
        /// <summary>报告输出目录。</summary>
        public string ReportDirectory { get; }

        /// <summary>创建报告器并确保输出目录存在。</summary>
        /// <param name="reportDirectory">自定义目录；为 null 时使用 persistentDataPath 下的默认目录。</param>
        public JsonPerformanceReporter(string? reportDirectory = null)
        {
            ReportDirectory = reportDirectory ?? Path.Combine(Application.persistentDataPath, "PerformanceReports");

            // 提前建目录：保存时不再需要判断，失败也能在构造期就暴露权限问题。
            Directory.CreateDirectory(ReportDirectory);
        }

        /// <summary>保存普通性能快照，转发到泛型实现。</summary>
        /// <param name="snapshot">要保存的快照。</param>
        /// <param name="reportName">报告名前缀。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>实际写入的文件路径。</returns>
        public Task<string> SaveAsync(PerformanceSnapshot snapshot, string reportName, CancellationToken cancellationToken = default)
            => SaveAsync<PerformanceSnapshot>(snapshot, reportName, cancellationToken);

        /// <summary>保存热更新性能快照，转发到泛型实现。</summary>
        /// <param name="snapshot">要保存的快照。</param>
        /// <param name="reportName">报告名前缀。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>实际写入的文件路径。</returns>
        public Task<string> SaveAsync(HotUpdatePerformanceSnapshot snapshot, string reportName, CancellationToken cancellationToken = default)
            => SaveAsync<HotUpdatePerformanceSnapshot>(snapshot, reportName, cancellationToken);

        /// <summary>泛型保存实现：净化文件名 → 序列化 → 写临时文件 → 原子改名。</summary>
        /// <param name="snapshot">要保存的快照。</param>
        /// <param name="reportName">报告名前缀。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>最终文件路径。</returns>
        private async Task<string> SaveAsync<T>(T snapshot, string reportName, CancellationToken cancellationToken)
        {
            if (snapshot == null)
                throw new ArgumentNullException(nameof(snapshot));

            // 空名称给一个默认值，保证文件名始终可读。
            if (string.IsNullOrWhiteSpace(reportName))
                reportName = "performance";

            // 不同平台非法字符集合不同（如 Windows 的 ':'），统一替换为下划线而不是直接抛异常。
            foreach (var invalid in Path.GetInvalidFileNameChars())
                reportName = reportName.Replace(invalid, '_');

            using var marker = PerformanceMarkers.ReportSave.Auto();

            // 时间戳精确到毫秒，再加 GUID 兜底：同一毫秒内多次采集也不会撞名。
            var path = Path.Combine(ReportDirectory, $"{reportName}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.json");

            // 临时文件与目标同目录，保证后续的 Move/Replace 是同一分区内的原子操作。
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            var json = JsonUtility.ToJson(snapshot, prettyPrint: true);
            try
            {
                await File.WriteAllTextAsync(temporary, json, cancellationToken);

                // 正常情况下目标文件必定不存在（路径含 GUID）；Replace 分支是对自定义路径的防御。
                if (File.Exists(path))
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);
            }
            finally
            {
                // 成功时临时文件已被改名，这里不会命中；失败时负责清理残留。
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            return path;
        }
    }
}

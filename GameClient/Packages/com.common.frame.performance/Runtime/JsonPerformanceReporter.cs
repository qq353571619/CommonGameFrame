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
    public sealed class JsonPerformanceReporter : IHotUpdatePerformanceReporter
    {
        public string ReportDirectory { get; }

        public JsonPerformanceReporter(string? reportDirectory = null)
        {
            ReportDirectory = reportDirectory ?? Path.Combine(Application.persistentDataPath, "PerformanceReports");
            Directory.CreateDirectory(ReportDirectory);
        }

        public Task<string> SaveAsync(PerformanceSnapshot snapshot, string reportName, CancellationToken cancellationToken = default)
            => SaveAsync<PerformanceSnapshot>(snapshot, reportName, cancellationToken);

        public Task<string> SaveAsync(HotUpdatePerformanceSnapshot snapshot, string reportName, CancellationToken cancellationToken = default)
            => SaveAsync<HotUpdatePerformanceSnapshot>(snapshot, reportName, cancellationToken);

        private async Task<string> SaveAsync<T>(T snapshot, string reportName, CancellationToken cancellationToken)
        {
            if (snapshot == null)
                throw new ArgumentNullException(nameof(snapshot));
            if (string.IsNullOrWhiteSpace(reportName))
                reportName = "performance";
            foreach (var invalid in Path.GetInvalidFileNameChars())
                reportName = reportName.Replace(invalid, '_');
            using var marker = PerformanceMarkers.ReportSave.Auto();
            var path = Path.Combine(ReportDirectory, $"{reportName}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.json");
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            var json = JsonUtility.ToJson(snapshot, prettyPrint: true);
            try
            {
                await File.WriteAllTextAsync(temporary, json, cancellationToken);
                if (File.Exists(path))
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            return path;
        }
    }
}

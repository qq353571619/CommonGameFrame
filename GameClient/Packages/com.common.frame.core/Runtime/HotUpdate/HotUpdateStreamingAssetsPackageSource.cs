#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace Frame.Core
{
    public sealed class HotUpdateStreamingAssetsPackageSource : IHotUpdatePackageSource
    {
        private readonly string _packageDirectory;

        public HotUpdateStreamingAssetsPackageSource(string codePackageName)
        {
            _packageDirectory = Path.Combine(Application.streamingAssetsPath, HotUpdatePackagePaths.ValidateCodePackageName(codePackageName));
        }

        public Task CopyManifestAsync(string destinationPath, CancellationToken cancellationToken = default)
            => CopyAsync(HotUpdatePackagePaths.ManifestFileName, destinationPath, cancellationToken);

        public Task CopyFileAsync(string fileName, string destinationPath, CancellationToken cancellationToken = default)
            => CopyAsync(fileName, destinationPath, cancellationToken);

        private async Task CopyAsync(string fileName, string destinationPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(_packageDirectory))
            {
                await new HotUpdateDirectoryPackageSource(_packageDirectory).CopyFileAsync(fileName, destinationPath, cancellationToken);
                return;
            }

            var sourceUrl = _packageDirectory.TrimEnd('/') + "/" + Uri.EscapeDataString(fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            using var request = UnityWebRequest.Get(sourceUrl);
            using var registration = cancellationToken.Register(request.Abort);
            var operation = request.SendWebRequest();
            while (!operation.isDone)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (request.result != UnityWebRequest.Result.Success)
                throw new InvalidDataException($"Bundled hot update file '{fileName}' could not be read: {request.error}");
            var temporaryPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporaryPath, request.downloadHandler.data, cancellationToken);
                File.Move(temporaryPath, destinationPath);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }
    }
}

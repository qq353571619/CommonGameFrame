#nullable enable

using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Core
{
    public interface IHotUpdatePackageSource
    {
        Task CopyManifestAsync(string destinationPath, CancellationToken cancellationToken = default);
        Task CopyFileAsync(string fileName, string destinationPath, CancellationToken cancellationToken = default);
    }

    public sealed class HotUpdateDirectoryPackageSource : IHotUpdatePackageSource
    {
        private readonly string _packageDirectory;

        public HotUpdateDirectoryPackageSource(string packageDirectory)
        {
            if (string.IsNullOrWhiteSpace(packageDirectory))
                throw new System.ArgumentNullException(nameof(packageDirectory));
            _packageDirectory = Path.GetFullPath(packageDirectory);
        }

        public Task CopyManifestAsync(string destinationPath, CancellationToken cancellationToken = default)
            => CopyAsync(HotUpdatePackagePaths.ManifestFileName, destinationPath, cancellationToken);

        public Task CopyFileAsync(string fileName, string destinationPath, CancellationToken cancellationToken = default)
            => CopyAsync(fileName, destinationPath, cancellationToken);

        private async Task CopyAsync(string fileName, string destinationPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourcePath = HotUpdatePackagePaths.ResolvePackageFile(_packageDirectory, fileName);
            if (!File.Exists(sourcePath))
                throw new FileNotFoundException($"Hot update package file '{fileName}' was not found.", sourcePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            using var source = File.OpenRead(sourcePath);
            using var destination = File.Create(destinationPath);
            await source.CopyToAsync(destination, 81920, cancellationToken);
        }
    }
}

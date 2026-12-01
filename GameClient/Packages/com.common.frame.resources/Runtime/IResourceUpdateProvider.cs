#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Resources
{
    public interface IResourceUpdateProvider
    {
        string PackageName { get; }
        void Configure(ResourceUpdateConfig config);
        Task RestoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken);
        Task PrepareAsync(
            ResourceVersionManifest manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken);
        Task ActivateAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken);
        Task RollbackAsync(ResourceVersionManifest? manifest, CancellationToken cancellationToken);
        Task ClearCacheAsync(
            IReadOnlyList<ResourceVersionManifest> knownManifests,
            IReadOnlyList<ResourceVersionManifest> protectedManifests,
            CancellationToken cancellationToken);
    }
}

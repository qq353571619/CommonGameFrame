#nullable enable

using System;

namespace Frame.Resources
{
    [Serializable]
    public sealed class ResourceUpdateConfig
    {
        public bool Enabled;
        public string VersionManifestUrl = string.Empty;
        public string RemoteContentBaseUrl = string.Empty;
        public bool CheckOnInitialize;
        public int MaximumConcurrency = 4;
        public int RetryCount = 2;
        public int RequestTimeoutSeconds = 60;
        public int MaximumManifestBytes = 2 * 1024 * 1024;
        public int MaximumMetadataBytes = 64 * 1024 * 1024;
        public long MaximumDownloadBytes = 4L * 1024 * 1024 * 1024;

        public ResourceUpdateConfig Clone() => new()
        {
            Enabled = Enabled,
            VersionManifestUrl = VersionManifestUrl,
            RemoteContentBaseUrl = RemoteContentBaseUrl,
            CheckOnInitialize = CheckOnInitialize,
            MaximumConcurrency = MaximumConcurrency,
            RetryCount = RetryCount,
            RequestTimeoutSeconds = RequestTimeoutSeconds,
            MaximumManifestBytes = MaximumManifestBytes,
            MaximumMetadataBytes = MaximumMetadataBytes,
            MaximumDownloadBytes = MaximumDownloadBytes
        };

        public void Validate()
        {
            if (!Enabled)
                return;
            if (string.IsNullOrWhiteSpace(VersionManifestUrl))
                throw new InvalidOperationException("Resource update VersionManifestUrl is required.");
            if (string.IsNullOrWhiteSpace(RemoteContentBaseUrl))
                throw new InvalidOperationException("Resource update RemoteContentBaseUrl is required.");
            ResourceUpdateHttp.ValidateUrl(VersionManifestUrl, allowQuery: true);
            ResourceUpdateHttp.ValidateUrl(RemoteContentBaseUrl, allowQuery: false);
            if (MaximumConcurrency is < 1 or > 32)
                throw new InvalidOperationException("Resource update MaximumConcurrency must be between 1 and 32.");
            if (RetryCount is < 0 or > 10)
                throw new InvalidOperationException("Resource update RetryCount must be between 0 and 10.");
            if (RequestTimeoutSeconds is < 1 or > 300)
                throw new InvalidOperationException("Resource update RequestTimeoutSeconds must be between 1 and 300.");
            if (MaximumManifestBytes is < 1024 or > 16 * 1024 * 1024)
                throw new InvalidOperationException("Resource update MaximumManifestBytes must be between 1 KiB and 16 MiB.");
            if (MaximumMetadataBytes is < 1024 or > 512 * 1024 * 1024)
                throw new InvalidOperationException("Resource update MaximumMetadataBytes must be between 1 KiB and 512 MiB.");
            if (MaximumDownloadBytes is < 1024 * 1024 or > 64L * 1024 * 1024 * 1024)
                throw new InvalidOperationException("Resource update MaximumDownloadBytes must be between 1 MiB and 64 GiB.");
        }
    }
}

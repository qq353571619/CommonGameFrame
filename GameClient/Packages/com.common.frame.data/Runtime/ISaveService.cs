#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.Data
{
    public interface ISaveService
    {
        string SaveRoot { get; }
        Task SaveAsync<T>(string slot, T data, int schemaVersion, CancellationToken cancellationToken = default);
        Task<T> LoadAsync<T>(string slot, int expectedSchemaVersion, CancellationToken cancellationToken = default);
        Task<SaveMetadata> GetMetadataAsync(string slot, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<string>> ListSlotsAsync(CancellationToken cancellationToken = default);
        Task BackupAsync(string slot, CancellationToken cancellationToken = default);
        Task RestoreAsync(string slot, CancellationToken cancellationToken = default);
        void Delete(string slot);
        bool Exists(string slot);
        void RegisterMigration(int fromVersion, int toVersion, Func<string, string> migrate);
    }

    [Serializable]
    public sealed class SaveEnvelope
    {
        public int FormatVersion;
        public int SchemaVersion;
        public string Slot = string.Empty;
        public string SavedAtUtc = string.Empty;
        public string DataJson = string.Empty;
    }

    [Serializable]
    public sealed class SaveMetadata
    {
        public int FormatVersion;
        public int SchemaVersion;
        public string Slot = string.Empty;
        public string SavedAtUtc = string.Empty;
        public long PayloadLength;
        public string Sha256 = string.Empty;
    }

    public sealed class SaveServiceOptions
    {
        public const long DefaultMaxFileBytes = 16 * 1024 * 1024;
        public long MaxFileBytes { get; set; } = DefaultMaxFileBytes;
    }

    public sealed class SaveSizeLimitException : IOException
    {
        public SaveSizeLimitException(string slot, long limit, long actual)
            : base($"Save slot '{slot}' is {actual} bytes, which exceeds the {limit}-byte limit.")
        {
            Slot = slot;
            Limit = limit;
            Actual = actual;
        }

        public string Slot { get; }
        public long Limit { get; }
        public long Actual { get; }
    }

    public sealed class SaveMigrationException : IOException
    {
        public SaveMigrationException(string slot, int fromVersion, int toVersion, string message, Exception? innerException = null)
            : base($"Migration {fromVersion} -> {toVersion} failed for save slot '{slot}': {message}", innerException)
        {
            Slot = slot;
            FromVersion = fromVersion;
            ToVersion = toVersion;
        }

        public string Slot { get; }
        public int FromVersion { get; }
        public int ToVersion { get; }
    }

    public sealed class SaveDataVersionException : Exception
    {
        public SaveDataVersionException(string slot, int fromVersion, int expectedVersion)
            : base($"Save slot '{slot}' has schema {fromVersion}; expected {expectedVersion}, and no complete migration path exists.")
        {
            Slot = slot;
            FromVersion = fromVersion;
            ExpectedVersion = expectedVersion;
        }

        public string Slot { get; }
        public int FromVersion { get; }
        public int ExpectedVersion { get; }
    }
}

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;

namespace Frame.Data
{
    [Serializable]
    internal sealed class SaveFileDocument
    {
        public int FormatVersion;
        public SaveMetadata? Metadata;
        public byte[]? Payload;
    }

    public sealed class SaveService : ISaveService, IDisposable, IAsyncDisposable
    {
        public const int CurrentFormatVersion = 2;

        private const int LegacyFormatVersion = 0;
        private const int BackupGenerationCount = 2;
        private const int CopyBufferSize = 81920;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        private static readonly Regex SlotPattern = new("^[A-Za-z0-9_.-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly StringComparer SlotComparer =
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
        private readonly object _gate = new();
        private readonly Dictionary<string, SlotLockEntry> _locks = new(SlotComparer);
        private readonly Dictionary<int, (int ToVersion, Func<string, string> Migrate)> _migrations = new();
        private readonly IJsonSerializer _json;
        private readonly ISaveCrypto? _crypto;
        private readonly IAuthenticatedSaveCrypto? _authenticatedCrypto;
        private readonly long _maxFileBytes;
        private readonly CancellationTokenSource _shutdownCts = new();
        private readonly TaskCompletionSource<bool> _disposeCompletion = NewCompletionSource();
        private int _activeOperations;
        private bool _disposeRequested;
        private bool _resourcesDisposed;

        public SaveService(
            string? rootPath = null,
            IJsonSerializer? json = null,
            ISaveCrypto? crypto = null,
            SaveServiceOptions? options = null)
        {
            if (rootPath != null && string.IsNullOrWhiteSpace(rootPath))
                throw new ArgumentException("A save root path cannot be empty.", nameof(rootPath));

            var maxFileBytes = options?.MaxFileBytes ?? SaveServiceOptions.DefaultMaxFileBytes;
            if (maxFileBytes <= 0 || maxFileBytes > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(options), "MaxFileBytes must be between 1 and Int32.MaxValue.");

            var resolvedRoot = rootPath ?? Path.Combine(Application.persistentDataPath, "Saves");
            SaveRoot = Path.GetFullPath(resolvedRoot);
            _maxFileBytes = maxFileBytes;
            Directory.CreateDirectory(SaveRoot);
            _json = json ?? new JsonUtilitySerializer();
            _crypto = crypto;
            _authenticatedCrypto = crypto as IAuthenticatedSaveCrypto;
        }

        public string SaveRoot { get; }

        public async Task SaveAsync<T>(string slot, T data, int schemaVersion, CancellationToken cancellationToken = default)
        {
            using var marker = PerformanceMarkers.SaveWrite.Auto();
            ValidateSlot(slot);
            if (schemaVersion <= 0)
                throw new ArgumentOutOfRangeException(nameof(schemaVersion));

            using var operation = BeginOperation();
            using var linkedCancellation = CreateLinkedCancellationSource(cancellationToken);
            var token = linkedCancellation.Token;
            token.ThrowIfCancellationRequested();
            if (data is null)
                throw new ArgumentNullException(nameof(data));

            var dataJson = _json.Serialize(data) ?? throw new ArgumentException("The save data could not be serialized.", nameof(data));
            var envelope = new SaveEnvelope
            {
                FormatVersion = CurrentFormatVersion,
                SchemaVersion = schemaVersion,
                Slot = slot,
                SavedAtUtc = DateTime.UtcNow.ToString("O"),
                DataJson = dataJson
            };
            var bytes = SerializeDocument(BuildDocument(envelope));

            using var slotLock = await AcquireSlotLockAsync(slot, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await WriteAtomicAsync(GetDataPath(slot), bytes, token).ConfigureAwait(false);
            TryDeleteFile(GetMetadataPath(slot));
        }

        public async Task<T> LoadAsync<T>(string slot, int expectedSchemaVersion, CancellationToken cancellationToken = default)
        {
            using var marker = PerformanceMarkers.SaveRead.Auto();
            ValidateSlot(slot);
            if (expectedSchemaVersion <= 0)
                throw new ArgumentOutOfRangeException(nameof(expectedSchemaVersion));

            using var operation = BeginOperation();
            using var linkedCancellation = CreateLinkedCancellationSource(cancellationToken);
            var token = linkedCancellation.Token;
            token.ThrowIfCancellationRequested();

            using var slotLock = await AcquireSlotLockAsync(slot, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var save = await ReadValidatedSaveAsync(GetDataPath(slot), GetMetadataPath(slot), slot, token).ConfigureAwait(false);
            var migrations = SnapshotMigrations();
            var json = save.EnvelopeJson;
            var envelope = save.Envelope;
            var version = envelope.SchemaVersion;
            var migrationSteps = 0;
            while (version != expectedSchemaVersion)
            {
                token.ThrowIfCancellationRequested();
                if (++migrationSteps > migrations.Count || !migrations.TryGetValue(version, out var migration))
                    throw new SaveDataVersionException(slot, version, expectedSchemaVersion);

                (json, envelope) = ApplyMigration(json, envelope, migration, slot, token);
                version = envelope.SchemaVersion;
            }

            token.ThrowIfCancellationRequested();
            return DeserializeData<T>(envelope.DataJson, slot);
        }

        public async Task<SaveMetadata> GetMetadataAsync(string slot, CancellationToken cancellationToken = default)
        {
            ValidateSlot(slot);
            using var operation = BeginOperation();
            using var linkedCancellation = CreateLinkedCancellationSource(cancellationToken);
            var token = linkedCancellation.Token;
            token.ThrowIfCancellationRequested();

            using var slotLock = await AcquireSlotLockAsync(slot, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var save = await ReadValidatedSaveAsync(GetDataPath(slot), GetMetadataPath(slot), slot, token).ConfigureAwait(false);
            return save.Metadata;
        }

        public async Task<IReadOnlyList<string>> ListSlotsAsync(CancellationToken cancellationToken = default)
        {
            using var operation = BeginOperation();
            using var linkedCancellation = CreateLinkedCancellationSource(cancellationToken);
            var token = linkedCancellation.Token;
            token.ThrowIfCancellationRequested();
            return await Task.Run<IReadOnlyList<string>>(() =>
            {
                token.ThrowIfCancellationRequested();
                if (!Directory.Exists(SaveRoot))
                    return Array.Empty<string>();

                return Directory.GetFiles(SaveRoot, "*.json")
                    .Select(Path.GetFileNameWithoutExtension)
                    .Where(name => !string.IsNullOrEmpty(name)
                        && !name!.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                        && IsValidSlotName(name!))
                    .Select(name => name!)
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToArray();
            }, token).ConfigureAwait(false);
        }

        public async Task BackupAsync(string slot, CancellationToken cancellationToken = default)
        {
            ValidateSlot(slot);
            using var operation = BeginOperation();
            using var linkedCancellation = CreateLinkedCancellationSource(cancellationToken);
            var token = linkedCancellation.Token;
            token.ThrowIfCancellationRequested();

            using var slotLock = await AcquireSlotLockAsync(slot, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var save = await ReadValidatedSaveAsync(GetDataPath(slot), GetMetadataPath(slot), slot, token).ConfigureAwait(false);
            var document = save.Document ?? BuildDocument(save.Envelope);
            var bytes = SerializeDocument(document);
            await WriteNewestBackupAsync(slot, bytes, token).ConfigureAwait(false);
        }

        public async Task RestoreAsync(string slot, CancellationToken cancellationToken = default)
        {
            ValidateSlot(slot);
            using var operation = BeginOperation();
            using var linkedCancellation = CreateLinkedCancellationSource(cancellationToken);
            var token = linkedCancellation.Token;
            token.ThrowIfCancellationRequested();

            using var slotLock = await AcquireSlotLockAsync(slot, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var candidates = new[]
            {
                (Data: GetBackupPath(slot, 1), Metadata: GetBackupMetadataPath(slot, 1)),
                (Data: GetBackupPath(slot, 2), Metadata: GetBackupMetadataPath(slot, 2)),
                (Data: GetLegacyBackupDataPath(slot), Metadata: GetLegacyBackupMetadataPath(slot))
            };
            var errors = new List<Exception>();
            ValidatedSave? save = null;
            foreach (var candidate in candidates)
            {
                if (!File.Exists(candidate.Data))
                    continue;
                try
                {
                    save = await ReadValidatedSaveAsync(candidate.Data, candidate.Metadata, slot, token).ConfigureAwait(false);
                    break;
                }
                catch (Exception exception) when (exception is InvalidDataException
                    or CryptographicException
                    or IOException
                    or UnauthorizedAccessException)
                {
                    errors.Add(exception);
                }
            }

            if (save == null)
            {
                if (errors.Count == 0)
                    throw new FileNotFoundException($"No backup exists for save slot '{slot}'.", GetBackupPath(slot, 1));
                var inner = errors.Count == 1 ? errors[0] : new AggregateException("All backup candidates failed validation.", errors);
                throw new InvalidDataException($"No valid backup exists for save slot '{slot}'.", inner);
            }

            var document = save.Document ?? BuildDocument(save.Envelope);
            var bytes = SerializeDocument(document);
            await WriteAtomicAsync(GetDataPath(slot), bytes, token).ConfigureAwait(false);
            TryDeleteFile(GetMetadataPath(slot));
        }

        public void Delete(string slot)
        {
            ValidateSlot(slot);
            using var operation = BeginOperation();
            using var slotLock = AcquireSlotLock(slot);
            var paths = new List<string>
            {
                GetDataPath(slot),
                GetMetadataPath(slot),
                GetLegacyBackupDataPath(slot),
                GetLegacyBackupMetadataPath(slot)
            };
            for (var generation = 1; generation <= BackupGenerationCount; generation++)
            {
                paths.Add(GetBackupPath(slot, generation));
                paths.Add(GetBackupMetadataPath(slot, generation));
            }

            foreach (var path in paths)
                DeleteFile(path);
        }

        public bool Exists(string slot)
        {
            ValidateSlot(slot);
            using var operation = BeginOperation();
            using var slotLock = AcquireSlotLock(slot);
            return ExistsCore(slot);
        }

        public void RegisterMigration(int fromVersion, int toVersion, Func<string, string> migrate)
        {
            if (fromVersion <= 0)
                throw new ArgumentOutOfRangeException(nameof(fromVersion));
            if (toVersion <= fromVersion)
                throw new ArgumentOutOfRangeException(nameof(toVersion));
            if (migrate == null)
                throw new ArgumentNullException(nameof(migrate));

            lock (_gate)
            {
                ThrowIfDisposedCore();
                if (_migrations.ContainsKey(fromVersion))
                    throw new InvalidOperationException($"A migration from schema {fromVersion} is already registered.");
                _migrations.Add(fromVersion, (toVersion, migrate));
            }
        }

        public void Dispose()
        {
            RequestDisposal();
            CleanupIfIdle();
        }

        public ValueTask DisposeAsync()
        {
            RequestDisposal();
            CleanupIfIdle();
            return new ValueTask(_disposeCompletion.Task);
        }

        private async Task<ValidatedSave> ReadValidatedSaveAsync(
            string dataPath,
            string metadataPath,
            string slot,
            CancellationToken cancellationToken)
        {
            if (!File.Exists(dataPath))
                throw new FileNotFoundException($"Save slot '{slot}' does not exist.", dataPath);

            var fileBytes = await ReadFileBoundedAsync(dataPath, slot, cancellationToken).ConfigureAwait(false);
            var document = TryReadDocument(fileBytes);
            SaveMetadata metadata;
            byte[] payload;
            int expectedFormatVersion;
            if (document != null)
            {
                expectedFormatVersion = CurrentFormatVersion;
                if (document.FormatVersion != CurrentFormatVersion)
                    throw new InvalidDataException($"Save slot '{slot}' uses unsupported format version {document.FormatVersion}.");
                metadata = document.Metadata ?? throw new InvalidDataException($"Save slot '{slot}' has no metadata in its single-file document.");
                payload = document.Payload!;
            }
            else
            {
                expectedFormatVersion = LegacyFormatVersion;
                if (!File.Exists(metadataPath))
                    throw new InvalidDataException($"Save slot '{slot}' is neither a supported single-file save nor a complete legacy save.");
                var metadataBytes = await ReadFileBoundedAsync(metadataPath, slot, cancellationToken).ConfigureAwait(false);
                metadata = ParseMetadata(DecodeUtf8(metadataBytes, slot, "metadata"), slot);
                payload = fileBytes;
            }

            ValidateMetadata(metadata, slot, expectedFormatVersion);
            if (metadata.PayloadLength != payload.LongLength)
                throw new InvalidDataException($"Save slot '{slot}' has a PayloadLength mismatch.");
            if (!string.Equals(ComputeSha256(payload), metadata.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Save slot '{slot}' failed its SHA-256 integrity check.");

            var plaintext = DecodePayload(payload, metadata, document == null, slot);
            var envelope = ParseEnvelope(plaintext, slot);
            ValidateEnvelope(metadata, envelope, slot, expectedFormatVersion);
            return new ValidatedSave(document, metadata, payload, plaintext, envelope);
        }

        private SaveFileDocument? TryReadDocument(byte[] bytes)
        {
            try
            {
                var document = _json.Deserialize<SaveFileDocument>(DecodeUtf8(bytes, string.Empty, "document"));
                return document?.Payload == null ? null : document;
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        private SaveMetadata ParseMetadata(string json, string slot)
        {
            try
            {
                return _json.Deserialize<SaveMetadata>(json) ?? throw new InvalidDataException($"Save slot '{slot}' has null metadata.");
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception exception) when (exception is ArgumentException || exception is InvalidOperationException)
            {
                throw new InvalidDataException($"Save slot '{slot}' has invalid metadata JSON.", exception);
            }
        }

        private SaveEnvelope ParseEnvelope(string json, string slot)
        {
            try
            {
                return _json.Deserialize<SaveEnvelope>(json) ?? throw new InvalidDataException($"Save slot '{slot}' has a null envelope.");
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception exception) when (exception is ArgumentException || exception is InvalidOperationException)
            {
                throw new InvalidDataException($"Save slot '{slot}' has an invalid envelope.", exception);
            }
        }

        private T DeserializeData<T>(string? json, string slot)
        {
            if (json == null)
                throw new InvalidDataException($"Save slot '{slot}' has no data JSON.");
            try
            {
                var result = _json.Deserialize<T>(json);
                if (result is null)
                    throw new InvalidDataException($"Save slot '{slot}' has null data.");
                return result;
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception exception) when (exception is ArgumentException || exception is InvalidOperationException)
            {
                throw new InvalidDataException($"Save slot '{slot}' has invalid data JSON.", exception);
            }
        }

        private string DecodePayload(byte[] payload, SaveMetadata metadata, bool isLegacy, string slot)
        {
            if (!isLegacy)
            {
                var plaintext = _authenticatedCrypto != null
                    ? _authenticatedCrypto.Unprotect(payload, metadata.Slot, metadata.SchemaVersion)
                    : _crypto?.Unprotect(payload) ?? payload;
                return DecodeUtf8(plaintext, slot, "payload");
            }

            if (_crypto == null)
                return DecodeUtf8(payload, slot, "payload");

            if (TryReadLegacyPlaintext(payload, out var plaintextJson))
                return plaintextJson;
            return DecodeUtf8(_crypto.Unprotect(payload), slot, "payload");
        }

        private bool TryReadLegacyPlaintext(byte[] payload, out string json)
        {
            json = string.Empty;
            try
            {
                var candidate = DecodeUtf8(payload, string.Empty, "legacy payload");
                var envelope = _json.Deserialize<SaveEnvelope>(candidate);
                if (envelope == null || envelope.SchemaVersion <= 0 || string.IsNullOrEmpty(envelope.Slot) || envelope.DataJson == null)
                    return false;
                json = candidate;
                return true;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or InvalidDataException)
            {
                return false;
            }
        }

        private static void ValidateMetadata(SaveMetadata metadata, string slot, int expectedFormatVersion)
        {
            if (metadata.FormatVersion != expectedFormatVersion)
                throw new InvalidDataException($"Save slot '{slot}' has a FormatVersion mismatch.");
            if (metadata.SchemaVersion <= 0)
                throw new InvalidDataException($"Save slot '{slot}' has no valid SchemaVersion.");
            if (!SlotComparer.Equals(metadata.Slot, slot))
                throw new InvalidDataException($"Save slot '{slot}' metadata identifies '{metadata.Slot}'.");
            if (string.IsNullOrEmpty(metadata.SavedAtUtc))
                throw new InvalidDataException($"Save slot '{slot}' has no SavedAtUtc value.");
            if (metadata.PayloadLength < 0)
                throw new InvalidDataException($"Save slot '{slot}' has a negative PayloadLength.");
            if (string.IsNullOrEmpty(metadata.Sha256) || metadata.Sha256.Length != 64 || metadata.Sha256.Any(value => !Uri.IsHexDigit(value)))
                throw new InvalidDataException($"Save slot '{slot}' has an invalid SHA-256 value.");
        }

        private static void ValidateEnvelope(
            SaveMetadata metadata,
            SaveEnvelope envelope,
            string slot,
            int expectedFormatVersion)
        {
            if (envelope.FormatVersion != expectedFormatVersion || metadata.FormatVersion != envelope.FormatVersion)
                throw new InvalidDataException($"Save slot '{slot}' envelope and metadata disagree on FormatVersion.");
            if (!SlotComparer.Equals(envelope.Slot, slot) || !SlotComparer.Equals(metadata.Slot, envelope.Slot))
                throw new InvalidDataException($"Save slot '{slot}' envelope and metadata disagree on Slot.");
            if (envelope.SchemaVersion != metadata.SchemaVersion)
                throw new InvalidDataException($"Save slot '{slot}' envelope and metadata disagree on SchemaVersion.");
            if (!string.Equals(envelope.SavedAtUtc, metadata.SavedAtUtc, StringComparison.Ordinal))
                throw new InvalidDataException($"Save slot '{slot}' envelope and metadata disagree on SavedAtUtc.");
            if (string.IsNullOrEmpty(envelope.DataJson))
                throw new InvalidDataException($"Save slot '{slot}' envelope has no data JSON.");
        }

        private static void ValidateStableEnvelopeFields(SaveEnvelope original, SaveEnvelope migrated, string slot)
        {
            if (migrated.FormatVersion != original.FormatVersion)
                throw new InvalidDataException($"Migration for save slot '{slot}' changed FormatVersion.");
            if (!SlotComparer.Equals(migrated.Slot, original.Slot))
                throw new InvalidDataException($"Migration for save slot '{slot}' changed Slot.");
            if (!string.Equals(migrated.SavedAtUtc, original.SavedAtUtc, StringComparison.Ordinal))
                throw new InvalidDataException($"Migration for save slot '{slot}' changed SavedAtUtc.");
        }

        private SaveFileDocument BuildDocument(SaveEnvelope source)
        {
            var envelope = new SaveEnvelope
            {
                FormatVersion = CurrentFormatVersion,
                SchemaVersion = source.SchemaVersion,
                Slot = source.Slot,
                SavedAtUtc = source.SavedAtUtc,
                DataJson = source.DataJson
            };
            var envelopeJson = _json.Serialize(envelope)
                ?? throw new InvalidDataException("The save envelope could not be serialized.");
            var plaintext = StrictUtf8.GetBytes(envelopeJson);
            var payload = _authenticatedCrypto != null
                ? _authenticatedCrypto.Protect(plaintext, envelope.Slot, envelope.SchemaVersion)
                : _crypto?.Protect(plaintext) ?? plaintext;
            var metadata = new SaveMetadata
            {
                FormatVersion = CurrentFormatVersion,
                SchemaVersion = envelope.SchemaVersion,
                Slot = envelope.Slot,
                SavedAtUtc = envelope.SavedAtUtc,
                PayloadLength = payload.LongLength,
                Sha256 = ComputeSha256(payload)
            };
            return new SaveFileDocument
            {
                FormatVersion = CurrentFormatVersion,
                Metadata = metadata,
                Payload = payload
            };
        }

        private byte[] SerializeDocument(SaveFileDocument document)
        {
            var json = _json.Serialize(document) ?? throw new InvalidDataException("The save document could not be serialized.");
            var bytes = StrictUtf8.GetBytes(json);
            if (bytes.LongLength > _maxFileBytes)
                throw new SaveSizeLimitException(document.Metadata?.Slot ?? string.Empty, _maxFileBytes, bytes.LongLength);
            return bytes;
        }

        private bool ExistsCore(string slot)
        {
            var dataPath = GetDataPath(slot);
            if (!File.Exists(dataPath))
                return false;
            if (File.Exists(GetMetadataPath(slot)))
                return true;
            try
            {
                if (new FileInfo(dataPath).Length > _maxFileBytes)
                    return true;
                return TryReadDocument(File.ReadAllBytes(dataPath)) != null;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch (InvalidDataException)
            {
                return true;
            }
        }

        private OperationLease BeginOperation()
        {
            lock (_gate)
            {
                ThrowIfDisposedCore();
                _activeOperations++;
            }
            return new OperationLease(this);
        }

        private void EndOperation()
        {
            lock (_gate)
            {
                if (_activeOperations <= 0)
                    throw new InvalidOperationException("Save operation tracking became inconsistent.");
                _activeOperations--;
            }
            CleanupIfIdle();
        }

        private CancellationTokenSource CreateLinkedCancellationSource(CancellationToken cancellationToken)
            => CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);

        private async Task<SlotLockLease> AcquireSlotLockAsync(string slot, CancellationToken cancellationToken)
        {
            var entry = AddLockReference(slot);
            var entered = false;
            try
            {
                await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                entered = true;
                return new SlotLockLease(this, slot, entry, entered);
            }
            catch
            {
                ReleaseLockReference(slot, entry, entered);
                throw;
            }
        }

        private SlotLockLease AcquireSlotLock(string slot)
        {
            var entry = AddLockReference(slot);
            var entered = false;
            try
            {
                entry.Semaphore.WaitAsync(_shutdownCts.Token).ConfigureAwait(false).GetAwaiter().GetResult();
                entered = true;
                return new SlotLockLease(this, slot, entry, entered);
            }
            catch
            {
                ReleaseLockReference(slot, entry, entered);
                throw;
            }
        }

        private SlotLockEntry AddLockReference(string slot)
        {
            lock (_gate)
            {
                if (!_locks.TryGetValue(slot, out var entry))
                {
                    entry = new SlotLockEntry();
                    _locks.Add(slot, entry);
                }
                entry.ReferenceCount++;
                return entry;
            }
        }

        private void ReleaseLockReference(string slot, SlotLockEntry entry, bool entered)
        {
            try
            {
                if (entered)
                    entry.Semaphore.Release();
            }
            finally
            {
                SemaphoreSlim? disposable = null;
                lock (_gate)
                {
                    entry.ReferenceCount--;
                    if (entry.ReferenceCount == 0)
                    {
                        if (_locks.TryGetValue(slot, out var current) && ReferenceEquals(current, entry))
                            _locks.Remove(slot);
                        disposable = entry.Semaphore;
                    }
                }
                disposable?.Dispose();
            }
        }

        private (string Json, SaveEnvelope Envelope) ApplyMigration(
            string json,
            SaveEnvelope original,
            (int ToVersion, Func<string, string> Migrate) migration,
            string slot,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string migratedJson;
            try
            {
                migratedJson = migration.Migrate(json);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException)
            {
                throw new SaveMigrationException(slot, original.SchemaVersion, migration.ToVersion, "The transform threw an exception.", exception);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (migratedJson == null)
                throw new SaveMigrationException(slot, original.SchemaVersion, migration.ToVersion, "The transform returned null.");

            try
            {
                var migrated = ParseEnvelope(migratedJson, slot);
                if (migrated.SchemaVersion != migration.ToVersion)
                    throw new InvalidDataException($"Migration wrote schema {migrated.SchemaVersion} instead of {migration.ToVersion}.");
                ValidateStableEnvelopeFields(original, migrated, slot);
                return (migratedJson, migrated);
            }
            catch (InvalidDataException exception)
            {
                throw new SaveMigrationException(slot, original.SchemaVersion, migration.ToVersion, "The transformed envelope is invalid.", exception);
            }
        }

        private Dictionary<int, (int ToVersion, Func<string, string> Migrate)> SnapshotMigrations()
        {
            lock (_gate)
                return new Dictionary<int, (int, Func<string, string>)>(_migrations);
        }

        private async Task WriteAtomicAsync(string path, byte[] bytes, CancellationToken cancellationToken)
        {
            var temporary = await StageWriteAsync(path, bytes, cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                CommitStagedWrite(path, temporary);
            }
            finally
            {
                TryDeleteFile(temporary);
            }
        }

        private async Task WriteNewestBackupAsync(string slot, byte[] bytes, CancellationToken cancellationToken)
        {
            var newestPath = GetBackupPath(slot, 1);
            var olderPath = GetBackupPath(slot, 2);
            var newestTemporary = await StageWriteAsync(newestPath, bytes, cancellationToken).ConfigureAwait(false);
            string? olderTemporary = null;
            var rotatedOlder = false;
            try
            {
                if (File.Exists(newestPath))
                {
                    try
                    {
                        var previous = await ReadValidatedSaveAsync(newestPath, GetBackupMetadataPath(slot, 1), slot, cancellationToken).ConfigureAwait(false);
                        var previousDocument = previous.Document ?? BuildDocument(previous.Envelope);
                        var olderExisted = File.Exists(olderPath);
                        var olderBytes = olderExisted ? await ReadFileBoundedAsync(olderPath, slot, CancellationToken.None).ConfigureAwait(false) : null;
                        olderTemporary = await StageWriteAsync(olderPath, SerializeDocument(previousDocument), cancellationToken).ConfigureAwait(false);

                        CommitStagedWrite(olderPath, olderTemporary);
                        olderTemporary = null;
                        rotatedOlder = true;
                        try
                        {
                            CommitStagedWrite(newestPath, newestTemporary);
                            newestTemporary = null;
                        }
                        catch (Exception rotationException)
                        {
                            try
                            {
                                if (olderBytes != null)
                                {
                                    var rollbackTemporary = await StageWriteAsync(olderPath, olderBytes, CancellationToken.None).ConfigureAwait(false);
                                    try
                                    {
                                        CommitStagedWrite(olderPath, rollbackTemporary);
                                    }
                                    finally
                                    {
                                        TryDeleteFile(rollbackTemporary);
                                    }
                                }
                                else
                                {
                                    DeleteFile(olderPath);
                                }
                            }
                            catch (Exception rollbackException)
                            {
                                throw new AggregateException("Backup rotation failed and its older generation could not be restored.", rotationException, rollbackException);
                            }
                            throw;
                        }
                    }
                    catch (Exception exception) when (exception is InvalidDataException or CryptographicException)
                    {
                    }
                }

                if (newestTemporary != null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    CommitStagedWrite(newestPath, newestTemporary);
                    newestTemporary = null;
                }
                TryDeleteFile(GetBackupMetadataPath(slot, 1));
                if (rotatedOlder)
                    TryDeleteFile(GetBackupMetadataPath(slot, 2));
            }
            finally
            {
                if (newestTemporary != null)
                    TryDeleteFile(newestTemporary);
                if (olderTemporary != null)
                    TryDeleteFile(olderTemporary);
            }
        }

        private static void CommitStagedWrite(string path, string temporary)
        {
            if (File.Exists(path))
                File.Replace(temporary, path, destinationBackupFileName: null);
            else
                File.Move(temporary, path);
        }

        private async Task<string> StageWriteAsync(string path, byte[] bytes, CancellationToken cancellationToken)
        {
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                {
                    await stream.WriteAsync(bytes, 0, bytes.Length, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }
                cancellationToken.ThrowIfCancellationRequested();
                return temporary;
            }
            catch
            {
                TryDeleteFile(temporary);
                throw;
            }
        }

        private async Task<byte[]> ReadFileBoundedAsync(string path, string slot, CancellationToken cancellationToken)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            if (stream.Length > _maxFileBytes)
                throw new SaveSizeLimitException(slot, _maxFileBytes, stream.Length);

            using var output = new MemoryStream();
            var buffer = new byte[CopyBufferSize];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (output.Length + read > _maxFileBytes)
                    throw new SaveSizeLimitException(slot, _maxFileBytes, output.Length + read);
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }

        private static string DecodeUtf8(byte[] bytes, string slot, string part)
        {
            try
            {
                return StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException exception)
            {
                throw new InvalidDataException($"Save slot '{slot}' has invalid UTF-8 in its {part}.", exception);
            }
        }

        private static void DeleteFile(string path)
        {
            if (File.Exists(path))
                File.Delete(path);
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                DeleteFile(path);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static string ComputeSha256(byte[] payload)
        {
            using var algorithm = SHA256.Create();
            var hash = algorithm.ComputeHash(payload);
            var builder = new StringBuilder(hash.Length * 2);
            foreach (var value in hash)
                builder.Append(value.ToString("x2"));
            return builder.ToString();
        }

        private string GetDataPath(string slot) => Path.Combine(SaveRoot, $"{slot}.json");
        private string GetMetadataPath(string slot) => Path.Combine(SaveRoot, $"{slot}.meta.json");
        private string GetBackupPath(string slot, int generation) => Path.Combine(SaveRoot, "Backups", slot, $"{generation}.json");
        private string GetBackupMetadataPath(string slot, int generation) => Path.Combine(SaveRoot, "Backups", slot, $"{generation}.meta.json");
        private string GetLegacyBackupDataPath(string slot) => Path.Combine(SaveRoot, "Backups", $"{slot}.json");
        private string GetLegacyBackupMetadataPath(string slot) => Path.Combine(SaveRoot, "Backups", $"{slot}.meta.json");

        private static void ValidateSlot(string slot)
        {
            if (!IsValidSlotName(slot))
                throw new ArgumentException("Save slots must contain 1-64 portable letters, digits, dots, underscores or hyphens.", nameof(slot));
        }

        private static bool IsValidSlotName(string slot)
            => !string.IsNullOrEmpty(slot)
                && SlotPattern.IsMatch(slot)
                && slot is not "." and not ".."
                && !slot.EndsWith(".", StringComparison.Ordinal)
                && !slot.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                && !IsReservedSlotName(slot);

        private static bool IsReservedSlotName(string slot)
        {
            var separator = slot.IndexOf('.');
            var baseName = (separator < 0 ? slot : slot.Substring(0, separator)).ToUpperInvariant();
            return baseName is "CON" or "PRN" or "AUX" or "NUL"
                || (baseName.Length == 4
                    && (baseName.StartsWith("COM", StringComparison.Ordinal) || baseName.StartsWith("LPT", StringComparison.Ordinal))
                    && baseName[3] is >= '1' and <= '9');
        }

        private void RequestDisposal()
        {
            lock (_gate)
            {
                if (_disposeRequested)
                    return;
                _disposeRequested = true;
            }

            try
            {
                _shutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void CleanupIfIdle()
        {
            List<SemaphoreSlim> locks;
            lock (_gate)
            {
                if (!_disposeRequested || _activeOperations != 0 || _resourcesDisposed)
                    return;
                _resourcesDisposed = true;
                locks = _locks.Values.Select(entry => entry.Semaphore).ToList();
                _locks.Clear();
            }

            Exception? failure = null;
            try
            {
                foreach (var slotLock in locks)
                    slotLock.Dispose();
                _shutdownCts.Dispose();
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            if (failure == null)
                _disposeCompletion.TrySetResult(true);
            else
                _disposeCompletion.TrySetException(failure);
        }

        private void ThrowIfDisposedCore()
        {
            if (_disposeRequested)
                throw new ObjectDisposedException(nameof(SaveService));
        }

        private static TaskCompletionSource<bool> NewCompletionSource()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private sealed class OperationLease : IDisposable
        {
            private readonly SaveService _owner;
            private int _disposed;

            public OperationLease(SaveService owner) => _owner = owner;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    _owner.EndOperation();
            }
        }

        private sealed class SlotLockEntry
        {
            public SemaphoreSlim Semaphore { get; } = new(1, 1);
            public int ReferenceCount { get; set; }
        }

        private sealed class SlotLockLease : IDisposable
        {
            private readonly SaveService _owner;
            private readonly string _slot;
            private readonly SlotLockEntry _entry;
            private readonly bool _entered;
            private int _disposed;

            public SlotLockLease(SaveService owner, string slot, SlotLockEntry entry, bool entered)
            {
                _owner = owner;
                _slot = slot;
                _entry = entry;
                _entered = entered;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    _owner.ReleaseLockReference(_slot, _entry, _entered);
            }
        }

        private sealed class ValidatedSave
        {
            public ValidatedSave(
                SaveFileDocument? document,
                SaveMetadata metadata,
                byte[] payload,
                string envelopeJson,
                SaveEnvelope envelope)
            {
                Document = document;
                Metadata = metadata;
                Payload = payload;
                EnvelopeJson = envelopeJson;
                Envelope = envelope;
            }

            public SaveFileDocument? Document { get; }
            public SaveMetadata Metadata { get; }
            public byte[] Payload { get; }
            public string EnvelopeJson { get; }
            public SaveEnvelope Envelope { get; }
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Data;
using NUnit.Framework;
using UnityEngine;

namespace Frame.Tests
{
    public sealed class SaveServiceTests
    {
        private string _root = null!;
        private SaveService _service = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "CommonFrameTests", Guid.NewGuid().ToString("N"));
            _service = new SaveService(rootPath: _root);
        }

        [TearDown]
        public void TearDown()
        {
            _service.Dispose();
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }

        [Serializable]
        private sealed class PlayerSave
        {
            public int Level;
            public string Name = string.Empty;
        }

        [Serializable]
        private sealed class SaveFileView
        {
            public int FormatVersion;
            public SaveMetadata Metadata = new SaveMetadata();
            public byte[] Payload = Array.Empty<byte>();
        }

        [Serializable]
        private sealed class LegacyEnvelopeView
        {
            public int SchemaVersion;
            public string Slot = string.Empty;
            public string SavedAtUtc = string.Empty;
            public string DataJson = string.Empty;
        }

        [Serializable]
        private sealed class LegacyMetadataView
        {
            public int SchemaVersion;
            public string Slot = string.Empty;
            public string SavedAtUtc = string.Empty;
            public long PayloadLength;
            public string Sha256 = string.Empty;
        }

        private sealed class LegacyXorCrypto : ISaveCrypto
        {
            public byte[] Protect(byte[] plaintext) => Transform(plaintext);
            public byte[] Unprotect(byte[] protectedData) => Transform(protectedData);

            private static byte[] Transform(byte[] bytes)
                => bytes.Select(value => (byte)(value ^ 0x5a)).ToArray();
        }

        private sealed class BlockingJsonSerializer : IJsonSerializer, IDisposable
        {
            public ManualResetEventSlim Entered { get; } = new(false);
            public ManualResetEventSlim Release { get; } = new(false);

            public string Serialize<T>(T value)
            {
                Entered.Set();
                Release.Wait();
                return JsonUtility.ToJson(value);
            }

            public T Deserialize<T>(string json) => JsonUtility.FromJson<T>(json);

            public void Dispose()
            {
                Entered.Dispose();
                Release.Dispose();
            }
        }

        [Test]
        public async Task RoundTripWritesSingleFileMetadataAndBackup()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 7, Name = "Hero" }, schemaVersion: 1);
            var loaded = await _service.LoadAsync<PlayerSave>("player", expectedSchemaVersion: 1);
            var metadata = await _service.GetMetadataAsync("player");
            var view = ReadFileView("player.json");

            Assert.AreEqual(7, loaded.Level);
            Assert.AreEqual("Hero", loaded.Name);
            Assert.IsTrue(_service.Exists("player"));
            Assert.AreEqual(SaveService.CurrentFormatVersion, view.FormatVersion);
            Assert.AreEqual(SaveService.CurrentFormatVersion, metadata.FormatVersion);
            Assert.AreEqual("player", metadata.Slot);
            Assert.AreEqual(view.Payload.LongLength, metadata.PayloadLength);
            Assert.AreEqual(ComputeSha256(view.Payload), metadata.Sha256);
            Assert.IsFalse(File.Exists(Path.Combine(_root, "player.meta.json")));

            await _service.BackupAsync("player");
            Assert.IsTrue(File.Exists(GetBackupPath("player", 1)));
            Assert.IsFalse(File.Exists(GetBackupPath("player", 2)));
        }

        [Test]
        public async Task NewFormatCanBeReadWithoutSidecar()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 11 }, schemaVersion: 1);

            Assert.IsFalse(File.Exists(Path.Combine(_root, "player.meta.json")));
            Assert.AreEqual(11, (await _service.LoadAsync<PlayerSave>("player", 1)).Level);
        }

        [Test]
        public async Task CorruptionIsDetected()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 7 }, schemaVersion: 1);
            File.WriteAllText(Path.Combine(_root, "player.json"), "{}");

            Assert.ThrowsAsync<InvalidDataException>(() => _service.LoadAsync<PlayerSave>("player", 1));
        }

        [TestCase("DocumentFormatVersion")]
        [TestCase("FormatVersion")]
        [TestCase("Slot")]
        [TestCase("SchemaVersion")]
        [TestCase("SavedAtUtc")]
        [TestCase("PayloadLength")]
        [TestCase("Sha256")]
        public async Task MetadataTamperingFailsExplicitly(string field)
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 7 }, schemaVersion: 1);
            var view = ReadFileView("player.json");
            switch (field)
            {
                case "DocumentFormatVersion":
                    view.FormatVersion++;
                    break;
                case "FormatVersion":
                    view.Metadata.FormatVersion++;
                    break;
                case "Slot":
                    view.Metadata.Slot = "other";
                    break;
                case "SchemaVersion":
                    view.Metadata.SchemaVersion++;
                    break;
                case "SavedAtUtc":
                    view.Metadata.SavedAtUtc = "2000-01-01T00:00:00.0000000Z";
                    break;
                case "PayloadLength":
                    view.Metadata.PayloadLength++;
                    break;
                case "Sha256":
                    view.Metadata.Sha256 = new string('0', 64);
                    break;
            }
            WriteFileView("player.json", view);

            Assert.ThrowsAsync<InvalidDataException>(() => _service.LoadAsync<PlayerSave>("player", 1));
            Assert.ThrowsAsync<InvalidDataException>(() => _service.GetMetadataAsync("player"));
        }

        [Test]
        public async Task LegacyPlaintextDualFileLoadsAndUpgradesOnNextSave()
        {
            WriteLegacySave(
                Path.Combine(_root, "player.json"),
                Path.Combine(_root, "player.meta.json"),
                "player",
                new PlayerSave { Level = 4, Name = "Legacy" },
                schemaVersion: 1);

            Assert.IsTrue(_service.Exists("player"));
            Assert.AreEqual(4, (await _service.LoadAsync<PlayerSave>("player", 1)).Level);
            Assert.AreEqual(0, (await _service.GetMetadataAsync("player")).FormatVersion);
            CollectionAssert.AreEquivalent(new[] { "player" }, await _service.ListSlotsAsync());

            await _service.SaveAsync("player", new PlayerSave { Level = 8 }, schemaVersion: 1);

            Assert.IsFalse(File.Exists(Path.Combine(_root, "player.meta.json")));
            Assert.AreEqual(SaveService.CurrentFormatVersion, ReadFileView("player.json").FormatVersion);
            Assert.AreEqual(8, (await _service.LoadAsync<PlayerSave>("player", 1)).Level);
        }

        [Test]
        public async Task LegacyEncryptedPayloadAndSidecarLoad()
        {
            var crypto = new LegacyXorCrypto();
            _service = new SaveService(rootPath: _root, crypto: crypto);
            WriteLegacySave(
                Path.Combine(_root, "player.json"),
                Path.Combine(_root, "player.meta.json"),
                "player",
                new PlayerSave { Level = 5, Name = "EncryptedLegacy" },
                schemaVersion: 1,
                crypto);

            Assert.IsTrue(_service.Exists("player"));
            Assert.AreEqual(5, (await _service.LoadAsync<PlayerSave>("player", 1)).Level);
            Assert.AreEqual(0, (await _service.GetMetadataAsync("player")).FormatVersion);
            await _service.BackupAsync("player");
            Assert.IsTrue(File.Exists(GetBackupPath("player", 1)));
            Assert.IsFalse(File.Exists(Path.Combine(_root, "Backups", "player.meta.json")));

            await _service.SaveAsync("player", new PlayerSave { Level = 6 }, schemaVersion: 1);
            Assert.IsFalse(File.Exists(Path.Combine(_root, "player.meta.json")));
            Assert.AreEqual(6, (await _service.LoadAsync<PlayerSave>("player", 1)).Level);
        }

        [Test]
        public async Task BackupRotatesTwoGenerationsAndRestoreUsesNewest()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 1 }, schemaVersion: 1);
            await _service.BackupAsync("player");
            await _service.SaveAsync("player", new PlayerSave { Level = 2 }, schemaVersion: 1);
            await _service.BackupAsync("player");

            Assert.IsTrue(File.Exists(GetBackupPath("player", 1)));
            Assert.IsTrue(File.Exists(GetBackupPath("player", 2)));
            await _service.SaveAsync("player", new PlayerSave { Level = 3 }, schemaVersion: 1);
            await _service.RestoreAsync("player");
            Assert.AreEqual(2, (await _service.LoadAsync<PlayerSave>("player", 1)).Level);

            await _service.SaveAsync("player", new PlayerSave { Level = 4 }, schemaVersion: 1);
            await _service.BackupAsync("player");
            await _service.RestoreAsync("player");
            Assert.AreEqual(4, (await _service.LoadAsync<PlayerSave>("player", 1)).Level);
        }

        [Test]
        public async Task DeletingASlotDoesNotDeleteAnotherSlotsLegacyBackup()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 1 }, schemaVersion: 1);
            await _service.BackupAsync("player");
            await _service.SaveAsync("player.1", new PlayerSave { Level = 9 }, schemaVersion: 1);
            WriteLegacySave(
                GetLegacyBackupPath("player.1.json"),
                GetLegacyBackupPath("player.1.meta.json"),
                "player.1",
                new PlayerSave { Level = 8 },
                schemaVersion: 1);

            _service.Delete("player");

            Assert.AreEqual(9, (await _service.LoadAsync<PlayerSave>("player.1", 1)).Level);
            Assert.IsTrue(File.Exists(GetLegacyBackupPath("player.1.json")));
            Assert.IsTrue(File.Exists(GetLegacyBackupPath("player.1.meta.json")));
            Assert.IsFalse(File.Exists(GetBackupPath("player", 1)));
        }

        [Test]
        public async Task CancelledBackupPreservesBothGenerations()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 1 }, schemaVersion: 1);
            await _service.BackupAsync("player");
            await _service.SaveAsync("player", new PlayerSave { Level = 2 }, schemaVersion: 1);
            await _service.BackupAsync("player");
            var newest = File.ReadAllBytes(GetBackupPath("player", 1));
            var older = File.ReadAllBytes(GetBackupPath("player", 2));
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            Assert.CatchAsync<OperationCanceledException>(() => _service.BackupAsync("player", cancellation.Token));

            CollectionAssert.AreEqual(newest, File.ReadAllBytes(GetBackupPath("player", 1)));
            CollectionAssert.AreEqual(older, File.ReadAllBytes(GetBackupPath("player", 2)));
            Assert.IsFalse(Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories).Any());
        }

        [Test]
        public async Task SlotCaseFollowsCaseInsensitiveFileSystems()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && !RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                Assert.Ignore("This case requires a case-insensitive file system.");

            await _service.SaveAsync("player", new PlayerSave { Level = 7 }, schemaVersion: 1);
            var operations = new List<Task>();
            for (var index = 0; index < 20; index++)
            {
                operations.Add(_service.SaveAsync(index % 2 == 0 ? "player" : "PLAYER", new PlayerSave { Level = index }, schemaVersion: 1));
                operations.Add(_service.LoadAsync<PlayerSave>(index % 2 == 0 ? "PLAYER" : "player", 1));
            }
            await Task.WhenAll(operations);

            Assert.That((await _service.LoadAsync<PlayerSave>("PLAYER", 1)).Level, Is.InRange(0, 19));
        }

        [Test]
        public async Task AuthenticatedSaveUsesStoredSlotContextAcrossCaseVariants()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && !RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                Assert.Ignore("This case requires a case-insensitive file system.");

            _service = new SaveService(rootPath: _root, crypto: new AesCbcHmacSaveCrypto(CreateKey(32)));
            await _service.SaveAsync("player", new PlayerSave { Level = 12 }, schemaVersion: 1);

            Assert.AreEqual(12, (await _service.LoadAsync<PlayerSave>("PLAYER", 1)).Level);
        }

        [Test]
        public async Task RestoreFallsBackToSecondGenerationWhenNewestIsMissing()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 1 }, schemaVersion: 1);
            await _service.BackupAsync("player");
            await _service.SaveAsync("player", new PlayerSave { Level = 2 }, schemaVersion: 1);
            await _service.BackupAsync("player");
            File.Delete(GetBackupPath("player", 1));
            await _service.SaveAsync("player", new PlayerSave { Level = 3 }, schemaVersion: 1);

            await _service.RestoreAsync("player");

            Assert.AreEqual(1, (await _service.LoadAsync<PlayerSave>("player", 1)).Level);
        }

        [Test]
        public async Task RestoreFallsBackToSecondGenerationWhenNewestIsCorrupt()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 1 }, schemaVersion: 1);
            await _service.BackupAsync("player");
            await _service.SaveAsync("player", new PlayerSave { Level = 2 }, schemaVersion: 1);
            await _service.BackupAsync("player");
            var newestPath = GetBackupPath("player", 1);
            var corrupt = ReadFileView(newestPath);
            corrupt.Payload[0] ^= 0xff;
            WriteFileView(newestPath, corrupt);
            await _service.SaveAsync("player", new PlayerSave { Level = 3 }, schemaVersion: 1);

            await _service.RestoreAsync("player");

            Assert.AreEqual(1, (await _service.LoadAsync<PlayerSave>("player", 1)).Level);
        }

        [Test]
        public async Task BackupRotationPreservesOlderGenerationWhenNewestIsCorrupt()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 1 }, schemaVersion: 1);
            await _service.BackupAsync("player");
            await _service.SaveAsync("player", new PlayerSave { Level = 2 }, schemaVersion: 1);
            await _service.BackupAsync("player");
            var newestPath = GetBackupPath("player", 1);
            var corrupt = ReadFileView(newestPath);
            corrupt.Payload[0] ^= 0xff;
            WriteFileView(newestPath, corrupt);
            await _service.SaveAsync("player", new PlayerSave { Level = 3 }, schemaVersion: 1);

            await _service.BackupAsync("player");
            File.Delete(newestPath);
            await _service.RestoreAsync("player");

            Assert.AreEqual(1, (await _service.LoadAsync<PlayerSave>("player", 1)).Level);
        }

        [Test]
        public async Task CorruptBackupDoesNotOverwriteCurrentSave()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 1 }, schemaVersion: 1);
            await _service.BackupAsync("player");
            await _service.SaveAsync("player", new PlayerSave { Level = 2 }, schemaVersion: 1);
            var currentPath = Path.Combine(_root, "player.json");
            var currentBytes = File.ReadAllBytes(currentPath);
            var backupPath = GetBackupPath("player", 1);
            var backup = ReadFileView(backupPath);
            backup.Payload[0] ^= 0xff;
            WriteFileView(backupPath, backup);

            Assert.ThrowsAsync<InvalidDataException>(() => _service.RestoreAsync("player"));
            CollectionAssert.AreEqual(currentBytes, File.ReadAllBytes(currentPath));
            Assert.AreEqual(2, (await _service.LoadAsync<PlayerSave>("player", 1)).Level);
        }

        [Test]
        public async Task LegacyDualFileBackupRestoresAsSingleFile()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 9 }, schemaVersion: 1);
            WriteLegacySave(
                GetLegacyBackupPath("player.json"),
                GetLegacyBackupPath("player.meta.json"),
                "player",
                new PlayerSave { Level = 6, Name = "Backup" },
                schemaVersion: 1);

            await _service.RestoreAsync("player");

            Assert.AreEqual(6, (await _service.LoadAsync<PlayerSave>("player", 1)).Level);
            Assert.IsFalse(File.Exists(Path.Combine(_root, "player.meta.json")));
            Assert.AreEqual(SaveService.CurrentFormatVersion, ReadFileView("player.json").FormatVersion);
            Assert.IsTrue(File.Exists(GetLegacyBackupPath("player.json")));
        }

        [Test]
        public async Task DeleteRemovesCurrentAndAllBackupFormats()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 1 }, schemaVersion: 1);
            await _service.BackupAsync("player");
            await _service.BackupAsync("player");
            WriteLegacySave(
                GetLegacyBackupPath("player.json"),
                GetLegacyBackupPath("player.meta.json"),
                "player",
                new PlayerSave { Level = 2 },
                schemaVersion: 1);

            _service.Delete("player");

            Assert.IsFalse(_service.Exists("player"));
            CollectionAssert.IsEmpty(await _service.ListSlotsAsync());
            Assert.IsFalse(File.Exists(Path.Combine(_root, "player.json")));
            Assert.IsFalse(File.Exists(GetBackupPath("player", 1)));
            Assert.IsFalse(File.Exists(GetBackupPath("player", 2)));
            Assert.IsFalse(File.Exists(GetLegacyBackupPath("player.json")));
            Assert.IsFalse(File.Exists(GetLegacyBackupPath("player.meta.json")));
        }

        [Test]
        public async Task ConcurrentSameSlotSavesAndReadsRemainValid()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 0 }, schemaVersion: 1);
            var operations = new List<Task>();
            for (var index = 0; index < 40; index++)
            {
                operations.Add(_service.SaveAsync("player", new PlayerSave { Level = index }, schemaVersion: 1));
                operations.Add(_service.LoadAsync<PlayerSave>("player", 1));
            }
            await Task.WhenAll(operations);

            var final = await _service.LoadAsync<PlayerSave>("player", 1);
            Assert.That(final.Level, Is.InRange(0, 39));
            Assert.IsFalse(Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories).Any());
        }

        [Test]
        public async Task MigrationChainUpgradesInMemoryAndExplicitSavePersists()
        {
            _service.RegisterMigration(1, 2, json => json.Replace("\"SchemaVersion\":1", "\"SchemaVersion\":2", StringComparison.Ordinal));
            _service.RegisterMigration(2, 3, json => json.Replace("\"SchemaVersion\":2", "\"SchemaVersion\":3", StringComparison.Ordinal));
            await _service.SaveAsync("player", new PlayerSave { Level = 3 }, schemaVersion: 1);

            var loaded = await _service.LoadAsync<PlayerSave>("player", expectedSchemaVersion: 3);
            var originalEnvelope = JsonUtility.FromJson<SaveEnvelope>(Encoding.UTF8.GetString(ReadFileView("player.json").Payload));

            Assert.AreEqual(3, loaded.Level);
            Assert.AreEqual(1, originalEnvelope.SchemaVersion);
            await _service.SaveAsync("player", loaded, schemaVersion: 3);
            var savedEnvelope = JsonUtility.FromJson<SaveEnvelope>(Encoding.UTF8.GetString(ReadFileView("player.json").Payload));
            Assert.AreEqual(3, savedEnvelope.SchemaVersion);
        }

        [Test]
        public async Task MigrationMustProduceDeclaredVersion()
        {
            _service.RegisterMigration(1, 2, json => json);
            await _service.SaveAsync("player", new PlayerSave(), schemaVersion: 1);

            await AssertThrowsAsync<SaveMigrationException>(async () =>
                await _service.LoadAsync<PlayerSave>("player", 2));
        }

        [Test]
        public async Task MigrationFailureReportsStepAndInnerException()
        {
            var inner = new InvalidOperationException("migration failed");
            _service.RegisterMigration(1, 2, json => throw inner);
            await _service.SaveAsync("player", new PlayerSave(), schemaVersion: 1);

            var exception = await AssertThrowsAsync<SaveMigrationException>(() =>
                _service.LoadAsync<PlayerSave>("player", expectedSchemaVersion: 2));

            Assert.AreEqual("player", exception.Slot);
            Assert.AreEqual(1, exception.FromVersion);
            Assert.AreEqual(2, exception.ToVersion);
            Assert.AreSame(inner, exception.InnerException);
        }

        [Test]
        public async Task MigrationCannotChangeStableEnvelopeFields()
        {
            _service.RegisterMigration(1, 2, json => json
                .Replace("\"SchemaVersion\":1", "\"SchemaVersion\":2", StringComparison.Ordinal)
                .Replace("\"Slot\":\"player\"", "\"Slot\":\"other\"", StringComparison.Ordinal));
            await _service.SaveAsync("player", new PlayerSave(), schemaVersion: 1);

            var exception = await AssertThrowsAsync<SaveMigrationException>(() =>
                _service.LoadAsync<PlayerSave>("player", expectedSchemaVersion: 2));

            Assert.AreEqual(1, exception.FromVersion);
            Assert.AreEqual(2, exception.ToVersion);
            Assert.That(exception.InnerException, Is.TypeOf<InvalidDataException>());
        }

        [Test]
        public void CancelledSaveLeavesNoTemporaryFile()
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            Assert.CatchAsync<OperationCanceledException>(() =>
                _service.SaveAsync("player", new PlayerSave(), schemaVersion: 1, cancellation.Token));
            Assert.IsFalse(_service.Exists("player"));
            Assert.IsFalse(Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories).Any());
        }

        [Test]
        public async Task AuthenticatedSaveRejectsWrongKeyAndSlotContext()
        {
            var key = CreateKey(32);
            var crypto = new AesCbcHmacSaveCrypto(key);
            _service = new SaveService(rootPath: _root, crypto: crypto);
            await _service.SaveAsync("player", new PlayerSave { Level = 12 }, schemaVersion: 1);
            Assert.AreEqual(12, (await _service.LoadAsync<PlayerSave>("player", 1)).Level);

            var wrongKeyService = new SaveService(rootPath: _root, crypto: new AesCbcHmacSaveCrypto(CreateKey(32).Select(value => (byte)(value ^ 0xff)).ToArray()));
            Assert.CatchAsync<CryptographicException>(() => wrongKeyService.LoadAsync<PlayerSave>("player", 1));

            File.Copy(Path.Combine(_root, "player.json"), Path.Combine(_root, "other.json"));
            Assert.CatchAsync<InvalidDataException>(() => _service.LoadAsync<PlayerSave>("other", 1));
        }

        [Test]
        public async Task BackupFilesAreNotListedAsSlots()
        {
            await _service.SaveAsync("player", new PlayerSave(), schemaVersion: 1);
            await _service.BackupAsync("player");
            await _service.SaveAsync("player.bak", new PlayerSave(), schemaVersion: 1);

            var slots = await _service.ListSlotsAsync();

            CollectionAssert.AreEquivalent(new[] { "player", "player.bak" }, slots);
        }

        [Test]
        public async Task MetadataSuffixSlotsAreRejected()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 7 }, schemaVersion: 1);

            Assert.ThrowsAsync<ArgumentException>(() => _service.SaveAsync("player.meta", new PlayerSave(), schemaVersion: 1));
            Assert.AreEqual(7, (await _service.LoadAsync<PlayerSave>("player", 1)).Level);
        }

        [Test]
        public void InvalidSlotsCannotEscapeSaveDirectory()
        {
            Assert.Throws<ArgumentException>(() => _service.Exists("../secret"));
        }

        [TestCase("CON")]
        [TestCase("COM1")]
        [TestCase("player.")]
        public void NonPortableSlotNamesAreRejected(string slot)
        {
            Assert.Throws<ArgumentException>(() => _service.Exists(slot));
        }

        [Test]
        public async Task NullSaveDataIsRejected()
        {
            await AssertThrowsAsync<ArgumentNullException>(async () =>
                await _service.SaveAsync<PlayerSave>("player", null!, schemaVersion: 1));

            Assert.IsFalse(_service.Exists("player"));
        }

        [Test]
        public async Task NullDataJsonIsRejected()
        {
            WriteLegacyRawSave(
                Path.Combine(_root, "player.json"),
                Path.Combine(_root, "player.meta.json"),
                "player",
                dataJson: "null",
                schemaVersion: 1);

            await AssertThrowsAsync<InvalidDataException>(async () =>
                await _service.LoadAsync<PlayerSave>("player", expectedSchemaVersion: 1));
        }

        [Test]
        public void InvalidOptionsAreRejected()
        {
            Assert.Throws<ArgumentException>(() => new SaveService(rootPath: " "));
            Assert.Throws<ArgumentOutOfRangeException>(() => new SaveService(
                rootPath: _root,
                options: new SaveServiceOptions { MaxFileBytes = 0 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => new SaveService(
                rootPath: _root,
                options: new SaveServiceOptions { MaxFileBytes = -1 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => new SaveService(
                rootPath: _root,
                options: new SaveServiceOptions { MaxFileBytes = (long)int.MaxValue + 1 }));
        }

        [Test]
        public async Task OversizedSaveIsRejectedWithoutWriting()
        {
            const long limit = 512;
            using var service = new SaveService(rootPath: _root, options: new SaveServiceOptions { MaxFileBytes = limit });

            var exception = await AssertThrowsAsync<SaveSizeLimitException>(() => service.SaveAsync(
                "player",
                new PlayerSave { Name = new string('x', 1024) },
                schemaVersion: 1));

            Assert.AreEqual("player", exception.Slot);
            Assert.AreEqual(limit, exception.Limit);
            Assert.That(exception.Actual, Is.GreaterThan(limit));
            Assert.IsFalse(File.Exists(Path.Combine(_root, "player.json")));
            Assert.IsFalse(Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories).Any());
        }

        [Test]
        public async Task OversizedFileIsRejectedBeforeParsing()
        {
            const long limit = 1024;
            using var service = new SaveService(rootPath: _root, options: new SaveServiceOptions { MaxFileBytes = limit });
            await service.SaveAsync("player", new PlayerSave(), schemaVersion: 1);
            var path = Path.Combine(_root, "player.json");
            var bytes = File.ReadAllBytes(path);
            Array.Resize(ref bytes, (int)limit + 1);
            File.WriteAllBytes(path, bytes);

            var exception = await AssertThrowsAsync<SaveSizeLimitException>(() =>
                service.LoadAsync<PlayerSave>("player", expectedSchemaVersion: 1));

            Assert.AreEqual("player", exception.Slot);
            Assert.AreEqual(limit, exception.Limit);
            Assert.AreEqual(limit + 1, exception.Actual);
        }

        [Test]
        public async Task ListSlotsIgnoresNonPortableFileNames()
        {
            await _service.SaveAsync("player", new PlayerSave(), schemaVersion: 1);
            File.WriteAllText(Path.Combine(_root, "CON.json"), "{}");
            File.WriteAllText(Path.Combine(_root, "player..json"), "{}");

            CollectionAssert.AreEqual(new[] { "player" }, await _service.ListSlotsAsync());
        }

        [Test]
        public async Task DisposeAsyncWaitsForActiveOperation()
        {
            using var serializer = new BlockingJsonSerializer();
            using var service = new SaveService(rootPath: _root, json: serializer);
            var save = Task.Run(() => service.SaveAsync("player", new PlayerSave(), schemaVersion: 1));
            try
            {
                Assert.IsTrue(serializer.Entered.Wait(TimeSpan.FromSeconds(5)), "The save operation did not reach serialization.");
                var disposal = service.DisposeAsync().AsTask();
                Assert.IsFalse(disposal.IsCompleted);

                serializer.Release.Set();
                await AssertThrowsAsync<OperationCanceledException>(() => save, allowDerived: true);
                await disposal;
                Assert.Throws<ObjectDisposedException>(() => service.Exists("player"));
            }
            finally
            {
                serializer.Release.Set();
                try
                {
                    await save;
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        [Test]
        public async Task DisposedServiceRejectsNewOperations()
        {
            _service.Dispose();

            Assert.Throws<ObjectDisposedException>(() => _service.Exists("player"));
            Assert.Throws<ObjectDisposedException>(() => _service.Delete("player"));
            Assert.Throws<ObjectDisposedException>(() => _service.RegisterMigration(1, 2, json => json));
            await AssertThrowsAsync<ObjectDisposedException>(() => _service.ListSlotsAsync());
            await AssertThrowsAsync<ObjectDisposedException>(() => _service.SaveAsync("player", new PlayerSave(), 1));
            await AssertThrowsAsync<ObjectDisposedException>(() => _service.LoadAsync<PlayerSave>("player", 1));
            await AssertThrowsAsync<ObjectDisposedException>(() => _service.GetMetadataAsync("player"));
            await AssertThrowsAsync<ObjectDisposedException>(() => _service.BackupAsync("player"));
            await AssertThrowsAsync<ObjectDisposedException>(() => _service.RestoreAsync("player"));
            await _service.DisposeAsync();
        }

        [Test]
        public async Task SlotLocksAreReleasedAfterOperations()
        {
            await _service.SaveAsync("player", new PlayerSave { Level = 1 }, schemaVersion: 1);
            await _service.LoadAsync<PlayerSave>("player", expectedSchemaVersion: 1);
            await _service.GetMetadataAsync("player");
            await _service.BackupAsync("player");
            await _service.RestoreAsync("player");
            _service.Delete("player");

            var field = typeof(SaveService).GetField("_locks", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var locks = (System.Collections.IDictionary)field.GetValue(_service)!;

            Assert.IsEmpty(locks);
        }

        [Test]
        public async Task DuplicateMigrationRegistrationIsRejected()
        {
            _service.RegisterMigration(1, 2, json => json);

            Assert.Throws<InvalidOperationException>(() => _service.RegisterMigration(1, 3, json => json));
        }

        [Test]
        public async Task CancellationDuringMigrationStopsTheChain()
        {
            using var cancellation = new CancellationTokenSource();
            var secondMigrationCalls = 0;
            _service.RegisterMigration(1, 2, json =>
            {
                cancellation.Cancel();
                return json.Replace("\"SchemaVersion\":1", "\"SchemaVersion\":2", StringComparison.Ordinal);
            });
            _service.RegisterMigration(2, 3, json =>
            {
                secondMigrationCalls++;
                return json.Replace("\"SchemaVersion\":2", "\"SchemaVersion\":3", StringComparison.Ordinal);
            });
            await _service.SaveAsync("player", new PlayerSave(), schemaVersion: 1);

            await AssertThrowsAsync<OperationCanceledException>(async () =>
                await _service.LoadAsync<PlayerSave>("player", expectedSchemaVersion: 3, cancellation.Token));

            Assert.AreEqual(0, secondMigrationCalls);
        }

        [Test]
        public async Task DataModuleShutdownDisposesResolvedServiceEvenWhenCanceled()
        {
            var services = new ServiceContainer();
            var module = new DataModule();
            module.ConfigureServices(services);
            var service = services.Resolve<ISaveService>();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            try
            {
                await AssertThrowsAsync<OperationCanceledException>(async () =>
                    await module.ShutdownAsync(cancellation.Token), allowDerived: true);
                await AssertThrowsAsync<ObjectDisposedException>(async () =>
                    await service.SaveAsync("player", new PlayerSave(), schemaVersion: 1));
                await module.ShutdownAsync(CancellationToken.None);
            }
            finally
            {
                services.Dispose();
            }
        }

        private static async Task<T> AssertThrowsAsync<T>(Func<Task> action, bool allowDerived = false) where T : Exception
        {
            Exception? caught = null;
            try
            {
                await action();
            }
            catch (Exception exception)
            {
                caught = exception;
            }

            Assert.That(caught, allowDerived ? Is.InstanceOf<T>() : Is.TypeOf<T>());
            return (T)caught!;
        }

        private SaveFileView ReadFileView(string path)
            => JsonUtility.FromJson<SaveFileView>(File.ReadAllText(Path.IsPathRooted(path) ? path : Path.Combine(_root, path)));

        private void WriteFileView(string path, SaveFileView view)
            => File.WriteAllText(Path.IsPathRooted(path) ? path : Path.Combine(_root, path), JsonUtility.ToJson(view));

        private string GetBackupPath(string slot, int generation)
            => Path.Combine(_root, "Backups", slot, $"{generation}.json");

        private string GetLegacyBackupPath(string fileName)
            => Path.Combine(_root, "Backups", fileName);

        private void WriteLegacyRawSave(
            string dataPath,
            string metadataPath,
            string slot,
            string dataJson,
            int schemaVersion)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dataPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(metadataPath)!);
            var timestamp = DateTime.UtcNow.ToString("O");
            var envelope = new LegacyEnvelopeView
            {
                SchemaVersion = schemaVersion,
                Slot = slot,
                SavedAtUtc = timestamp,
                DataJson = dataJson
            };
            var payload = Encoding.UTF8.GetBytes(JsonUtility.ToJson(envelope));
            var metadata = new LegacyMetadataView
            {
                SchemaVersion = schemaVersion,
                Slot = slot,
                SavedAtUtc = timestamp,
                PayloadLength = payload.LongLength,
                Sha256 = ComputeSha256(payload)
            };
            File.WriteAllBytes(dataPath, payload);
            File.WriteAllText(metadataPath, JsonUtility.ToJson(metadata));
        }

        private void WriteLegacySave(
            string dataPath,
            string metadataPath,
            string slot,
            PlayerSave data,
            int schemaVersion,
            ISaveCrypto crypto = null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dataPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(metadataPath)!);
            var timestamp = DateTime.UtcNow.ToString("O");
            var envelope = new LegacyEnvelopeView
            {
                SchemaVersion = schemaVersion,
                Slot = slot,
                SavedAtUtc = timestamp,
                DataJson = JsonUtility.ToJson(data)
            };
            var plaintext = Encoding.UTF8.GetBytes(JsonUtility.ToJson(envelope));
            var payload = crypto?.Protect(plaintext) ?? plaintext;
            var metadata = new LegacyMetadataView
            {
                SchemaVersion = schemaVersion,
                Slot = slot,
                SavedAtUtc = timestamp,
                PayloadLength = payload.LongLength,
                Sha256 = ComputeSha256(payload)
            };
            File.WriteAllBytes(dataPath, payload);
            File.WriteAllText(metadataPath, JsonUtility.ToJson(metadata));
        }

        private static string ComputeSha256(byte[] payload)
        {
            using var algorithm = SHA256.Create();
            return BitConverter.ToString(algorithm.ComputeHash(payload)).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static byte[] CreateKey(int length)
            => Enumerable.Range(0, length).Select(value => (byte)(value + 1)).ToArray();
    }

    public sealed class SaveCryptoTests
    {
        [Test]
        public void AuthenticatedRoundTripUsesAes256AndPkcs7()
        {
            using var crypto = new AesCbcHmacSaveCrypto(CreateKey(32));
            var plaintext = Encoding.UTF8.GetBytes("save payload");

            var protectedData = crypto.Protect(plaintext, "player", 1);
            var expectedLength = 1 + AesCbcHmacSaveCrypto.IvSize + AesCbcHmacSaveCrypto.TagSize + 16;

            Assert.AreEqual(expectedLength, protectedData.Length);
            Assert.AreEqual(AesCbcHmacSaveCrypto.FormatVersion, protectedData[0]);
            CollectionAssert.AreEqual(plaintext, crypto.Unprotect(protectedData, "player", 1));
        }

        [Test]
        public void ConstructorCopiesAndValidatesKey()
        {
            var key = CreateKey(32);
            var crypto = new AesCbcHmacSaveCrypto(key);
            for (var index = 0; index < key.Length; index++)
                key[index] = 0;
            var protectedData = crypto.Protect(Encoding.UTF8.GetBytes("payload"), "player", 1);

            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes("payload"), crypto.Unprotect(protectedData, "player", 1));
            Assert.Throws<ArgumentNullException>(() => new AesCbcHmacSaveCrypto(null!));
            Assert.Throws<ArgumentException>(() => new AesCbcHmacSaveCrypto(new byte[16]));
            Assert.Throws<ArgumentException>(() => new AesCbcHmacSaveCrypto(new byte[24]));
        }

        [Test]
        public void WrongKeyContextAndTamperingThrowCryptographicExceptionWithoutLeakingKey()
        {
            var key = CreateKey(32);
            var crypto = new AesCbcHmacSaveCrypto(key);
            var protectedData = crypto.Protect(Encoding.UTF8.GetBytes("payload"), "player", 1);
            var wrongKey = new AesCbcHmacSaveCrypto(CreateKey(32).Select(value => (byte)(value ^ 0xff)).ToArray());

            Assert.Catch<CryptographicException>(() => wrongKey.Unprotect(protectedData, "player", 1));
            Assert.Catch<CryptographicException>(() => crypto.Unprotect(protectedData, "other", 1));
            Assert.Catch<CryptographicException>(() => crypto.Unprotect(protectedData, "player", 2));
            Assert.Catch<CryptographicException>(() => crypto.Unprotect(protectedData, string.Empty, 1));
            Assert.Catch<CryptographicException>(() => crypto.Unprotect(protectedData, "player", 0));
            var exception = Assert.Catch<CryptographicException>(() => wrongKey.Unprotect(protectedData, "player", 1));
            Assert.That(exception!.Message, Does.Not.Contain(Convert.ToBase64String(key)));

            protectedData[1 + AesCbcHmacSaveCrypto.IvSize] ^= 0xff;
            Assert.Catch<CryptographicException>(() => crypto.Unprotect(protectedData, "player", 1));
        }

        [Test]
        public void LegacyCryptoInterfaceStillRoundTrips()
        {
            using var crypto = new AesCbcHmacSaveCrypto(CreateKey(32));
            var plaintext = Encoding.UTF8.GetBytes("legacy caller");

            CollectionAssert.AreEqual(plaintext, crypto.Unprotect(crypto.Protect(plaintext)));
        }

        [Test]
        public void MalformedProtectedDataIsRejected()
        {
            using var crypto = new AesCbcHmacSaveCrypto(CreateKey(32));
            var protectedData = crypto.Protect(Encoding.UTF8.GetBytes("payload"), "player", 1);

            Assert.Throws<ArgumentNullException>(() => crypto.Protect(null!));
            Assert.Throws<ArgumentNullException>(() => crypto.Unprotect(null!));
            Assert.Catch<CryptographicException>(() => crypto.Unprotect(Array.Empty<byte>(), "player", 1));
            Assert.Catch<CryptographicException>(() => crypto.Unprotect(new byte[49], "player", 1));

            protectedData[0]++;
            Assert.Catch<CryptographicException>(() => crypto.Unprotect(protectedData, "player", 1));
        }

        [Test]
        public void DisposeIsIdempotentAndPreventsFurtherUse()
        {
            var crypto = new AesCbcHmacSaveCrypto(CreateKey(32));

            crypto.Dispose();
            crypto.Dispose();

            Assert.Throws<ObjectDisposedException>(() => crypto.Protect(Array.Empty<byte>()));
            Assert.Throws<ObjectDisposedException>(() => crypto.Unprotect(Array.Empty<byte>()));
        }

        private static byte[] CreateKey(int length)
            => Enumerable.Range(0, length).Select(value => (byte)(value + 1)).ToArray();
    }
}

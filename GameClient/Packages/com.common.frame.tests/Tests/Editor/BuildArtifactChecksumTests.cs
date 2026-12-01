#nullable enable

using System;
using System.IO;
using System.Security.Cryptography;
using Frame.Editor;
using NUnit.Framework;

namespace Frame.Tests
{
    public sealed class BuildArtifactChecksumTests
    {
        private string _root = null!;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "FrameBuildChecksumTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }

        [Test]
        public void FileArtifactWritesStandardSha256Manifest()
        {
            var artifact = Path.Combine(_root, "game.exe");
            File.WriteAllBytes(artifact, new byte[] { 1, 2, 3, 4 });

            BuildArtifactChecksum.Write(artifact);

            var expected = $"{Hash(artifact)}  game.exe\n";
            Assert.AreEqual(expected, File.ReadAllText(artifact + ".sha256"));
        }

        [Test]
        public void DirectoryArtifactWritesSortedRelativeManifest()
        {
            var artifact = Path.Combine(_root, "Game.app");
            var nested = Path.Combine(artifact, "Contents", "Resources");
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(artifact, "Info.plist"), "plist");
            File.WriteAllText(Path.Combine(nested, "data.bin"), "data");

            BuildArtifactChecksum.Write(artifact);

            var expected = $"{Hash(Path.Combine(nested, "data.bin"))}  Contents/Resources/data.bin\n"
                + $"{Hash(Path.Combine(artifact, "Info.plist"))}  Info.plist\n";
            Assert.AreEqual(expected, File.ReadAllText(artifact + ".sha256"));
        }

        [Test]
        public void EmptyDirectoryWritesAnEmptyManifest()
        {
            var artifact = Path.Combine(_root, "Empty");
            Directory.CreateDirectory(artifact);

            BuildArtifactChecksum.Write(artifact);

            Assert.IsTrue(File.Exists(artifact + ".sha256"));
            Assert.IsEmpty(File.ReadAllText(artifact + ".sha256"));
        }

        [Test]
        public void MissingArtifactFailsInsteadOfSilentlySkippingChecksum()
        {
            var artifact = Path.Combine(_root, "missing");

            Assert.Throws<InvalidOperationException>(() => BuildArtifactChecksum.Write(artifact));
            Assert.IsFalse(File.Exists(artifact + ".sha256"));
        }

        private static string Hash(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty).ToLowerInvariant();
        }
    }
}

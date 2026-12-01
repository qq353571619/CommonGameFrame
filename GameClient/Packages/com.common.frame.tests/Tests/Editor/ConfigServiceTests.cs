#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Config;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Frame.Tests
{
    public sealed class ConfigServiceTests
    {
        private ConfigCatalog? _catalog;
        private FakeResourceService? _resources;
        private ConfigService? _service;

        [SetUp]
        public void SetUp()
        {
            _resources = new FakeResourceService();
            _catalog = ScriptableObject.CreateInstance<ConfigCatalog>();
            _resources.Set("Config/test", "{\"Value\":7}");
            _service = new ConfigService(_catalog, _resources, new ConfigImporterRegistry(new[] { new TestConfigImporter() }));
        }

        [TearDown]
        public void TearDown()
        {
            _service?.Dispose();
            _resources?.DisposeAssets();
            if (_catalog != null)
                Object.DestroyImmediate(_catalog);
        }

        [Test]
        public async Task EmptyCatalog_LoadsAnEmptySnapshotWithoutResources()
        {
            Assert.That(_service!.IsLoaded, Is.False);

            await _service.LoadAsync();

            Assert.That(_service.IsLoaded, Is.True);
            Assert.That(_service.LoadedTableCount, Is.Zero);
            Assert.That(_resources!.LoadCount, Is.Zero);
        }

        [Test]
        public async Task LoadAsync_ImportsAndExposesTypedAndNamedTables()
        {
            _catalog!.Tables.Add(ConfigTestSupport.CreateDescriptor("Items", typeof(TestConfigTable), "Test", "Config/test"));

            await _service!.LoadAsync();

            Assert.That(_service.IsLoaded, Is.True);
            Assert.That(_service.LoadedTableCount, Is.EqualTo(1));
            Assert.That(_service.GetTable<TestConfigTable>().Value, Is.EqualTo(7));
            Assert.That(_service.GetTable("Items"), Is.SameAs(_service.GetTable<TestConfigTable>()));
            Assert.That(_resources!.ReleaseCount, Is.EqualTo(1));
        }

        [Test]
        public async Task LoadAsync_CreatesCustomImporterFromCatalogType()
        {
            var descriptor = ConfigTestSupport.CreateDescriptor("Items", typeof(TestConfigTable), "Configured", "Config/test");
            descriptor.ImporterTypeName = typeof(ConfiguredTestImporter).FullName!;
            descriptor.ImporterAssemblyName = typeof(ConfiguredTestImporter).Assembly.GetName().Name;
            _catalog!.Tables.Add(descriptor);
            _service!.Dispose();
            _service = new ConfigService(_catalog, _resources!);

            await _service.LoadAsync();

            Assert.That(_service.GetTable<TestConfigTable>().Value, Is.EqualTo(7));
        }

        [Test]
        public async Task FailedReload_PreservesPreviousSnapshot()
        {
            var importer = new TestConfigImporter();
            _catalog!.Tables.Add(ConfigTestSupport.CreateDescriptor("Items", typeof(TestConfigTable), "Test", "Config/test"));
            _service!.Dispose();
            _service = new ConfigService(_catalog, _resources!, new ConfigImporterRegistry(new[] { importer }));
            await _service.LoadAsync();

            _resources!.Set("Config/test", "{\"Value\":9}");
            importer.Fail = true;
            Assert.ThrowsAsync<ConfigLoadException>(async () => await _service.LoadAsync());
            Assert.That(_service.GetTable<TestConfigTable>().Value, Is.EqualTo(7));

            importer.Fail = false;
            await _service.LoadAsync();
            Assert.That(_service.GetTable<TestConfigTable>().Value, Is.EqualTo(9));
            Assert.That(_resources.ReleaseCount, Is.EqualTo(3));
        }

        [Test]
        public async Task SharedJsonPath_IsLoadedOnce()
        {
            _catalog!.Tables.Add(ConfigTestSupport.CreateDescriptor("Items", typeof(TestConfigTable), "Test", "Config/test"));
            _catalog.Tables.Add(ConfigTestSupport.CreateDescriptor("Other", typeof(OtherTestConfigTable), "Test", "Config/test"));

            await _service!.LoadAsync();

            Assert.That(_resources!.LoadCount, Is.EqualTo(1));
            Assert.That(_service.GetTable<TestConfigTable>().Value, Is.EqualTo(7));
            Assert.That(_service.GetTable<OtherTestConfigTable>().Value, Is.EqualTo(7));
        }

        [Test]
        public void LoadAsync_WithCanceledToken_DoesNotLoadResources()
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            _catalog!.Tables.Add(ConfigTestSupport.CreateDescriptor("Items", typeof(TestConfigTable), "Test", "Config/test"));

            Assert.CatchAsync<OperationCanceledException>(async () => await _service!.LoadAsync(cancellation.Token));
            Assert.That(_resources!.LoadCount, Is.Zero);
            Assert.That(_service.IsLoaded, Is.False);
        }

        [Test]
        public void Validate_RejectsDuplicateNamesAndUnknownImporter()
        {
            _catalog!.Tables.Add(ConfigTestSupport.CreateDescriptor("Items", typeof(TestConfigTable), "Missing", "Config/test"));
            _catalog.Tables.Add(ConfigTestSupport.CreateDescriptor("Items", typeof(OtherTestConfigTable), "Missing", "Config/test"));

            var result = ConfigCatalogValidator.Validate(_catalog);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Errors, Has.Some.Contains("duplicated"));
            Assert.That(result.Errors, Has.Some.Contains("unknown importer"));
        }

        [Test]
        public async Task DisposeAsync_ClearsSnapshotAndIsIdempotent()
        {
            _catalog!.Tables.Add(ConfigTestSupport.CreateDescriptor("Items", typeof(TestConfigTable), "Test", "Config/test"));
            await _service!.LoadAsync();

            await _service.DisposeAsync();
            await _service.DisposeAsync();

            Assert.That(_service.IsLoaded, Is.False);
            Assert.That(_service.TryGetTable<TestConfigTable>(out _), Is.False);
        }
    }
}

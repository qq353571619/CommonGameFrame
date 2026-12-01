#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Frame.Config;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Frame.Tests
{
    public sealed class FakeLubanJsonNode
    {
        public string Json { get; private set; } = string.Empty;

        public static FakeLubanJsonNode Parse(string json)
            => new() { Json = json };
    }

    public sealed class FakeLubanNodeTable
    {
        public string Json { get; }

        public FakeLubanNodeTable(FakeLubanJsonNode node)
        {
            Json = node.Json;
        }
    }

    public sealed class FakeLubanLoadTable
    {
        public string Json { get; private set; } = string.Empty;

        public void LoadFromJson(string json)
        {
            Json = json;
        }
    }

    public sealed class FakeLubanTables
    {
        public FakeLubanNodeTable Item { get; }

        public FakeLubanTables(Func<string, FakeLubanJsonNode> loader)
        {
            Item = new FakeLubanNodeTable(loader("item_tbitem"));
        }
    }

    public sealed class LubanConfigImporterTests
    {
        private ConfigCatalog? _catalog;
        private FakeResourceService? _resources;
        private ConfigService? _service;

        [SetUp]
        public void SetUp()
        {
            _catalog = ScriptableObject.CreateInstance<ConfigCatalog>();
            _resources = new FakeResourceService();
            _service = new ConfigService(_catalog, _resources);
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
        public async Task SingleTable_WithLoadFromJson_IsSupported()
        {
            _resources!.Set("Config/item_tbitem", "{\"Value\":11}");
            _catalog!.Tables.Add(ConfigTestSupport.CreateDescriptor("Item", typeof(FakeLubanLoadTable), ConfigImporterIds.Luban, "Config/item_tbitem"));

            await _service!.LoadAsync();

            Assert.That(_service.GetTable<FakeLubanLoadTable>().Json, Is.EqualTo("{\"Value\":11}"));
        }

        [Test]
        public async Task SingleTable_WithJsonNodeConstructor_IsSupported()
        {
            _resources!.Set("Config/item_tbitem.json", "{\"Value\":12}");
            _catalog!.Tables.Add(ConfigTestSupport.CreateDescriptor("Item", typeof(FakeLubanNodeTable), ConfigImporterIds.Luban, "Config/item_tbitem.json"));

            await _service!.LoadAsync();

            Assert.That(_service.GetTable<FakeLubanNodeTable>().Json, Is.EqualTo("{\"Value\":12}"));
        }

        [Test]
        public async Task TablesLoader_LoadsAllConfiguredFilesAndResolvesLogicalName()
        {
            _resources!.Set("Config/item_tbitem.json", "{\"Value\":13}");
            _resources.Set("Config/common_tbglobalconfig.json", "{\"Value\":14}");
            _catalog!.Tables.Add(ConfigTestSupport.CreateDescriptor(
                "Tables",
                typeof(FakeLubanTables),
                ConfigImporterIds.Luban,
                "Config/item_tbitem.json",
                "Config/common_tbglobalconfig.json"));

            await _service!.LoadAsync();

            Assert.That(_service.GetTable<FakeLubanTables>().Item.Json, Is.EqualTo("{\"Value\":13}"));
            Assert.That(_resources.LoadCount, Is.EqualTo(2));
            Assert.That(_resources.ReleaseCount, Is.EqualTo(2));
        }

        [Test]
        public void Validate_ReportsUnsupportedGeneratedType()
        {
            _catalog!.Tables.Add(ConfigTestSupport.CreateDescriptor("Invalid", typeof(UnsupportedLubanTable), ConfigImporterIds.Luban, "Config/item"));

            var result = ConfigCatalogValidator.Validate(_catalog);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Errors, Has.Some.Contains("Luban type"));
        }

        public sealed class UnsupportedLubanTable
        {
        }
    }
}

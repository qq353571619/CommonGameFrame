#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Config;
using Frame.Resources;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Frame.Tests
{
    public sealed class TestConfigTable
    {
        public int Value;
    }

    public sealed class OtherTestConfigTable
    {
        public int Value;
    }

    public sealed class ConfiguredTestImporter : IConfigTableImporter
    {
        public string Id => "Configured";

        public void Validate(ConfigTableDefinition definition, ICollection<string> errors)
        {
        }

        public Task<object> ImportAsync(ConfigImportContext context, CancellationToken cancellationToken)
            => Task.FromResult<object>(new TestConfigTable
            {
                Value = JsonUtility.FromJson<TestConfigTable>(context.JsonText).Value
            });
    }

    internal sealed class TestConfigImporter : IConfigTableImporter
    {
        public string Id => "Test";
        public bool Fail { get; set; }

        public void Validate(ConfigTableDefinition definition, ICollection<string> errors)
        {
        }

        public Task<object> ImportAsync(ConfigImportContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Fail)
                throw new InvalidOperationException("Test import failure.");

            if (context.TableType == typeof(OtherTestConfigTable))
                return Task.FromResult<object>(new OtherTestConfigTable
                {
                    Value = JsonUtility.FromJson<OtherTestConfigTable>(context.JsonText).Value
                });

            return Task.FromResult<object>(JsonUtility.FromJson<TestConfigTable>(context.JsonText));
        }
    }

    internal static class ConfigTestSupport
    {
        internal static ConfigCatalog CreateCatalog(string id, Type type, params string[] jsonPaths)
        {
            var catalog = ScriptableObject.CreateInstance<ConfigCatalog>();
            catalog.Tables.Add(new ConfigTableDescriptor
            {
                Name = "TestTable",
                JsonPaths = new List<string>(jsonPaths),
                TableTypeName = type.FullName!,
                TableAssemblyName = type.Assembly.GetName().Name,
                ImporterId = id
            });
            return catalog;
        }

        internal static ConfigTableDescriptor CreateDescriptor(string name, Type type, string importerId, params string[] jsonPaths)
            => new()
            {
                Name = name,
                JsonPaths = new List<string>(jsonPaths),
                TableTypeName = type.FullName!,
                TableAssemblyName = type.Assembly.GetName().Name,
                ImporterId = importerId
            };
    }

    internal sealed class FakeAssetHandle<T> : IAssetHandle<T> where T : Object
    {
        private bool _released;

        internal FakeAssetHandle(string key, T asset, Action onRelease)
        {
            Key = key;
            Asset = asset;
            _onRelease = onRelease;
        }

        private readonly Action _onRelease;
        public string Key { get; }
        public T Asset { get; }
        public bool IsReleased => _released;

        public void Dispose()
        {
            if (_released)
                return;
            _released = true;
            _onRelease();
        }
    }

    internal sealed class FakeResourceService : IResourceService
    {
        private readonly Dictionary<string, TextAsset> _assets = new(StringComparer.Ordinal);
        private readonly Action _onRelease;

        internal FakeResourceService(Action? onRelease = null)
        {
            _onRelease = onRelease ?? (() => { });
        }

        public ResourceServiceStats Stats { get; } = new();
        public int LoadCount { get; private set; }
        public int ReleaseCount { get; private set; }

        internal void Set(string key, string json)
        {
            if (_assets.TryGetValue(key, out var previous))
                Object.DestroyImmediate(previous);
            _assets[key] = new TextAsset(json);
        }

        internal IReadOnlyCollection<TextAsset> Assets => _assets.Values;

        public Task<IAssetHandle<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken = default) where T : Object
        {
            cancellationToken.ThrowIfCancellationRequested();
            LoadCount++;
            if (!_assets.TryGetValue(key, out var asset))
                throw new InvalidOperationException($"Missing TextAsset '{key}'.");

            return Task.FromResult<IAssetHandle<T>>(new FakeAssetHandle<T>(key, (T)(Object)asset, () =>
            {
                ReleaseCount++;
                _onRelease();
            }));
        }

        public Task<IObjectHandle<GameObject>> InstantiateAsync(string key, Transform? parent = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ISceneHandle> LoadSceneAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task PreloadAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        internal void DisposeAssets()
        {
            foreach (var asset in _assets.Values)
                Object.DestroyImmediate(asset);
            _assets.Clear();
        }
    }
}

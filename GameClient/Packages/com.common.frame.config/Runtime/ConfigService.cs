#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Resources;
using UnityEngine;

namespace Frame.Config
{
    public interface IConfigService
    {
        bool IsLoaded { get; }
        int LoadedTableCount { get; }
        IReadOnlyCollection<string> TableNames { get; }
        Task LoadAsync(CancellationToken cancellationToken = default);
        T GetTable<T>() where T : class;
        bool TryGetTable<T>(out T? table) where T : class;
        object GetTable(string name);
    }

    public sealed class ConfigLoadException : Exception
    {
        public ConfigLoadException(string message, Exception? innerException = null, string? tableName = null)
            : base(message, innerException)
        {
            TableName = tableName;
        }

        public string? TableName { get; }
    }

    public sealed class ConfigService : IConfigService, IDisposable, IAsyncDisposable
    {
        private readonly ConfigCatalog _catalog;
        private readonly IResourceService _resources;
        private readonly ConfigImporterRegistry _importers;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Lazy<Task> _disposeTask;
        private ConfigSnapshot _snapshot = ConfigSnapshot.Empty;
        private bool _disposed;

        public ConfigService(ConfigCatalog catalog, IResourceService resources, ConfigImporterRegistry? importers = null)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _resources = resources ?? throw new ArgumentNullException(nameof(resources));
            _importers = importers ?? new ConfigImporterRegistry();
            _disposeTask = new Lazy<Task>(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public bool IsLoaded => _snapshot.IsLoaded;
        public int LoadedTableCount => _snapshot.Count;
        public IReadOnlyCollection<string> TableNames => _snapshot.TableNames;

        public void RegisterImporter(IConfigTableImporter importer)
            => _importers.Register(importer);

        public async Task LoadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                var validation = ConfigCatalogValidator.Validate(_catalog, _importers);
                if (!validation.IsValid)
                    throw new ConfigLoadException($"Config catalog is invalid:{Environment.NewLine}- {string.Join($"{Environment.NewLine}- ", validation.Errors)}");

                var jsonFiles = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var definition in validation.Tables)
                {
                    foreach (var path in definition.JsonPaths)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (jsonFiles.ContainsKey(path))
                            continue;

                        try
                        {
                            using var handle = await _resources.LoadAssetAsync<TextAsset>(path, cancellationToken);
                            var text = handle.Asset?.text;
                            if (string.IsNullOrWhiteSpace(text))
                                throw new InvalidOperationException("The TextAsset is empty.");
                            jsonFiles.Add(path, text);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception exception)
                        {
                            throw new ConfigLoadException($"Failed to load JSON '{path}' for config table '{definition.Name}'.", exception, definition.Name);
                        }
                    }
                }

                var entries = new Dictionary<string, object>(StringComparer.Ordinal);
                var entriesByType = new Dictionary<Type, object>();
                foreach (var definition in validation.Tables)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var definitionFiles = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var path in definition.JsonPaths)
                        definitionFiles.Add(path, jsonFiles[path]);

                    var context = new ConfigImportContext(definition, definitionFiles[definition.JsonPaths[0]], definitionFiles);
                    try
                    {
                        var importer = _importers.Resolve(definition);
                        var table = await importer.ImportAsync(context, cancellationToken);
                        if (table == null || !definition.TableType!.IsInstanceOfType(table))
                            throw new InvalidOperationException($"Importer '{definition.ImporterId}' returned '{table?.GetType().FullName ?? "null"}', expected '{definition.TableType!.FullName}'.");

                        entries.Add(definition.Name, table);
                        entriesByType.Add(definition.TableType!, table);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        throw new ConfigLoadException($"Failed to import config table '{definition.Name}' with importer '{definition.ImporterId}'.", exception, definition.Name);
                    }
                }

                _snapshot = new ConfigSnapshot(entries, entriesByType, isLoaded: true);
            }
            finally
            {
                _gate.Release();
            }
        }

        public T GetTable<T>() where T : class
            => TryGetTable<T>(out var table)
                ? table
                : throw new ConfigLoadException($"Config table '{typeof(T).FullName}' is not loaded.");

        public bool TryGetTable<T>(out T? table) where T : class
        {
            var found = _snapshot.TryGetType(typeof(T), out var value);
            table = found ? (T)value! : null;
            return found;
        }

        public object GetTable(string name)
        {
            if (name == null)
                throw new ArgumentNullException(nameof(name));
            return _snapshot.TryGetName(name, out var table)
                ? table
                : throw new ConfigLoadException($"Config table '{name}' is not loaded.");
        }

        public ValueTask DisposeAsync()
            => new(_disposeTask.Value);

        public void Dispose()
            => _ = _disposeTask.Value;

        private async Task DisposeCoreAsync()
        {
            await _gate.WaitAsync();
            try
            {
                if (_disposed)
                    return;
                _disposed = true;
                _snapshot = ConfigSnapshot.Empty;
            }
            finally
            {
                _gate.Release();
                _gate.Dispose();
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(ConfigService));
        }

        private sealed class ConfigSnapshot
        {
            internal static readonly ConfigSnapshot Empty = new(
                new Dictionary<string, object>(StringComparer.Ordinal),
                new Dictionary<Type, object>(),
                isLoaded: false);

            internal ConfigSnapshot(Dictionary<string, object> entries, Dictionary<Type, object> entriesByType, bool isLoaded)
            {
                Entries = entries;
                EntriesByType = entriesByType;
                TableNames = entries.Keys.ToArray();
                IsLoaded = isLoaded;
            }

            private Dictionary<string, object> Entries { get; }
            private Dictionary<Type, object> EntriesByType { get; }
            internal bool IsLoaded { get; }
            internal int Count => Entries.Count;
            internal IReadOnlyCollection<string> TableNames { get; }

            internal bool TryGetName(string name, out object table)
                => Entries.TryGetValue(name, out table!);

            internal bool TryGetType(Type type, out object table)
                => EntriesByType.TryGetValue(type, out table!);
        }
    }
}

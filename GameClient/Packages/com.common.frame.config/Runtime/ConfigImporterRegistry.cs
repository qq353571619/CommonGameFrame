#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace Frame.Config
{
    public sealed class ConfigImporterRegistry
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, IConfigTableImporter> _importers = new(StringComparer.Ordinal);

        public ConfigImporterRegistry()
        {
            Register(new LubanConfigImporter());
        }

        public ConfigImporterRegistry(IEnumerable<IConfigTableImporter> importers)
            : this()
        {
            if (importers == null)
                throw new ArgumentNullException(nameof(importers));

            foreach (var importer in importers)
                Register(importer);
        }

        public IReadOnlyCollection<string> ImporterIds
        {
            get
            {
                lock (_gate)
                    return _importers.Keys.ToArray();
            }
        }

        public void Register(IConfigTableImporter importer)
        {
            if (importer == null)
                throw new ArgumentNullException(nameof(importer));
            if (string.IsNullOrWhiteSpace(importer.Id))
                throw new ArgumentException("An importer id cannot be empty.", nameof(importer));

            lock (_gate)
            {
                if (!_importers.TryAdd(importer.Id, importer))
                    throw new InvalidOperationException($"Config importer '{importer.Id}' is already registered.");
            }
        }

        public bool TryGet(string id, out IConfigTableImporter importer)
        {
            lock (_gate)
                return _importers.TryGetValue(id, out importer!);
        }

        public IConfigTableImporter Resolve(string id)
            => TryGet(id, out var importer)
                ? importer
                : throw new InvalidOperationException($"Config importer '{id}' is not registered.");

        public bool TryResolve(ConfigTableDefinition definition, out IConfigTableImporter importer)
        {
            if (TryGet(definition.ImporterId, out importer))
                return true;

            if (string.IsNullOrWhiteSpace(definition.ImporterTypeName))
                return false;

            var type = ConfigTypeUtility.ResolveType(definition.ImporterTypeName, definition.ImporterAssemblyName);
            if (type == null || !type.IsClass || type.IsAbstract || !typeof(IConfigTableImporter).IsAssignableFrom(type))
                throw new InvalidOperationException($"Table '{definition.Name}' cannot resolve a concrete IConfigTableImporter type '{definition.ImporterTypeName}' in assembly '{definition.ImporterAssemblyName}'.");

            var instance = Activator.CreateInstance(type) as IConfigTableImporter
                ?? throw new InvalidOperationException($"Importer type '{type.FullName}' requires a public parameterless constructor.");
            if (!string.Equals(instance.Id, definition.ImporterId, StringComparison.Ordinal))
                throw new InvalidOperationException($"Configured importer id '{definition.ImporterId}' does not match '{type.FullName}.Id' ('{instance.Id}').");

            Register(instance);
            importer = instance;
            return true;
        }

        public IConfigTableImporter Resolve(ConfigTableDefinition definition)
            => TryResolve(definition, out var importer)
                ? importer
                : throw new InvalidOperationException($"Config importer '{definition.ImporterId}' is not registered or configured for table '{definition.Name}'.");
    }
}

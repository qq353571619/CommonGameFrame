#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.Config
{
    public static class ConfigCatalogValidator
    {
        public static ConfigCatalogValidationResult Validate(ConfigCatalog catalog, ConfigImporterRegistry? importers = null)
        {
            if (catalog == null)
                throw new ArgumentNullException(nameof(catalog));

            importers ??= new ConfigImporterRegistry();
            var errors = new List<string>();
            var tables = new List<ConfigTableDefinition>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            var types = new HashSet<Type>();

            if (catalog.Tables == null)
            {
                errors.Add("The catalog Tables list is null.");
                return new ConfigCatalogValidationResult(tables, errors);
            }

            for (var index = 0; index < catalog.Tables.Count; index++)
            {
                var descriptor = catalog.Tables[index];
                var label = $"Table[{index}]";
                if (descriptor == null)
                {
                    errors.Add($"{label} is null.");
                    continue;
                }
                if (!descriptor.Enabled)
                    continue;

                var startErrorCount = errors.Count;
                if (string.IsNullOrWhiteSpace(descriptor.Name))
                    errors.Add($"{label} has no name.");
                else if (!names.Add(descriptor.Name))
                    errors.Add($"Table name '{descriptor.Name}' is duplicated.");

                if (descriptor.JsonPaths == null || descriptor.JsonPaths.Count == 0)
                {
                    errors.Add($"Table '{descriptor.Name}' has no JSON paths.");
                }
                else
                {
                    var paths = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var path in descriptor.JsonPaths)
                    {
                        if (!ConfigPathUtility.IsValid(path))
                            errors.Add($"Table '{descriptor.Name}' has invalid JSON path '{path}'.");
                        else if (!paths.Add(path))
                            errors.Add($"Table '{descriptor.Name}' repeats JSON path '{path}'.");
                    }
                }

                var definition = descriptor.ToDefinition();
                var type = definition.TableType;
                if (type == null)
                {
                    errors.Add($"Table '{descriptor.Name}' cannot resolve type '{definition.TableTypeName}' in assembly '{definition.TableAssemblyName}'.");
                }
                else if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters)
                {
                    errors.Add($"Table '{descriptor.Name}' type '{type.FullName}' must be a concrete non-generic class.");
                }
                else if (!types.Add(type))
                {
                    errors.Add($"Table type '{type.FullName}' is configured more than once.");
                }

                if (string.IsNullOrWhiteSpace(definition.ImporterId))
                {
                    errors.Add($"Table '{descriptor.Name}' has no importer id.");
                }
                else if (!importers.TryResolve(definition, out var importer))
                {
                    errors.Add($"Table '{descriptor.Name}' references unknown importer '{definition.ImporterId}'.");
                }
                else if (errors.Count == startErrorCount)
                {
                    try
                    {
                        importer.Validate(definition, errors);
                    }
                    catch (Exception exception)
                    {
                        errors.Add($"Importer '{definition.ImporterId}' failed validation for table '{descriptor.Name}': {exception.Message}");
                    }
                }

                if (errors.Count == startErrorCount)
                    tables.Add(definition);
            }

            return new ConfigCatalogValidationResult(tables, errors);
        }
    }
}

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Frame.Config
{
    [Serializable]
    public sealed class ConfigTableDescriptor
    {
        public string Name = string.Empty;
        public List<string> JsonPaths = new();
        public string TableTypeName = string.Empty;
        public string TableAssemblyName = string.Empty;
        public string ImporterId = ConfigImporterIds.Luban;
        public string ImporterTypeName = string.Empty;
        public string ImporterAssemblyName = string.Empty;
        public bool Enabled = true;

        internal ConfigTableDefinition ToDefinition()
        {
            var paths = JsonPaths?.ToArray() ?? Array.Empty<string>();
            return new ConfigTableDefinition(
                Name,
                paths,
                TableTypeName,
                TableAssemblyName,
                ImporterId,
                ImporterTypeName,
                ImporterAssemblyName,
                ConfigTypeUtility.ResolveType(TableTypeName, TableAssemblyName));
        }
    }

    public sealed class ConfigTableDefinition
    {
        internal ConfigTableDefinition(
            string name,
            IReadOnlyList<string> jsonPaths,
            string tableTypeName,
            string tableAssemblyName,
            string importerId,
            string importerTypeName,
            string importerAssemblyName,
            Type? tableType)
        {
            Name = name;
            JsonPaths = jsonPaths;
            TableTypeName = tableTypeName;
            TableAssemblyName = tableAssemblyName;
            ImporterId = importerId;
            ImporterTypeName = importerTypeName;
            ImporterAssemblyName = importerAssemblyName;
            TableType = tableType;
        }

        public string Name { get; }
        public IReadOnlyList<string> JsonPaths { get; }
        public string TableTypeName { get; }
        public string TableAssemblyName { get; }
        public string ImporterId { get; }
        public string ImporterTypeName { get; }
        public string ImporterAssemblyName { get; }
        public Type? TableType { get; }
    }

    [CreateAssetMenu(menuName = "Common Frame/Config Catalog", fileName = "ConfigCatalog")]
    public sealed class ConfigCatalog : ScriptableObject
    {
        public const string ResourcePath = "ConfigCatalog";
        public List<ConfigTableDescriptor> Tables = new();

        public static ConfigCatalog? Load()
            => UnityEngine.Resources.Load<ConfigCatalog>(ResourcePath);
    }

    public sealed class ConfigCatalogValidationResult
    {
        internal ConfigCatalogValidationResult(IReadOnlyList<ConfigTableDefinition> tables, IReadOnlyList<string> errors)
        {
            Tables = tables;
            Errors = errors;
        }

        public IReadOnlyList<ConfigTableDefinition> Tables { get; }
        public IReadOnlyList<string> Errors { get; }
        public bool IsValid => Errors.Count == 0;
    }

    internal static class ConfigTypeUtility
    {
        internal static Type? ResolveType(string typeName, string assemblyName)
        {
            if (string.IsNullOrWhiteSpace(typeName))
                return null;

            try
            {
                var qualifiedName = string.IsNullOrWhiteSpace(assemblyName)
                    ? typeName
                    : $"{typeName}, {assemblyName}";
                return Type.GetType(qualifiedName, throwOnError: false);
            }
            catch (Exception exception) when (exception is ArgumentException or TypeLoadException or FileNotFoundException)
            {
                return null;
            }
        }
    }

    internal static class ConfigPathUtility
    {
        internal static bool IsValid(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path != path.Trim() || path.Contains('\\') || path.Contains(':'))
                return false;

            var segments = path.Split('/');
            if (segments.Length == 0)
                return false;

            foreach (var segment in segments)
            {
                if (segment.Length == 0 || segment is "." or "..")
                    return false;
            }

            return true;
        }
    }
}

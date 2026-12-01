#nullable enable

using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Frame.Config.Editor
{
    public static class ConfigCatalogEditorUtility
    {
        public const string CatalogPath = "Assets/_Project/Resources/ConfigCatalog.asset";

        public static ConfigCatalog EnsureCatalog()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CatalogPath)!);
            var catalog = AssetDatabase.LoadAssetAtPath<ConfigCatalog>(CatalogPath);
            if (catalog != null)
                return catalog;

            catalog = ScriptableObject.CreateInstance<ConfigCatalog>();
            AssetDatabase.CreateAsset(catalog, CatalogPath);
            AssetDatabase.SaveAssets();
            return catalog;
        }

        public static IReadOnlyList<string> ValidateAssets(ConfigCatalog catalog)
        {
            var errors = new List<string>();
            if (catalog.Tables == null)
                return errors;

            foreach (var table in catalog.Tables)
            {
                if (table == null || !table.Enabled || table.JsonPaths == null)
                    continue;

                foreach (var path in table.JsonPaths)
                {
                    var assetPath = path.EndsWith(".json", System.StringComparison.OrdinalIgnoreCase)
                        ? $"Assets/{path}"
                        : $"Assets/{path}.json";
                    if (AssetDatabase.LoadAssetAtPath<TextAsset>(assetPath) == null)
                        errors.Add($"Table '{table.Name}' cannot find TextAsset at '{assetPath}'.");
                }
            }

            return errors;
        }
    }
}

#nullable enable

using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Frame.Config.Editor
{
    public sealed class ConfigCatalogWindow : EditorWindow
    {
        private ConfigCatalog? _catalog;
        private IReadOnlyList<string> _errors = Array.Empty<string>();

        [MenuItem("Common Frame/Config Catalog", priority = 25)]
        public static void Open()
        {
            var window = GetWindow<ConfigCatalogWindow>("Config Catalog");
            window.minSize = new Vector2(640f, 420f);
            window.OnEnable();
            window.Show();
        }

        private void OnEnable()
        {
            _catalog = AssetDatabase.LoadAssetAtPath<ConfigCatalog>(ConfigCatalogEditorUtility.CatalogPath)
                        ?? ConfigCatalogEditorUtility.EnsureCatalog();
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("Configuration Tables", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Each entry maps a generated script type to one JSON file, or to all JSON files required by a Luban Tables class. JSON paths are resource keys without the Assets prefix; the .json extension is optional.",
                MessageType.Info);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Open Default Catalog"))
                    _catalog = ConfigCatalogEditorUtility.EnsureCatalog();
                if (GUILayout.Button("Validate"))
                    Validate();
            }

            if (_catalog == null)
                return;

            var serialized = new SerializedObject(_catalog);
            var tables = serialized.FindProperty("Tables");
            if (tables != null)
                EditorGUILayout.PropertyField(tables, includeChildren: true);
            serialized.ApplyModifiedProperties();

            EditorGUILayout.LabelField("Registered Importers", "Luban");
            EditorGUILayout.HelpBox("Custom importer ids must be registered on ConfigService before LoadAsync runs.", MessageType.None);
            if (_errors.Count > 0)
            {
                EditorGUILayout.HelpBox(string.Join("\n", _errors), MessageType.Error);
            }
            else
            {
                EditorGUILayout.HelpBox("No validation errors.", MessageType.None);
            }
        }

        private void Validate()
        {
            if (_catalog == null)
                return;

            var registry = new ConfigImporterRegistry();
            var result = ConfigCatalogValidator.Validate(_catalog, registry);
            var errors = new List<string>(result.Errors);
            errors.AddRange(ConfigCatalogEditorUtility.ValidateAssets(_catalog));
            _errors = errors;
            EditorUtility.SetDirty(_catalog);
            AssetDatabase.SaveAssets();
        }
    }
}

#nullable enable

using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Frame.Config.Editor
{
    /// <summary>
    /// 配置表清单的编辑窗口：直接复用 Inspector 的属性绘制，并额外提供「校验」按钮。
    /// </summary>
    /// <remarks>
    /// 之所以不自己画一套表格 UI：清单结构就是普通的可序列化列表，用 <see cref="SerializedObject"/>
    /// 走 Unity 原生绘制可以免费获得拖拽、撤销、多选编辑等能力，也能保证与资产实际序列化格式一致。
    /// 窗口只加了一层「校验」——因为运行时与编辑器两套校验逻辑分散在不同程序集，人工逐个核对不现实。
    /// </remarks>
    public sealed class ConfigCatalogWindow : EditorWindow
    {
        /// <summary>当前编辑的清单。为 <c>null</c> 时窗口只显示提示，不做绘制。</summary>
        private ConfigCatalog? _catalog;

        /// <summary>最近一次校验的错误。窗口重绘时直接读它，避免每帧重新校验。</summary>
        private IReadOnlyList<string> _errors = Array.Empty<string>();

        /// <summary>
        /// 菜单入口：打开（或聚焦）配置清单窗口。priority 25 让它排在常用工具之后，不与资源导入类菜单抢位置。
        /// </summary>
        /// <remarks>
        /// 菜单项特性挂在 <see cref="Open"/> 上，实际的窗口创建逻辑也在它里面；
        /// 之所以不用 <see cref="InitializeOnLoadMethod"/> 之类的自动入口，是因为这个窗口属于人工编辑工具，
        /// 不该在编辑器启动时就被创建。
        /// </remarks>
        [MenuItem("Common Frame/Config Catalog", priority = 25)]
        public static void Open()
        {
            // GetWindow 会复用已打开的窗口，避免重复开出多个实例互相覆盖编辑结果。
            var window = GetWindow<ConfigCatalogWindow>("Config Catalog");

            // 最小尺寸按「三列路径 + 错误区」估算，太小会让路径输入框挤成一条缝。
            window.minSize = new Vector2(640f, 420f);

            // GetWindow 在窗口已存在时不会触发 OnEnable，这里手动调用一次，保证 _catalog 一定被初始化。
            window.OnEnable();
            window.Show();
        }

        /// <summary>窗口启用/聚焦时定位清单资产，缺失则创建。</summary>
        private void OnEnable()
        {
            // 先按固定路径找；找不到就创建一份，保证窗口永远有可编辑对象（首次使用的引导作用）。
            _catalog = AssetDatabase.LoadAssetAtPath<ConfigCatalog>(ConfigCatalogEditorUtility.CatalogPath)
                        ?? ConfigCatalogEditorUtility.EnsureCatalog();
        }

        /// <summary>绘制窗口内容。</summary>
        private void OnGUI()
        {
            // 顶部固定三段说明：标题、字段含义、以及两个操作按钮。
            EditorGUILayout.LabelField("Configuration Tables", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Each entry maps a generated script type to one JSON file, or to all JSON files required by a Luban Tables class. JSON paths are resource keys without the Assets prefix; the .json extension is optional.",
                MessageType.Info);

            // 横向布局让两个按钮并排；using 保证布局作用域在离开时正确结束。
            using (new EditorGUILayout.HorizontalScope())
            {
                // 重新载入默认路径的清单：编辑过程中资产被移动或替换时，用来恢复编辑对象。
                if (GUILayout.Button("Open Default Catalog"))
                    _catalog = ConfigCatalogEditorUtility.EnsureCatalog();

                // 校验只更新 _errors，不阻断绘制——历史错误要一直显示到下一次校验。
                if (GUILayout.Button("Validate"))
                    Validate();
            }

            // 没有清单可编辑时提前返回，避免下面 SerializedObject 构造时抛空引用。
            if (_catalog == null)
                return;

            // 用 SerializedObject 绘制而不是直接改 catalog.Tables：前者自带撤销/重做与脏标记。
            var serialized = new SerializedObject(_catalog);

            // 按字段名查找，而不是按索引：字段顺序变化时不会把编辑内容错位写到别的字段上。
            var tables = serialized.FindProperty("Tables");
            if (tables != null)

                // includeChildren: true 让嵌套的 ConfigTableDescriptor 也走默认绘制，不必手写每个子字段。
                EditorGUILayout.PropertyField(tables, includeChildren: true);

            // 立即应用修改：窗口是长期打开的，延迟应用会让「校验」读到旧值。
            serialized.ApplyModifiedProperties();

            // 这里硬编码 "Luban" 与运行时注册表的内置项对应；自定义导入器需在运行时注册，编辑器无法感知。
            EditorGUILayout.LabelField("Registered Importers", "Luban");

            // 提前说明这一点，避免用户以为「在清单里填了导入器类型名就一定可用」。
            EditorGUILayout.HelpBox("Custom importer ids must be registered on ConfigService before LoadAsync runs.", MessageType.None);

            // 有错显示红色错误块，无错显示中性提示——不用弹窗，避免每次校验都要点一次确定。
            if (_errors.Count > 0)
            {
                EditorGUILayout.HelpBox(string.Join("\n", _errors), MessageType.Error);
            }
            else
            {
                EditorGUILayout.HelpBox("No validation errors.", MessageType.None);
            }
        }

        /// <summary>执行校验：运行时规则 + 编辑器资源检查，两套结果合并显示。</summary>
        private void Validate()
        {
            // 没有清单就没有可校验对象。按钮在无清单时也会显示，因此需要防御。
            if (_catalog == null)
                return;

            // 编辑器里用新建的空注册表：只含内置 Luban 导入器，自定义导入器无法在此阶段解析。
            var registry = new ConfigImporterRegistry();
            var result = ConfigCatalogValidator.Validate(_catalog, registry);

            // 先复制一份再追加：ConfigCatalogValidationResult.Errors 是只读集合，不能直接 AddRange。
            var errors = new List<string>(result.Errors);

            // 追加「资源是否存在」的检查结果，两类错误在同一个列表里展示，用户不必分两次看。
            errors.AddRange(ConfigCatalogEditorUtility.ValidateAssets(_catalog));
            _errors = errors;

            // 标记资产为脏并保存：否则校验过程中对清单的自动修正（例如补齐字段）不会被持久化。
            EditorUtility.SetDirty(_catalog);
            AssetDatabase.SaveAssets();
        }
    }
}

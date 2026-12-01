#nullable enable

using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Frame.Config.Editor
{
    /// <summary>
    /// 编辑器侧的清单工具：确保资产存在、以及在没有进入 Play 模式的情况下检查 JSON 资源是否齐全。
    /// </summary>
    /// <remarks>
    /// 与运行时的 <see cref="ConfigCatalogValidator"/> 互补：那边校验「配置项本身是否自洽」，
    /// 这边校验「配置指向的资源在工程里是否真的存在」——后者只能通过 AssetDatabase 完成，
    /// 因此必须留在 Editor 程序集里，不能被打进包体。
    /// </remarks>
    public static class ConfigCatalogEditorUtility
    {
        /// <summary>清单资产的固定路径。放在 Resources 下，运行时才能用 <see cref="ConfigCatalog.ResourcePath"/> 加载到。</summary>
        public const string CatalogPath = "Assets/_Project/Resources/ConfigCatalog.asset";

        /// <summary>确保清单资产存在：不存在就创建一份空清单。</summary>
        /// <returns>已存在的或新建的清单。</returns>
        /// <remarks>
        /// 菜单项与窗口初始化都会调用它，因此必须是幂等的。这里用 <c>LoadAssetAtPath</c> 而不是
        /// <c>Resources.Load</c>：编辑器里前者不受「是否已进入播放模式」限制。
        /// </remarks>
        public static ConfigCatalog EnsureCatalog()
        {
            // 目录可能还不存在（新工程第一次使用），先建目录再创建资产，否则 CreateAsset 会失败。
            Directory.CreateDirectory(Path.GetDirectoryName(CatalogPath)!);
            var catalog = AssetDatabase.LoadAssetAtPath<ConfigCatalog>(CatalogPath);
            if (catalog != null)
                return catalog;

            catalog = ScriptableObject.CreateInstance<ConfigCatalog>();
            AssetDatabase.CreateAsset(catalog, CatalogPath);
            AssetDatabase.SaveAssets();
            return catalog;
        }

        /// <summary>检查清单里每一条 JSON 路径在工程中是否有对应的 <see cref="TextAsset"/>。</summary>
        /// <param name="catalog">要检查的清单。</param>
        /// <returns>错误描述列表；为空表示资源齐全。</returns>
        /// <remarks>
        /// 只做「存在性」检查，不解析内容：解析是运行时导入器的事，编辑器里解析一遍既慢又可能与运行时行为不一致。
        /// </remarks>
        public static IReadOnlyList<string> ValidateAssets(ConfigCatalog catalog)
        {
            var errors = new List<string>();

            // Tables 为 null 说明资产被手改坏了，这里返回空列表而不是抛异常——调用方是编辑器窗口，不该因此崩掉。
            if (catalog.Tables == null)
                return errors;

            foreach (var table in catalog.Tables)
            {
                // 与运行时校验器保持一致：未启用、无路径或空条目的表都跳过。
                if (table == null || !table.Enabled || table.JsonPaths == null)
                    continue;

                foreach (var path in table.JsonPaths)
                {
                    // 路径允许省略扩展名，这里补齐后再去 AssetDatabase 查，和资源加载的实际行为对齐。
                    var assetPath = path.EndsWith(".json", System.StringComparison.OrdinalIgnoreCase)
                        ? $"Assets/{path}"
                        : $"Assets/{path}.json";

                    // 查不到就把「实际查找的路径」写进错误里，用户可以直接复制去修配置。
                    if (AssetDatabase.LoadAssetAtPath<TextAsset>(assetPath) == null)
                        errors.Add($"Table '{table.Name}' cannot find TextAsset at '{assetPath}'.");
                }
            }

            return errors;
        }
    }
}

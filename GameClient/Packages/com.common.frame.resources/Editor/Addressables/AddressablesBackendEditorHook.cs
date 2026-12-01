#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using Frame.Resources.Editor;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;

namespace Frame.Resources.Addressables.Editor
{
    /// <summary>
    /// Addressables 后端的编辑器钩子：把 Addressables 的工程设置调整到本框架要求的状态。
    /// </summary>
    /// <remarks>
    /// 这些开关不是「优化项」而是「正确性前提」：
    /// 关闭 JSON catalog 或远端 catalog，热更之后客户端根本拿不到可解析的目录；
    /// 开启「启动时自动更新 catalog」，Addressables 会在我们之外抢先更新，导致版本指针与实际内容不一致。
    /// 因此 <see cref="Prepare"/> 每次都会把它们强制改回正确值。
    /// </remarks>
    public sealed class AddressablesBackendEditorHook : IResourceBackendEditorHook
    {
        /// <summary>后端类型。</summary>
        public ResourceBackend Backend => ResourceBackend.Addressables;

        /// <summary>
        /// 把 Addressables 设置调整到本框架要求的状态。幂等。
        /// </summary>
        /// <exception cref="InvalidOperationException">无法创建设置资产时抛出。</exception>
        /// <remarks>
        /// <c>create: true</c> 会在没有设置资产时自动创建：新工程第一次打开资源窗口就能直接工作，
        /// 不需要用户先去点 Addressables 的初始化菜单。
        /// </remarks>
        public void Prepare()
        {
            // 允许自动创建，否则新工程里这里永远是 null，所有构建都会失败。
            if (AddressableAssetSettingsDefaultObject.GetSettings(create: true) == null)
                throw new InvalidOperationException("Addressables settings could not be created.");
            var settings = AddressableAssetSettingsDefaultObject.Settings!;
            // 必须生成远端 catalog：热更需要按版本下载并加载它。
            settings.BuildRemoteCatalog = true;
            // 必须是 JSON 格式：二进制 catalog 无法按版本号显式指定文件名。
            settings.EnableJsonCatalog = true;
            // 不把 catalog 打进包内本地缓存：我们要求 catalog 来自版本目录，避免新旧混用。
            settings.BundleLocalCatalog = false;
            var config = ResourceProviderConfigUtility.LoadConfig();
            // 启用受管热更时必须关掉 Addressables 的启动自动更新，
            // 否则它会在我们不知情的情况下把 catalog 指到最新版本，破坏「指针最后改」的语义。
            settings.DisableCatalogUpdateOnStartup = config?.Update.Enabled == true;
            // 标记脏并交给上层保存：这里不直接 SaveAssets，避免在批量构建中被频繁触发。
            EditorUtility.SetDirty(settings);
        }

        /// <summary>
        /// 检查 Addressables 工程配置。
        /// </summary>
        /// <param name="errors">阻断性问题。</param>
        /// <param name="warnings">提示性问题。</param>
        /// <exception cref="InvalidOperationException">设置资产无法创建时抛出。</exception>
        /// <remarks>
        /// 先调用 <see cref="Prepare"/> 把可自动修复的项修好，再检查剩下的「内容层面」问题：
        /// 分组schema 缺失、GUID 失效、地址重复。这样用户点一次检查就能看到真正需要人工处理的问题。
        /// </remarks>
        public void Validate(List<string> errors, List<string> warnings)
        {
            // 先自动修复设置项，避免把可自动解决的问题报给用户。
            Prepare();
            var settings = AddressableAssetSettingsDefaultObject.Settings!;
            // 地址表用于检测重复地址。忽略大小写：Addressables 的地址解析不区分大小写。
            var addresses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var entryCount = 0;
            // 遍历所有分组与条目。
            foreach (var group in settings.groups)
            {
                // 没有 schema 的分组在构建时会被静默跳过，是典型的「资源莫名缺失」原因。
                if (group.Schemas.Count == 0)
                    errors.Add($"Addressable group '{group.Name}' has no schemas and will not be included in the build.");
                foreach (var entry in group.entries)
                {
                    entryCount++;
                    // GUID 找不到资产：通常是删除了资源但没清理 Addressables 条目。
                    var assetPath = AssetDatabase.GUIDToAssetPath(entry.guid);
                    if (string.IsNullOrEmpty(assetPath))
                        errors.Add($"Addressable '{entry.address}' references a missing asset GUID {entry.guid}.");
                    // 重复地址不会报错但只有一个能生效，属于难以排查的问题，因此报 warning。
                    if (!addresses.TryAdd(entry.address, assetPath))
                        warnings.Add($"Addressable address '{entry.address}' is used by multiple assets.");
                }
            }
            // 完全没有条目说明工程还没配资源，属于「能构建但跑不起来」的情况。
            if (entryCount == 0)
                warnings.Add("Addressables has no entries. Menu, gameplay and UI content cannot be loaded yet.");
            var config = ResourceProviderConfigUtility.LoadConfig();
            if (config?.Update.Enabled == true)
            {
                // 以下三项都是热更的正确性前提，缺一不可，因此报 error 而不是 warning。
                if (!settings.DisableCatalogUpdateOnStartup)
                    errors.Add("Disable Addressables automatic catalog updates when managed resource updates are enabled.");
                if (!settings.EnableJsonCatalog)
                    errors.Add("Addressables JSON catalogs are required for explicit-version resource updates.");
                if (!settings.BuildRemoteCatalog)
                    errors.Add("Addressables remote catalogs are required for managed resource updates.");
            }
        }

        /// <summary>
        /// 构建 Addressables 内容并生成版本清单。
        /// </summary>
        /// <param name="context">构建上下文。</param>
        /// <returns>构建结果。</returns>
        /// <exception cref="InvalidOperationException">后端不匹配、构建目标不匹配或构建失败时抛出。</exception>
        /// <remarks>
        /// 这个方法的写法要点是「改全局设置 → 构建 → 无论如何都还原」。
        /// Addressables 的构建设置是全局资产，若不还原，下一次普通构建会莫名其妙地把产物输出到
        /// 一个带版本号的临时目录里，排查起来非常痛苦。
        /// 因此所有改动都在 try 之前快照、finally 里还原，包括 profile 变量、分组路径、
        /// catalog 加载路径与 PlayerVersion。
        /// </remarks>
        public ResourceUpdateBuildResult Build(ResourceUpdateBuildContext context)
        {
            // 防止跨后端误用：不同后端的构建流程完全不同，静默执行会产出一份错误的清单。
            if (context.Backend != Backend)
                throw new InvalidOperationException("Addressables cannot build a resource manifest for another backend.");
            // 构建目标必须与上下文一致，否则产物是另一个平台的，清单里的 Target 也会错。
            if (EditorUserBuildSettings.activeBuildTarget != context.Target)
                throw new InvalidOperationException(
                    $"Addressables active build target '{EditorUserBuildSettings.activeBuildTarget}' does not match resource target '{context.Target}'.");
            Prepare();
            var settings = AddressableAssetSettingsDefaultObject.Settings!;
            // 输出根目录取绝对路径，便于后面做前缀校验。
            var remoteRoot = Path.GetFullPath(context.RemoteOutputDirectory);
            // 先构建到 staging 目录，成功后再由 Publish 原子地移动到最终版本目录。
            // 这样构建失败不会在 CDN 目录里留下半个版本。
            var stagingPath = Path.GetFullPath(Path.Combine(remoteRoot, ".staging", $"{context.NativeVersion}-{Guid.NewGuid():N}"));
            // 快照原有的 profile 变量，finally 中还原。
            var previousBuildPath = settings.profileSettings.GetValueByName(settings.activeProfileId, "Remote.BuildPath");
            var previousLoadPath = settings.profileSettings.GetValueByName(settings.activeProfileId, "Remote.LoadPath");
            // RemoteCatalogLoadPath 是一个引用对象，记录它的 Id 才能精确还原。
            var previousCatalogLoadPathId = settings.RemoteCatalogLoadPath.Id;
            // 逐分组快照 BuildPath/LoadPath 的变量 Id：构建时会被临时改指向 staging。
            var previousGroupPaths = new List<(BundledAssetGroupSchema Schema, string BuildPathId, string LoadPathId)>();
            // OverridePlayerVersion 会被改成版本标识，必须还原，否则影响后续所有构建。
            var previousPlayerVersion = settings.OverridePlayerVersion;
            try
            {
                // staging 目录必须先存在，Addressables 不会自动创建输出目录。
                Directory.CreateDirectory(stagingPath);
                // 用版本标识覆盖 PlayerVersion，使产出的 catalog 文件名带上版本号（与清单约定一致）。
                settings.OverridePlayerVersion = context.NativeVersion;
                // catalog 请求超时跟随配置，最少 1 秒（0 会被 Addressables 当成无限等待）。
                settings.CatalogRequestsTimeout = Mathf.Max(1, ResourceProviderConfigUtility.LoadConfig()?.Update.RequestTimeoutSeconds ?? 60);
                // 把远端构建/加载路径指向 staging：产物必须落在我们的临时目录内，才能被 Publish 校验。
                settings.profileSettings.SetValue(settings.activeProfileId, "Remote.BuildPath", stagingPath);
                settings.profileSettings.SetValue(settings.activeProfileId, "Remote.LoadPath", stagingPath);
                // catalog 的加载路径也指向同一个变量，保证 catalog 与 bundle 在同一目录。
                settings.RemoteCatalogLoadPath.SetVariableByName(settings, "Remote.LoadPath");
                foreach (var group in settings.groups)
                {
                    // 只处理参与构建的分组，避免改坏被排除的分组配置。
                    var schema = group.GetSchema<BundledAssetGroupSchema>();
                    if (schema == null || !schema.IncludeInBuild)
                        continue;
                    previousGroupPaths.Add((schema, schema.BuildPath.Id, schema.LoadPath.Id));
                    // 分组级别的路径也要改：分组可覆盖全局 profile，只改全局会漏掉这些分组。
                    schema.BuildPath.SetVariableByName(settings, "Remote.BuildPath");
                    schema.LoadPath.SetVariableByName(settings, "Remote.LoadPath");
                    EditorUtility.SetDirty(schema);
                }
                // 标记并保存，Addressables 的构建读取的是磁盘上的设置资产。
                EditorUtility.SetDirty(settings);
                AssetDatabase.SaveAssets();
                // 同步构建（阻塞编辑器），这是 Addressables 的官方构建入口。
                AddressableAssetSettings.BuildPlayerContent(out var result);
                // 失败信息在 result.Error 里而不是异常，必须显式检查。
                if (!string.IsNullOrEmpty(result.Error))
                    throw new InvalidOperationException($"Addressables content build failed: {result.Error}");
                // 由清单生成器把 staging 内容发布到版本目录并写出清单。
                return ResourceUpdateManifestGenerator.Publish(context, stagingPath, $"catalog_{context.NativeVersion}.json");
            }
            finally
            {
                // 逐分组还原路径变量。用 ById 而不是 ByName：变量名可能被用户改过。
                foreach (var (schema, buildPathId, loadPathId) in previousGroupPaths)
                {
                    schema.BuildPath.SetVariableById(settings, buildPathId);
                    schema.LoadPath.SetVariableById(settings, loadPathId);
                    EditorUtility.SetDirty(schema);
                }
                // RemoteCatalogLoadPath 原本没有值时无法还原引用，只能重置为空引用对象。
                if (string.IsNullOrEmpty(previousCatalogLoadPathId))
                    settings.RemoteCatalogLoadPath = new ProfileValueReference();
                else
                    settings.RemoteCatalogLoadPath.SetVariableById(settings, previousCatalogLoadPathId);
                // 还原 PlayerVersion，否则后续构建会继续产出版本化文件名。
                settings.OverridePlayerVersion = previousPlayerVersion;
                // 还原 profile 变量。
                settings.profileSettings.SetValue(settings.activeProfileId, "Remote.BuildPath", previousBuildPath);
                settings.profileSettings.SetValue(settings.activeProfileId, "Remote.LoadPath", previousLoadPath);
                EditorUtility.SetDirty(settings);
                AssetDatabase.SaveAssets();
                // 删除 staging 目录：成功时它已被 Move 走，这里只是兜底；失败时必须清掉，
                // 否则残留的中间产物会占满磁盘，也会被下一次构建的目录扫描误认为有效内容。
                if (Directory.Exists(stagingPath))
                    Directory.Delete(stagingPath, recursive: true);
            }
        }
    }
}

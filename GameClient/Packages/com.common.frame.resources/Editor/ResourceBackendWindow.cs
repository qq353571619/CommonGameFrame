#nullable enable

using System;
using System.IO;
using System.Text;
using Frame.Resources;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;
using Object = UnityEngine.Object;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Frame.Resources.Editor
{
    /// <summary>
    /// 资源后端选择窗口。<c>Common Frame/Resources</c> 菜单打开。
    /// </summary>
    /// <remarks>
    /// 该窗口承担三件事：展示后端安装状态、编辑热更配置、触发「安装并选中」流程。
    /// 之所以把安装也做进窗口：本包同时支持两个后端，而它们都是独立的 UPM 包，
    /// 让用户手动去 Package Manager 找包名、再回来配置，是新手最容易卡住的一步。
    /// 安装是异步的（UPM 请求 + 编译 + 域重载），因此所有状态都靠 <see cref="_status"/> 文本反馈，
    /// 窗口本身不阻塞。
    /// </remarks>
    public sealed class ResourceBackendWindow : EditorWindow
    {
        /// <summary>窗口当前选中的后端（尚未应用，点击按钮后才写回配置）。</summary>
        private ResourceBackend _backend = ResourceBackend.Addressables;
        /// <summary>窗口当前编辑的资源包名。</summary>
        private string _packageName = ResourceProviderConfig.DefaultPackageName;
        /// <summary>窗口编辑中的热更配置副本。只有点击应用后才写回资产。</summary>
        private ResourceUpdateConfig _update = new();
        /// <summary>状态提示文本，展示在窗口底部。</summary>
        private string _status = "Select a resource backend and apply the selection.";
        /// <summary>是否正在执行安装流程。用于禁用按钮，防止重复点击发起多个 UPM 请求。</summary>
        private bool _busy;

        /// <summary>菜单入口。</summary>
        /// <remarks>priority 21 让它在 Common Frame 菜单里排在基础配置之后。</remarks>
        [MenuItem("Common Frame/Resources", priority = 21)]
        public static void Open()
        {
            // 复用已有窗口实例，避免重复打开多个。
            var window = GetWindow<ResourceBackendWindow>("Resource Backend");
            // 设一个最小尺寸：下面的字段较多，太小会出现滚动条错位。
            window.minSize = new Vector2(520f, 260f);
            // 打开时自动读取当前配置，避免用户看到与实际不一致的状态。
            window.RefreshSelection();
            window.Show();
        }

        /// <summary>窗口启用（含域重载后恢复）时刷新选择。</summary>
        /// <remarks>必须在这里刷新：编译与域重载会重置字段，OnGUI 里刷新又会导致每帧覆盖用户输入。</remarks>
        private void OnEnable() => RefreshSelection();

        /// <summary>从配置资产加载当前选择到窗口字段。</summary>
        private void RefreshSelection()
        {
            // 没有配置时保持默认值，让用户可以从零开始配置。
            var config = ResourceProviderConfigUtility.LoadConfig();
            if (config == null)
                return;
            _backend = config.Backend;
            _packageName = config.PackageName;
            _update = config.Update.Clone();
        }

        /// <summary>绘制窗口。</summary>
        private void OnGUI()
        {
            // 标题与说明：解释「切换后端不需要改业务代码」这一核心卖点，减少误用。
            EditorGUILayout.LabelField("Resource Backend", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "The resource service and all consumers use the same interface. Applying a backend installs its package when needed; installed adapters compile automatically.",
                MessageType.Info);

            // 后端下拉。切换后立即反映到下面的包名输入与安装状态。
            _backend = (ResourceBackend)EditorGUILayout.EnumPopup("Provider", _backend);
            // 只有 YooAsset 需要用户指定包名；Addressables 用固定包名。
            if (_backend == ResourceBackend.YooAsset)
                _packageName = EditorGUILayout.TextField("Resource Package Name", _packageName);

            // 查询 UPM 包是否已安装及其版本，用于展示与决定是否走安装分支。
            var packageName = ResourceBackendInstaller.GetPackageName(_backend);
            var installed = ResourceBackendInstaller.IsInstalled(_backend);
            EditorGUILayout.LabelField("UPM Package", packageName);
            EditorGUILayout.LabelField("Status", installed ? $"Installed ({ResourceBackendInstaller.GetInstalledVersion(_backend)})" : "Not installed");

            // 热更配置区域（分组绘制，避免 OnGUI 过长）。
            DrawUpdateConfiguration();

            // 编译失败或正在安装时禁用按钮：此时安装或写配置都不安全。
            using (new EditorGUI.DisabledScope(_busy || EditorUtility.scriptCompilationFailed || (_backend == ResourceBackend.YooAsset && string.IsNullOrWhiteSpace(_packageName))))
            {
                // 按钮文案随状态变化，给出明确反馈。
                if (GUILayout.Button(_busy ? "Installing..." : "Install / Select Backend"))
                    ApplySelection();
            }

            // 状态文本常驻显示，用户点完按钮后能立刻看到结果。
            EditorGUILayout.HelpBox(_status, MessageType.None);
            // 按后端给出「资源条目在哪里配置」的提示，省掉查文档的一步。
            if (_backend == ResourceBackend.Addressables)
                EditorGUILayout.HelpBox("Addressables entries are managed in Window > Asset Management > Addressables > Groups.", MessageType.None);
            else
                EditorGUILayout.HelpBox("YooAsset collector and package settings are prepared automatically after compilation.", MessageType.None);
        }

        /// <summary>绘制热更配置区域。</summary>
        /// <remarks>
        /// 关闭总开关时整组置灰而不是隐藏：让用户能看到有哪些可配项，
        /// 隐藏会让人以为「没有这个功能」。
        /// 并发、重试、超时的滑块范围与 <see cref="ResourceUpdateConfig.Validate"/> 保持一致，
        /// 保证界面上能选的值一定合法。
        /// </remarks>
        private void DrawUpdateConfiguration()
        {
            // 总开关。关闭时下面的字段仍然展示但不可编辑。
            _update.Enabled = EditorGUILayout.ToggleLeft("Managed Resource Updates", _update.Enabled);
            using (new EditorGUI.DisabledScope(!_update.Enabled))
            {
                _update.VersionManifestUrl = EditorGUILayout.TextField("Version Manifest URL", _update.VersionManifestUrl);
                _update.RemoteContentBaseUrl = EditorGUILayout.TextField("Remote Content URL", _update.RemoteContentBaseUrl);
                _update.CheckOnInitialize = EditorGUILayout.Toggle("Check On Initialize", _update.CheckOnInitialize);
                _update.MaximumConcurrency = EditorGUILayout.IntSlider("Max Concurrent Requests", _update.MaximumConcurrency, 1, 32);
                _update.RetryCount = EditorGUILayout.IntSlider("Retry Count", _update.RetryCount, 0, 10);
                _update.RequestTimeoutSeconds = EditorGUILayout.IntSlider("Request Timeout (s)", _update.RequestTimeoutSeconds, 1, 300);
                _update.MaximumManifestBytes = EditorGUILayout.IntField("Max Manifest Bytes", _update.MaximumManifestBytes);
            }
        }

        /// <summary>校验并应用当前选择：安装缺失的 UPM 包，写入配置，准备后端工程设置。</summary>
        /// <remarks>
        /// 先本地校验热更配置：URL 或数值非法时应当立刻在窗口里报错，
        /// 而不是等安装完 UPM 包（可能几分钟）之后才失败。
        /// </remarks>
        private void ApplySelection()
        {
            // 只在启用热更时校验，未启用允许留空。
            if (_update.Enabled)
            {
                // 校验失败把消息显示在窗口里并中止，不写配置、不装包。
                try
                {
                    _update.Validate();
                }
                catch (Exception exception)
                {
                    _status = exception.Message;
                    Repaint();
                    return;
                }
            }

            // 进入忙碌状态并禁用按钮，防止用户重复点击发起多个安装请求。
            _busy = true;
            _status = "Installing and configuring the selected backend...";
            // 安装流程通过回调汇报结果：它是异步的（UPM 请求 + 编译 + 域重载），
            // 不能同步返回。
            ResourceBackendInstaller.Apply(_backend, _packageName, _update, message =>
            {
                _busy = false;
                _status = message;
                Repaint();
            });
        }
    }

    /// <summary>
    /// 后端安装器。负责「检查 UPM 包 → 按需安装 → 写配置 → 触发钩子准备」。
    /// </summary>
    /// <remarks>
    /// 版本号写死在这里是刻意的：本包的适配代码是针对特定大版本 API 编写的，
    /// 装一个不兼容的版本会在编译期产生一堆难以理解的错误，
    /// 不如固定一个已验证的版本，让升级成为一个有意识的动作。
    /// </remarks>
    internal static class ResourceBackendInstaller
    {
        /// <summary>Addressables 的 UPM 包名。</summary>
        private const string AddressablesPackageName = "com.unity.addressables";
        /// <summary>YooAsset 的 UPM 包名（来自 OpenUPM 作用域仓库）。</summary>
        private const string YooAssetPackageName = "com.tuyoogame.yooasset";
        /// <summary>OpenUPM 仓库名。</summary>
        private const string OpenUpmRegistryName = "package.openupm.com";
        /// <summary>OpenUPM 仓库地址。YooAsset 不在 Unity 官方仓库里，必须加这个作用域。</summary>
        private const string OpenUpmRegistryUrl = "https://package.openupm.com";

        /// <summary>后端 → UPM 包名。</summary>
        /// <param name="backend">后端。</param>
        /// <returns>UPM 包名。</returns>
        /// <exception cref="ArgumentOutOfRangeException">未知后端时抛出。</exception>
        public static string GetPackageName(ResourceBackend backend) => backend switch
        {
            ResourceBackend.Addressables => AddressablesPackageName,
            ResourceBackend.YooAsset => YooAssetPackageName,
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        };

        /// <summary>查询后端对应的 UPM 包是否已安装。</summary>
        /// <param name="backend">后端。</param>
        /// <returns>已安装返回 true。</returns>
        /// <remarks><see cref="PackageInfo.FindForPackageName"/> 只查本地已解析的包，不会触发网络请求，因此可以每帧调用。</remarks>
        public static bool IsInstalled(ResourceBackend backend)
            => PackageInfo.FindForPackageName(GetPackageName(backend)) != null;

        /// <summary>取得已安装版本号。</summary>
        /// <param name="backend">后端。</param>
        /// <returns>版本号；未安装时返回 <c>Unknown</c>。</returns>
        public static string GetInstalledVersion(ResourceBackend backend)
            => PackageInfo.FindForPackageName(GetPackageName(backend))?.version ?? "Unknown";

        /// <summary>
        /// 应用后端选择：已安装则直接选中并准备，未安装则先安装再选中。
        /// </summary>
        /// <param name="backend">目标后端。</param>
        /// <param name="packageName">资源包名。</param>
        /// <param name="update">热更配置。</param>
        /// <param name="completed">流程结束回调，参数是给用户看的消息。</param>
        /// <exception cref="ArgumentException">YooAsset 未指定包名时抛出。</exception>
        /// <remarks>
        /// 两条分支的核心差异是「是否需要等待编译」：
        /// 已安装时钩子立即可用；新安装时程序集还没编译，钩子一定找不到，
        /// 因此先写配置，等编译完成由 <see cref="ResourceBackendEditorBootstrap"/> 自动调用 Prepare。
        /// </remarks>
        public static void Apply(ResourceBackend backend, string packageName, ResourceUpdateConfig update, Action<string> completed)
        {
            // 包名会进入本地目录与文件名，YooAsset 必须显式提供。
            if (backend == ResourceBackend.YooAsset && string.IsNullOrWhiteSpace(packageName))
                throw new ArgumentException("A YooAsset package name is required.", nameof(packageName));

            // 已安装：不需要等待编译，可以立刻准备工程配置。
            if (IsInstalled(backend))
            {
                // 先写配置，再 FindHook：钩子的 Prepare 可能依赖配置里的包名。
                SelectBackend(backend, packageName, update);
                AssetDatabase.Refresh();
                var hook = ResourceBackendEditorUtility.FindHook(backend);
                if (hook == null)
                {
                    // 钩子为空说明程序集还没编译或版本不兼容，无法继续，只能提示用户。
                    completed($"Selected '{backend}', but its adapter is not compiled. Install a supported package version and recompile.");
                    return;
                }
                // 准备工程配置（分组、catalog 开关等）。
                hook.Prepare();
                completed($"Selected '{backend}'. The adapter is compiled from the installed package.");
                return;
            }

            // 未安装：固定使用已验证的版本号，避免装到不兼容的版本。
            var packageReference = backend == ResourceBackend.Addressables
                ? AddressablesPackageName + "@5.0.0"
                : YooAssetPackageName + "@3.0.7";
            // YooAsset 来自 OpenUPM：需要先确保作用域仓库已配置，再 Resolve 让 UPM 认识它。
            if (backend == ResourceBackend.YooAsset && EnsureOpenUpmRegistry())
            {
                // 触发一次解析，让新写入的仓库配置生效；然后轮询等待可安装。
                Client.Resolve();
                AddPackageWhenReady(packageReference, PackageInstalled, PackageInstallFailed);
            }
            else
            {
                // Addressables 来自官方仓库，直接 Add 即可。
                var request = Client.Add(packageReference);
                Observe(request, success =>
                {
                    if (success)
                        PackageInstalled();
                    else
                        PackageInstallFailed(request.Error?.message);
                });
            }

            // 安装成功的本地函数：只写配置，不调用钩子——此时程序集尚未编译，钩子一定不存在。
            // 等编译完成后由 InitializeOnLoad 的引导逻辑补上 Prepare。
            void PackageInstalled()
            {
                SelectBackend(backend, packageName, update);
                AssetDatabase.Refresh();
                // 提示用户等待编译完成，避免他们以为功能没生效。
                completed($"Installed and selected '{backend}'. Wait for compilation and backend setup to finish.");
            }

            // 失败回调里把 UPM 的错误信息规整一下：末尾常带换行与句点，拼进句子会很难看。
            void PackageInstallFailed(string? error)
            {
                var detail = string.IsNullOrWhiteSpace(error) ? "Unknown error" : error!.TrimEnd().TrimEnd('.');
                // 提示去 Package Manager 查看详情：真正的错误细节只有那里能看到。
                completed($"Could not install '{GetPackageName(backend)}': {detail}. Check Package Manager for details.");
            }
        }

        /// <summary>
        /// 用编辑器 update 事件轮询一个 UPM 请求的完成状态。
        /// </summary>
        /// <param name="request">UPM 请求。</param>
        /// <param name="completed">完成回调，参数表示是否成功。</param>
        /// <returns>无返回值。</returns>
        /// <remarks>
        /// UPM 的请求没有 await 支持（编辑器 API），只能用 update 轮询。
        /// 一定要在完成时反注册，否则会每帧调用并永久持有闭包。
        /// 本地函数捕获 <paramref name="request"/> 与 <paramref name="completed"/>，
        /// 反注册用同一个委托实例即可（编译器生成的静态缓存保证引用相等）。
        /// </remarks>
        private static void Observe(Request request, Action<bool> completed)
        {
            EditorApplication.update += Check;
            void Check()
            {
                // 未完成就继续等，不做任何事。
                if (!request.IsCompleted)
                    return;
                // 完成：先反注册，避免重复回调与闭包泄漏。
                EditorApplication.update -= Check;
                completed(request.Status == StatusCode.Success);
            }
        }

        /// <summary>
        /// 在 UPM 能解析到包之后再执行 Add，并在失败时重试。
        /// </summary>
        /// <param name="packageReference">包引用（名字@版本）。</param>
        /// <param name="completed">成功回调。</param>
        /// <param name="failed">失败回调，参数为错误信息。</param>
        /// <returns>无返回值。</returns>
        /// <remarks>
        /// 为什么需要重试：写进 manifest.json 的 scopedRegistries 生效需要一次 Resolve 往返，
        /// 期间 Client.Add 会以「找不到包」失败。这里用 1 秒间隔重试，最多 30 秒，
        /// 把「配置刚写完」这种正常的瞬时失败与真正的失败区分开。
        /// </remarks>
        private static void AddPackageWhenReady(
            string packageReference,
            Action completed,
            Action<string?> failed)
        {
            // 请求对象在重试期间会被替换，因此必须是可变引用。
            AddRequest? request = null;
            // 总超时 30 秒：足够覆盖 Resolve 往返，又不至于让用户以为卡死。
            var deadline = DateTime.UtcNow.AddSeconds(30);
            // 下次允许发起请求的时间点，用于做 1 秒节流。
            var nextAttempt = DateTime.MinValue;
            EditorApplication.update += Check;
            void Check()
            {
                // 有正在进行的请求：等它完成。
                if (request != null)
                {
                    if (!request.IsCompleted)
                        return;
                    // 成功：反注册并汇报。
                    if (request.Status == StatusCode.Success)
                    {
                        EditorApplication.update -= Check;
                        completed();
                        return;
                    }

                    // 失败：清空请求以便重试；但超过总超时才算真正失败。
                    var error = request.Error?.message;
                    request = null;
                    // 超时：反注册并把最后一次的错误信息交给调用方。
                    if (DateTime.UtcNow >= deadline)
                    {
                        EditorApplication.update -= Check;
                        failed(error);
                        return;
                    }
                }

                // 节流：距上次尝试不足 1 秒则直接返回，避免每帧发请求给 UPM。
                if (DateTime.UtcNow < nextAttempt)
                    return;
                nextAttempt = DateTime.UtcNow.AddSeconds(1);
                request = Client.Add(packageReference);
            }
        }

        /// <summary>把选择写入配置资产并保存。</summary>
        /// <param name="backend">后端。</param>
        /// <param name="packageName">包名。</param>
        /// <param name="update">热更配置。</param>
        /// <remarks>
        /// 配置不存在时会自动创建：新工程第一次使用不需要手动建资产。
        /// 传克隆而不是原对象：窗口里的对象可能被继续编辑，资产必须保存点击应用那一刻的值。
        /// </remarks>
        private static void SelectBackend(ResourceBackend backend, string packageName, ResourceUpdateConfig update)
        {
            var config = ResourceProviderConfigUtility.EnsureConfig();
            config.Backend = backend;
            config.PackageName = packageName;
            config.Update = update.Clone();
            EditorUtility.SetDirty(config);
            AssetDatabase.SaveAssets();
        }

        /// <summary>
        /// 确保 <c>Packages/manifest.json</c> 中配置了 OpenUPM 作用域（含 YooAsset 包名）。
        /// </summary>
        /// <returns>是否修改了 manifest（true 表示需要先 Resolve 才能安装）。</returns>
        /// <exception cref="InvalidOperationException">manifest 无法解析或数组结构非法时抛出。</exception>
        /// <remarks>
        /// 这里没有用 <c>JsonUtility.ToJson</c> 整体回写，而是「字符串拼接 + 局部替换」：
        /// manifest.json 里有很多 JsonUtility 不认识的字段（依赖的嵌套结构、注释等），
        /// 整体序列化会把它们丢掉，直接破坏工程。因此只替换 <c>scopedRegistries</c> 这一段。
        /// </remarks>
        private static bool EnsureOpenUpmRegistry()
        {
            // manifest.json 位于工程根目录的 Packages 下。
            var manifestPath = Path.Combine(Application.dataPath, "..", "Packages", "manifest.json");
            var json = File.ReadAllText(manifestPath);
            // 用 JsonUtility 只为读取，写回走下面的局部替换。
            var collection = JsonUtility.FromJson<ManifestRegistries>(json)
                ?? throw new InvalidOperationException("Packages/manifest.json is invalid.");
            // 字段可能不存在，统一成空数组便于后面统一处理。
            var registries = collection.scopedRegistries ?? Array.Empty<RegistryDefinition>();
            RegistryDefinition? registry = null;
            // 按名字或地址匹配已有的 OpenUPM 仓库条目。
            foreach (var candidate in registries)
            {
                if (candidate.name == OpenUpmRegistryName || candidate.url == OpenUpmRegistryUrl)
                {
                    registry = candidate;
                    break;
                }
            }

            // 已有仓库：只补 scope。已包含则无需改动，返回 false 让调用方直接 Add。
            if (registry != null)
            {
                // scopes 可能为 null，统一成空数组。
                var scopes = registry.scopes ?? Array.Empty<string>();
                if (Array.Exists(scopes, scope => scope == YooAssetPackageName))
                    return false;
                Array.Resize(ref scopes, scopes.Length + 1);
                scopes[scopes.Length - 1] = YooAssetPackageName;
                registry.scopes = scopes;
            }
            // 没有仓库：新建一条并追加到列表。
            else
            {
                registry = new RegistryDefinition
                {
                    name = OpenUpmRegistryName,
                    url = OpenUpmRegistryUrl,
                    scopes = new[] { YooAssetPackageName }
                };
                Array.Resize(ref registries, registries.Length + 1);
                registries[registries.Length - 1] = registry;
                collection.scopedRegistries = registries;
            }

            // 序列化出新的 scopedRegistries 片段，用于替换原文中的对应区段。
            var updated = JsonUtility.ToJson(collection, prettyPrint: true);
            // 通过定位属性名 + 匹配括号来截取数组文本，而不是依赖固定格式。
            const string property = "\"scopedRegistries\"";
            var updatedPropertyIndex = updated.IndexOf(property, StringComparison.Ordinal);
            var updatedStart = updated.IndexOf('[', updatedPropertyIndex);
            var updatedEnd = FindClosingBracket(updated, updatedStart);
            var replacement = updated.Substring(updatedStart, updatedEnd - updatedStart + 1);

            // 原文里没有该属性：插到根对象开头，注意补逗号。
            var propertyIndex = json.IndexOf(property, StringComparison.Ordinal);
            if (propertyIndex < 0)
            {
                json = json.Insert(json.IndexOf('{') + 1, $"\n  {property}: {replacement},");
            }
            else
            {
                // 原文里有：找到数组区间做原地替换。
                var arrayStart = json.IndexOf('[', propertyIndex);
                var arrayEnd = FindClosingBracket(json, arrayStart);
                json = json.Remove(arrayStart, arrayEnd - arrayStart + 1).Insert(arrayStart, replacement);
            }
            // 不带 BOM 写回：manifest.json 带 BOM 会让 UPM 解析失败。
            File.WriteAllText(manifestPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }

        /// <summary>
        /// 找到与指定左方括号匹配的右方括号下标。
        /// </summary>
        /// <param name="json">JSON 文本。</param>
        /// <param name="openIndex">左方括号下标。</param>
        /// <returns>匹配的右方括号下标。</returns>
        /// <exception cref="InvalidOperationException">括号不匹配时抛出。</exception>
        /// <remarks>
        /// 必须跳过字符串内部的括号，并正确处理转义：
        /// 简单计数 <c>[</c> 与 <c>]</c> 会被字符串里的方括号骗到，把替换区间算错，
        /// 进而破坏 manifest.json。
        /// </remarks>
        private static int FindClosingBracket(string json, int openIndex)
        {
            // 嵌套深度，用于匹配成对的括号。
            var depth = 0;
            var inString = false;
            var escaped = false;
            // 从左侧括号开始扫描。
            for (var index = openIndex; index < json.Length; index++)
            {
                var character = json[index];
                // 字符串内部：只处理转义与结束引号，不统计括号。
                if (inString)
                {
                    if (escaped)
                        escaped = false;
                    else if (character == '\\')
                        escaped = true;
                    else if (character == '"')
                        inString = false;
                    continue;
                }
                // 进入/离开字符串的切换。
                if (character == '"')
                    inString = true;
                else if (character == '[')
                    depth++;
                // 深度归零说明找到匹配的右括号，这里用前置自减一次完成判断。
                else if (character == ']' && --depth == 0)
                    return index;
            }
            throw new InvalidOperationException("Packages/manifest.json contains an invalid scopedRegistries array.");
        }

        /// <summary>manifest.json 中与 <c>scopedRegistries</c> 对应的最小结构。只用于读取。</summary>
        [Serializable]
        private sealed class ManifestRegistries
        {
            /// <summary>作用域仓库列表。</summary>
            public RegistryDefinition[] scopedRegistries = Array.Empty<RegistryDefinition>();
        }

        /// <summary>单个作用域仓库定义。字段名必须与 manifest.json 一致（小写开头）。</summary>
        [Serializable]
        private sealed class RegistryDefinition
        {
            /// <summary>仓库名。</summary>
            public string name = string.Empty;
            /// <summary>仓库地址。</summary>
            public string url = string.Empty;
            /// <summary>该仓库负责的包作用域列表。</summary>
            public string[] scopes = Array.Empty<string>();
        }
    }

    /// <summary>
    /// 编辑器启动引导：编译完成后自动为已选后端准备工程配置。
    /// </summary>
    /// <remarks>
    /// 存在的意义是补齐「安装后端 → 编译 → 程序集出现」这条链路的最后一环：
    /// 安装那一刻钩子还不存在，无法调用 Prepare；这里在域重载后补上。
    /// </remarks>
    internal static class ResourceBackendEditorBootstrap
    {
        /// <summary>在编辑器加载（含每次编译后）时执行。</summary>
        [InitializeOnLoadMethod]
        private static void InitializeSelectedBackend()
        {
            try
            {
                // 没有配置说明从未选择过后端，无事可做。
                var config = ResourceProviderConfigUtility.LoadConfig();
                if (config == null)
                    return;
                // 配置指向的后端包缺失：报错提示用户去窗口里安装，而不是静默失败。
                if (!ResourceBackendInstaller.IsInstalled(config.Backend))
                {
                    Debug.LogError($"Resource backend '{config.Backend}' is selected but its UPM package is missing. Open Common Frame > Resources to install it.");
                    return;
                }

                // 钩子可能仍为空（编译未完成或版本不兼容），用空条件调用避免抛异常。
                ResourceBackendEditorUtility.FindHook(config.Backend)?.Prepare();
            }
            // 引导流程不应打断编辑器启动，所有异常只记录。
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }
    }
}

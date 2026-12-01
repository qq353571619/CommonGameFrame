#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Frame.Core;
using Frame.Editor.HotUpdate;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace Frame.Editor
{
    /// <summary>
    /// 模块目录编辑窗口。把「AOT 模块 / 热更模块 / Bootstrap 扩展」三份装配清单集中在一处可视化编辑。
    /// </summary>
    /// <remarks>
    /// 为什么需要一个专门的窗口而不是直接编辑资产 Inspector：
    /// <see cref="ModuleCatalog"/> 里存的是「类型全名 + 程序集名」字符串，手写极易拼错，
    /// 而拼错的后果是运行期启动失败。窗口用反射扫出真实存在的类型供勾选，
    /// 从源头消除这类拼写错误。
    /// <para>
    /// 窗口本身<b>不持有</b>任何权威状态：勾选集合是内存中的临时编辑态，
    /// 只有点「Save Catalog」/「Save Hot Profile」才会写回资产。
    /// 因此关闭窗口不保存也不会污染资产——这是给用户留的「反悔余地」。
    /// </para>
    /// <para>
    /// 三处分隔是必要的：AOT 模块进 <see cref="ModuleCatalog"/>，
    /// 热更模块进 <see cref="HotUpdateProfile"/>，Bootstrap 扩展进
    /// <see cref="ModuleCatalog.BootstrapExtensions"/>。写错容器的后果是运行期
    /// 「模块找不到」或「热更边界被破坏」，而这两类问题都难以在运行时定位。
    /// </para>
    /// </remarks>
    public sealed class ModuleCatalogWindow : EditorWindow
    {
        /// <summary>当前发现的、可放入 AOT 目录的模块类型。</summary>
        private IReadOnlyList<Type> _available = Array.Empty<Type>();

        /// <summary>当前发现的、位于热更程序集的模块类型。</summary>
        private IReadOnlyList<Type> _hotAvailable = Array.Empty<Type>();

        /// <summary>当前发现的、可放入 Bootstrap 扩展清单的类型。</summary>
        private IReadOnlyList<Type> _bootstrapAvailable = Array.Empty<Type>();

        /// <summary>AOT 模块的待保存勾选集合，键为模块 Id。</summary>
        private HashSet<string> _selected = new(StringComparer.Ordinal);

        /// <summary>热更模块的待保存勾选集合，键为模块 Id。</summary>
        private HashSet<string> _hotSelected = new(StringComparer.Ordinal);

        /// <summary>Bootstrap 扩展的待保存勾选集合，键为扩展 Id。</summary>
        private HashSet<string> _bootstrapSelected = new(StringComparer.Ordinal);

        /// <summary>被编辑的模块目录资产。用 <c>null!</c> 表示「OnEnable 里必然赋值」。</summary>
        private ModuleCatalog _catalog = null!;

        /// <summary>被编辑的热更配置资产。同样在 OnEnable 里保证赋值。</summary>
        private HotUpdateProfile _profile = null!;

        /// <summary>模块列表的滚动位置。列表可能很长，不保留滚动位置会每次重绘都跳回顶部。</summary>
        private Vector2 _scroll;

        /// <summary>状态栏文案。显示上一次校验/保存的结果或错误信息。</summary>
        private string _validation = "Select modules and save the catalog.";

        /// <summary>菜单入口。打开窗口并刷新一次发现结果。</summary>
        /// <remarks>
        /// 打开时立刻 <see cref="Refresh"/>：窗口可能被复用（Unity 会保留上次实例），
        /// 若不刷新会显示上一次会话的陈旧类型列表。
        /// </remarks>
        [MenuItem("Common Frame/Module Catalog", priority = 20)]
        public static void Open()
        {
            var window = GetWindow<ModuleCatalogWindow>("Module Catalog");
            // 最小尺寸保证四个区域（AOT 列表 / 热更区 / 扩展区 / 按钮栏）能同时放下。
            window.minSize = new Vector2(560f, 620f);
            window.Refresh();
            window.Show();
        }

        /// <summary>窗口启用时加载资产并刷新发现结果。</summary>
        /// <remarks>
        /// 编辑器域重载后窗口会被重新构造，这里承担「恢复全部状态」的职责。
        /// 资产加载用 <c>?? EnsureCatalog()</c> 兜底：新工程可能还没有目录资产。
        /// </remarks>
        private void OnEnable()
        {
            _catalog = AssetDatabase.LoadAssetAtPath<ModuleCatalog>(ModuleCatalogFactory.CatalogPath)
                        ?? ModuleCatalogFactory.EnsureCatalog();
            _profile = HotUpdateProfileFactory.Load();
            Refresh();
        }

        /// <summary>
        /// 重新扫描类型并把资产的当前内容读进勾选集合。
        /// </summary>
        /// <remarks>
        /// 每次刷新都会<b>丢弃未保存的编辑</b>——这是有意的：
        /// 刷新意味着「以磁盘上的资产为准重新开始」，若保留脏编辑，
        /// 用户会分不清屏幕上的是资产内容还是自己的临时改动。
        /// <para>
        /// 三个集合都用 <see cref="StringComparer.Ordinal"/>：模块 Id 是大小写敏感的标识符，
        /// 用忽略大小写的比较会让 <c>Frame.Data</c> 与 <c>frame.data</c> 被当成同一个模块。
        /// </para>
        /// </remarks>
        private void Refresh()
        {
            _available = ModuleCatalogFactory.DiscoverModules();
            _hotAvailable = ModuleCatalogFactory.DiscoverHotUpdateModules();
            _bootstrapAvailable = ModuleCatalogFactory.DiscoverBootstrapExtensions();
            _selected = new HashSet<string>(_catalog.Modules.Select(module => module.Id), StringComparer.Ordinal);
            // 热更模块散落在各程序集定义里，需要先摊平再收集 Id。
            _hotSelected = new HashSet<string>(
                (_profile.Assemblies ?? new List<HotUpdateAssemblyDefinition>())
                    .Where(assembly => assembly != null)
                    .SelectMany(assembly => assembly.Modules ?? new List<ModuleDescriptor>())
                    .Select(module => module.Id),
                StringComparer.Ordinal);
            // 只把 Enabled 的扩展视为「已勾选」：保存时未勾选的条目会被移除，
            // 因此「存在但禁用」等价于「未勾选」，两者语义在这里统一。
            _bootstrapSelected = new HashSet<string>(
                (_catalog.BootstrapExtensions ?? new List<BootstrapExtensionDescriptor>())
                    .Where(extension => extension != null && extension.Enabled)
                    .Select(extension => extension.Id),
                StringComparer.Ordinal);
        }

        /// <summary>
        /// 绘制整个窗口。
        /// </summary>
        /// <remarks>
        /// 采用即时模式 GUI：每帧都会完整重绘并重建描述符。描述符构建会反射实例化模块，
        /// 在模块数量很多时有一定开销，但换来的是「永远显示最新状态」——
        /// 缓存描述符反而会因为域重载或代码改动而显示陈旧数据。
        /// </remarks>
        private void OnGUI()
        {
            // ---- 区域一：AOT 模块 ----
            EditorGUILayout.LabelField("AOT Module Composition", EditorStyles.boldLabel);
            // 明确告知「热更程序集不会出现在这里」，否则用户会以为漏扫了模块。
            EditorGUILayout.HelpBox("Only selected AOT modules are stored in ModuleCatalog. Hot update assemblies are excluded automatically.", MessageType.Info);
            using (new EditorGUILayout.HorizontalScope())
            {
                // 全选/全不选都直接操作勾选集合，不落盘——仍需点保存才生效。
                if (GUILayout.Button("Select All AOT"))
                    _selected = new HashSet<string>(_available.Select(type => ModuleCatalogFactory.CreateDescriptor(type).Id), StringComparer.Ordinal);
                if (GUILayout.Button("Select None AOT"))
                    _selected.Clear();
                if (GUILayout.Button("Refresh"))
                    Refresh();
            }

            // 固定高度 300：让下方热更与扩展区域无需滚动即可见，避免用户以为界面只有一屏。
            _scroll = EditorGUILayout.BeginScrollView(_scroll, GUILayout.Height(300f));
            foreach (var type in _available)
            {
                var descriptor = ModuleCatalogFactory.CreateDescriptor(type);
                var selected = EditorGUILayout.ToggleLeft($"{descriptor.Id}  ({type.Name})", _selected.Contains(descriptor.Id));
                UpdateSelection(_selected, descriptor.Id, selected);
                // 依赖必须直接展示：勾了 A 却没勾 A 依赖的模块，保存时会被图校验拒绝，
                // 提前显示能让用户当场知道该连带勾选哪些。
                if (descriptor.Dependencies.Length > 0)
                    EditorGUILayout.LabelField("   Depends on", string.Join(", ", descriptor.Dependencies));
            }
            EditorGUILayout.EndScrollView();

            // ---- 区域二：热更模块 ----
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Hot Update Modules", EditorStyles.boldLabel);
            var enabled = EditorGUILayout.Toggle("Enable Hot Update", _profile.Enabled);
            // 只在值真正变化时 SetDirty：每帧无条件标脏会让资产永远处于「已修改」状态，
            // 保存提示永远消不掉，也会导致不必要的重复序列化。
            if (enabled != _profile.Enabled)
            {
                _profile.Enabled = enabled;
                EditorUtility.SetDirty(_profile);
            }
            // 提示「程序集白名单要到 Profile 里配」：窗口只负责勾模块，
            // 程序集级开关（含框架程序集 override）留在资产 Inspector 更合适。
            EditorGUILayout.HelpBox("Hot modules are stored only in HotUpdateProfile. Configure the explicit assembly whitelist in the profile inspector; framework assemblies require an override.", MessageType.Info);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Select All Hot"))
                    _hotSelected = new HashSet<string>(_hotAvailable.Select(type => ModuleCatalogFactory.CreateDescriptor(type).Id), StringComparer.Ordinal);
                if (GUILayout.Button("Select None Hot"))
                    _hotSelected.Clear();
                // 直接选中并 Ping 资产，省去用户去 Project 窗口里翻找。
                if (GUILayout.Button("Open Profile"))
                {
                    Selection.activeObject = _profile;
                    EditorGUIUtility.PingObject(_profile);
                }
            }

            // 程序集级开关：禁用某个程序集等于一次性禁用它的全部模块。
            foreach (var assembly in _profile.Assemblies ?? new List<HotUpdateAssemblyDefinition>())
            {
                if (assembly == null)
                    continue;
                var assemblyEnabled = EditorGUILayout.ToggleLeft(assembly.AssemblyName, assembly.Enabled);
                if (assemblyEnabled != assembly.Enabled)
                {
                    assembly.Enabled = assemblyEnabled;
                    EditorUtility.SetDirty(_profile);
                }
            }

            foreach (var type in _hotAvailable)
            {
                var descriptor = ModuleCatalogFactory.CreateDescriptor(type);
                // 与 AOT 列表相比多显示程序集名：热更模块分散在多个程序集里，
                // 不显示来源就无法判断它会被打进哪个包。
                var selected = EditorGUILayout.ToggleLeft($"{descriptor.Id}  ({type.Name}, {descriptor.AssemblyName})", _hotSelected.Contains(descriptor.Id));
                UpdateSelection(_hotSelected, descriptor.Id, selected);
                if (descriptor.Dependencies.Length > 0)
                    EditorGUILayout.LabelField("   Depends on", string.Join(", ", descriptor.Dependencies));
            }

            // ---- 区域三：Bootstrap 扩展 ----
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("AOT Bootstrap Extensions", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("Bootstrap extensions run before kernel startup and contribute module descriptors. They must remain in AOT assemblies.", MessageType.Info);
            foreach (var type in _bootstrapAvailable)
            {
                var descriptor = ModuleCatalogFactory.CreateBootstrapExtensionDescriptor(type);
                // 显示 order：多个扩展之间可能有序依赖，顺序错了行为会变。
                var selected = EditorGUILayout.ToggleLeft($"{descriptor.Id}  ({type.Name}, order {descriptor.Order})", _bootstrapSelected.Contains(descriptor.Id));
                UpdateSelection(_bootstrapSelected, descriptor.Id, selected);
            }

            // ---- 区域四：状态与操作 ----
            // MessageType.None 用于显示纯文本状态，不附加图标强调。
            EditorGUILayout.HelpBox(_validation, MessageType.None);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Validate"))
                    Validate();
                if (GUILayout.Button("Save Catalog"))
                    SaveCatalog();
                if (GUILayout.Button("Save Hot Profile"))
                    SaveHotProfile();
                // 生成场景放在这里是因为「改完模块清单必须重新生成场景」，
                // 把入口放在同一界面能减少漏做这一步的概率。
                if (GUILayout.Button("Generate Bootstrap Scene"))
                    BootstrapSceneGenerator.Generate(interactive: true);
            }
        }

        /// <summary>
        /// 只校验不保存：检查 AOT 模块图是否可拓扑排序，并在启用热更时追加策略校验。
        /// </summary>
        /// <remarks>
        /// 校验失败不写资产、不改勾选，只把错误显示在状态栏。
        /// 这样用户可以在「保存前」反复调整，避免把一份跑不起来的配置写进版本库。
        /// <para>
        /// 热更校验需要「当前目标平台 + 当前脚本后端」，二者都从编辑器实时读，
        /// 与真实构建时的取值路径保持一致（构建流程也读同一组 API）。
        /// </para>
        /// </remarks>
        private void Validate()
        {
            try
            {
                var descriptors = BuildSelection();
                ModuleGraph.Validate(descriptors);
                if (_profile.Enabled)
                {
                    var target = EditorUserBuildSettings.activeBuildTarget;
                    // PlayerSettings 的脚本后端按 NamedBuildTarget 存储，
                    // 必须先把 BuildTarget 转成分组再转命名目标。
                    var namedTarget = NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(target));
                    var scriptingBackend = PlayerSettings.GetScriptingBackend(namedTarget);
                    var errors = HotUpdatePolicyValidator.Validate(_profile, target, scriptingBackend, _catalog);
                    if (errors.Count > 0)
                        throw new InvalidOperationException(string.Join("\n", errors));
                    // 策略校验通过后再探明插件本身是否可用（反射检查 HybridCLR 依赖）。
                    // 版本号/构建号这里用占位值：校验阶段不需要真实版本，只要签名正确。
                    var context = new HotUpdateBuildContext(
                        _profile,
                        _catalog,
                        target,
                        EditorUserBuildSettings.development,
                        scriptingBackend,
                        "0.0.0",
                        0);
                    HotUpdateBuildHooks.Validate(_profile, context);
                }
                _validation = $"Valid AOT graph: {descriptors.Count} modules. Hot update is {(_profile.Enabled ? "enabled" : "disabled")}.";
            }
            catch (Exception exception)
            {
                // 状态栏显示原文，同时打日志保留完整堆栈——
                // 图校验的错误信息对用户可读，但堆栈对接下来的调试仍有用。
                _validation = exception.Message;
                Debug.LogException(exception);
            }
        }

        /// <summary>
        /// 把当前勾选写入 <see cref="ModuleCatalog"/> 并落盘。
        /// </summary>
        /// <remarks>
        /// 保存前必然先跑一次图校验（<see cref="BuildSelection"/> 内部调用），
        /// 因此不可能把成环或缺依赖的配置写进资产。
        /// </remarks>
        private void SaveCatalog()
        {
            try
            {
                _catalog.Modules = BuildSelection();
                _catalog.BootstrapExtensions = BuildBootstrapSelection();
                // SetDirty 必须显式调用：直接改字段不会触发 Unity 的变更检测。
                EditorUtility.SetDirty(_catalog);
                AssetDatabase.SaveAssets();
                _validation = $"Saved {_catalog.Modules.Count} AOT modules and {_catalog.BootstrapExtensions.Count} bootstrap extensions.";
            }
            catch (Exception exception)
            {
                // 校验在赋值之前完成，因此异常不可能让资产只剩一半内容：
                // 要么两个字段都写成功，要么一个都没动。
                _validation = exception.Message;
                Debug.LogException(exception);
            }
        }

        /// <summary>
        /// 把当前热更勾选写入 <see cref="HotUpdateProfile"/> 并落盘。
        /// </summary>
        /// <remarks>
        /// 保存前把「现有 AOT 模块 + 本次选中的热更模块」合并做一次完整图校验，
        /// 这正是运行期内核看到的模块图。只校验各自分区是不够的——
        /// 跨分区的依赖/重名问题只有合并后才能发现。
        /// </remarks>
        private void SaveHotProfile()
        {
            try
            {
                ApplyHotSelection();
                ModuleGraph.Validate(_catalog.Modules.Concat(BuildHotSelection()));
                EditorUtility.SetDirty(_profile);
                AssetDatabase.SaveAssets();
                _validation = $"Saved hot update profile with {BuildHotSelection().Count} modules.";
            }
            catch (Exception exception)
            {
                _validation = exception.Message;
                Debug.LogException(exception);
            }
        }

        /// <summary>把勾选集合转成 AOT 模块描述符列表，并顺带校验模块图。</summary>
        /// <returns>已按勾选过滤并通过图校验的描述符列表。</returns>
        /// <remarks>
        /// 校验放在这里而不是调用方，是为了让「构造出的列表一定可用」成为不变式：
        /// 任何拿 <see cref="BuildSelection"/> 结果去保存或校验的路径都自动获得了保护。
        /// </remarks>
        private List<ModuleDescriptor> BuildSelection()
        {
            var descriptors = _available.Select(ModuleCatalogFactory.CreateDescriptor)
                .Where(descriptor => _selected.Contains(descriptor.Id))
                .ToList();
            ModuleGraph.Validate(descriptors);
            return descriptors;
        }

        /// <summary>把勾选集合转成 Bootstrap 扩展描述符列表，并继承原有的 Order。</summary>
        /// <returns>描述符列表。</returns>
        /// <remarks>
        /// Order 不在本窗口中编辑（窗口只做勾选），新建描述符会拿到默认值 0。
        /// 因此这里从旧资产里把已存在条目的 Order 捞回来，
        /// 否则每次保存都会把用户在 Inspector 里手工调好的顺序重置为 0。
        /// </remarks>
        private List<BootstrapExtensionDescriptor> BuildBootstrapSelection()
        {
            var descriptors = _bootstrapAvailable
                .Where(type => _bootstrapSelected.Contains(ModuleCatalogFactory.CreateBootstrapExtensionDescriptor(type).Id))
                .Select(ModuleCatalogFactory.CreateBootstrapExtensionDescriptor)
                .ToList();
            foreach (var descriptor in descriptors)
            {
                var existing = _catalog.BootstrapExtensions.FirstOrDefault(extension => extension != null && extension.Id == descriptor.Id);
                if (existing != null)
                    descriptor.Order = existing.Order;
            }
            return descriptors;
        }

        /// <summary>把热更勾选集合转成描述符列表（不做校验，供多处复用）。</summary>
        /// <returns>描述符列表。</returns>
        /// <remarks>
        /// 单独抽出来是因为 <see cref="SaveHotProfile"/> 需要在
        /// 「应用前校验」和「应用后统计」两处使用同一份结果，避免重复计算导致不一致。
        /// </remarks>
        private List<ModuleDescriptor> BuildHotSelection()
            => _hotAvailable.Select(ModuleCatalogFactory.CreateDescriptor)
                .Where(descriptor => _hotSelected.Contains(descriptor.Id))
                .ToList();

        /// <summary>
        /// 把热更勾选结果按所属程序集分摊写回 <see cref="HotUpdateProfile.Assemblies"/>。
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// 勾选的模块引用了 Profile 中未声明的程序集。
        /// </exception>
        /// <remarks>
        /// 必须先确认「每个被勾选模块的程序集都在 Profile 里声明过」：
        /// Profile 的程序集列表同时充当热更白名单，若某模块的程序集不在其中，
        /// 它永远不会被打进热更包，勾选它只是一个误导性的空操作。
        /// <para>
        /// 写回时对<b>每个</b>程序集都重新赋值（包括赋成空列表）：
        /// 这样「取消勾选某个程序集的全部模块」才能真正清空，
        /// 而不是因为跳过赋值而残留旧数据。
        /// </para>
        /// </remarks>
        private void ApplyHotSelection()
        {
            var selected = BuildHotSelection();
            var definitions = _profile.Assemblies ?? new List<HotUpdateAssemblyDefinition>();
            var knownAssemblies = new HashSet<string>(
                definitions.Where(assembly => assembly != null).Select(assembly => assembly.AssemblyName),
                StringComparer.OrdinalIgnoreCase);
            var unknown = selected.Where(module => !knownAssemblies.Contains(module.AssemblyName)).ToArray();
            if (unknown.Length > 0)
                throw new InvalidOperationException($"Hot modules reference assemblies missing from the profile: {string.Join(", ", unknown.Select(module => module.AssemblyName).Distinct(StringComparer.OrdinalIgnoreCase))}.");

            foreach (var assembly in definitions)
            {
                if (assembly != null)
                    assembly.Modules = selected.Where(module => string.Equals(module.AssemblyName, assembly.AssemblyName, StringComparison.OrdinalIgnoreCase)).ToList();
            }
        }

        /// <summary>根据勾选状态增删集合中的 Id。</summary>
        /// <param name="selected">目标集合。</param>
        /// <param name="id">条目 Id。</param>
        /// <param name="isSelected">当前是否勾选。</param>
        /// <remarks>
        /// 抽成小方法是为了让 <see cref="OnGUI"/> 里的每行绘制保持一致的三行结构，
        /// 避免三处各写一遍 if/else 而漏掉其中一处。
        /// </remarks>
        private static void UpdateSelection(HashSet<string> selected, string id, bool isSelected)
        {
            if (isSelected)
                selected.Add(id);
            else
                selected.Remove(id);
        }
    }
}

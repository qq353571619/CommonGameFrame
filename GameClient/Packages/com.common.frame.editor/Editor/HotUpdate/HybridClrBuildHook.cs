#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace Frame.Editor.HotUpdate
{
    /// <summary>
    /// HybridCLR 构建钩子。通过反射与 HybridCLR 插件交互，驱动其 Prebuild 流程产出热更 dll。
    /// </summary>
    /// <remarks>
    /// 为什么全部用反射而不是直接引用 <c>HybridCLR.*</c> 命名空间：
    /// 框架包必须能在「没装 HybridCLR」的工程里正常编译。若直接引用插件类型，
    /// 未安装时整个 Editor 程序集编译失败，连「关闭热更」这个选项都用不了。
    /// 反射的代价是缺乏编译期检查，因此每个反射点都写成了「找不到就抛出带明确指引的异常」，
    /// 并且在 <see cref="Validate"/> 里先把所有依赖的成员一次性探明再动手改配置。
    /// <para>
    /// 与插件交互的流程是<b>有副作用</b>的：会临时改写 HybridCLR 的全局 Settings 资产。
    /// 因此 <see cref="Generate"/> 成功后返回的产物携带还原委托，
    /// 由调用方在构建结束时（无论成败）调用 <see cref="HotUpdateBuildArtifacts.Dispose"/> 撤销。
    /// 构造期失败则在此方法内部立即还原，不把「已污染状态」丢给上层。
    /// </para>
    /// <para>
    /// 反射目标以 HybridCLR v9 为基准。插件升级若改了成员名，会在 <see cref="Validate"/> 阶段
    /// 明确报出「哪个类型/成员不存在」，而不是在构建中途抛出难以理解的 NullReferenceException。
    /// </para>
    /// </remarks>
    public sealed class HybridClrBuildHook : IHotUpdateBuildHook
    {
        /// <summary>Prebuild 命令类型全名。调用其静态 <c>GenerateAll</c> 触发热更 dll 生成。</summary>
        private const string PrebuildTypeName = "HybridCLR.Commands.PrebuildCommand";

        /// <summary>HybridCLR 全局设置类型全名。热更程序集白名单存在这里。</summary>
        private const string SettingsTypeName = "HybridCLR.Settings.HybridCLRSettings";

        /// <summary>设置工具类型全名。提供「按平台取输出目录」的静态方法。</summary>
        private const string SettingsUtilTypeName = "HybridCLR.SettingsUtil";

        /// <summary>钩子标识，与 <c>HotUpdateProfile.BuildHookId</c> 的默认值一致。</summary>
        public string Id => "HybridCLR";

        /// <summary>
        /// 探明所有反射依赖的类型、方法与字段是否存在，并校验签名是否符合预期。
        /// </summary>
        /// <param name="context">构建上下文（本实现不读取其内容，仅满足接口约定）。</param>
        /// <exception cref="InvalidOperationException">任一依赖缺失或签名不符。</exception>
        /// <remarks>
        /// 这一步的价值在于「把失败提前」：真正的 <see cref="Generate"/> 会先改全局配置再调用插件，
        /// 如果那时才发现某个字段不存在，就会在「配置已改、还没还原」的中间态抛异常。
        /// 虽然 catch 里有兜底还原，但能避免就避免。
        /// <para>
        /// 签名检查不只是「方法存在」：<c>GenerateAll</c> 必须是无参 <c>void</c>。
        /// 若插件升级后加了参数，<see cref="MethodInfo.Invoke(object, object[])"/> 传空参数会抛
        /// <see cref="TargetParameterCountException"/>，那种错误信息对使用者毫无帮助。
        /// </para>
        /// </remarks>
        public void Validate(HotUpdateBuildContext context)
        {
            var prebuild = RequireType(PrebuildTypeName);
            // 精确匹配「无参」重载：插件可能同时暴露多个重载，用 GetMethod(name, flags)
            // 在不指定参数类型时会因重载歧义抛 AmbiguousMatchException。
            var generate = prebuild.GetMethod("GenerateAll", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null)
                ?? throw new InvalidOperationException("HybridCLR v9 PrebuildCommand.GenerateAll() was not found.");
            if (generate.ReturnType != typeof(void))
                throw new InvalidOperationException("HybridCLR GenerateAll must be a parameterless void method.");

            // 设置类型上的五个字段是本钩子唯一需要读写的状态。逐一探明，
            // RequireMember 用 GetMember 而非 GetField，能兼容字段/属性的实现差异。
            var settings = RequireType(SettingsTypeName);
            RequireMember(settings, "enable", BindingFlags.Public | BindingFlags.Instance);
            RequireMember(settings, "hotUpdateAssemblies", BindingFlags.Public | BindingFlags.Instance);
            RequireMember(settings, "hotUpdateAssemblyDefinitions", BindingFlags.Public | BindingFlags.Instance);
            RequireMember(settings, "preserveHotUpdateAssemblies", BindingFlags.Public | BindingFlags.Instance);
            // 注意字段名里的拼写错误 "Assembliy" 是插件自身的拼写，必须原样保留才能对上。
            RequireMember(settings, "externalHotUpdateAssembliyDirs", BindingFlags.Public | BindingFlags.Instance);
            // Save 是静态方法：改完内存中的 Settings 实例后必须调用它才会写回资产，
            // 否则 Prebuild 读到的仍是磁盘上的旧配置。
            _ = settings.GetMethod("Save", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null)
                ?? throw new InvalidOperationException("HybridCLRSettings.Save() was not found.");
            // 输出目录解析依赖 SettingsUtil，这里只确认类型存在；
            // 具体方法签名在 GetOutputDirectory 里做「有则用、无则回退」的宽松处理。
            RequireType(SettingsUtilTypeName);
        }

        /// <summary>
        /// 临时改写 HybridCLR 设置 → 执行 Prebuild → 收集产物 → 返回带还原委托的结果。
        /// </summary>
        /// <param name="context">构建上下文，提供程序集白名单与目标平台。</param>
        /// <returns>热更程序集与补充元数据的路径集合。</returns>
        /// <exception cref="InvalidOperationException">插件未产出预期文件，或反射调用失败。</exception>
        /// <remarks>
        /// 这里的核心思路是「框架的配置说了算」：把 HybridCLR 自己的设置完全覆盖成本次构建需要的值，
        /// 避免工程里残留的旧配置（例如上一次手工测试留下的程序集）混进产物。
        /// 覆盖的具体做法是把两个「额外来源」字段清空——只保留显式白名单，
        /// 这样产出的程序集集合完全由 <see cref="HotUpdateProfile.Assemblies"/> 决定。
        /// </remarks>
        public HotUpdateBuildArtifacts Generate(HotUpdateBuildContext context)
        {
            // 先跑一遍校验：保证后面每个反射点都已确认可用，不会在改了配置之后才失败。
            Validate(context);
            var settingsType = RequireType(SettingsTypeName);
            // instance 是静态属性，返回插件持有的单例 Settings 实例。
            var instanceProperty = settingsType.GetProperty("instance", BindingFlags.Public | BindingFlags.Static)
                ?? throw new InvalidOperationException("HybridCLRSettings.instance was not found.");
            var settings = instanceProperty.GetValue(null)
                ?? throw new InvalidOperationException("HybridCLRSettings.instance is unavailable.");
            // 一次性解析出五个字段的 FieldInfo 并建表：
            // 后续既要按名取值（存档原值）又要按名赋值（应用新值），集中解析避免重复查找。
            var fields = new[]
            {
                "enable",
                "hotUpdateAssemblies",
                "hotUpdateAssemblyDefinitions",
                "preserveHotUpdateAssemblies",
                "externalHotUpdateAssembliyDirs"
            }.ToDictionary(name => name, name => RequireField(settingsType, name));
            // 原值必须在任何写入之前全部取走。用 ToDictionary 一次性快照，
            // 避免「边读边写」导致某个字段拿到的是已被修改后的值。
            var originalValues = fields.ToDictionary(pair => pair.Key, pair => pair.Value.GetValue(settings));
            // 只取启用的程序集并去空白：插件按名字精确匹配 dll 文件名。
            var assemblyNames = context.Profile.Assemblies
                .Where(assembly => assembly != null && assembly.Enabled)
                .Select(assembly => assembly.AssemblyName.Trim())
                .ToArray();

            try
            {
                // ---- 步骤一：覆盖插件设置，让 Prebuild 只处理我们声明的程序集 ----
                fields["enable"].SetValue(settings, true);
                // 用程序集名而非 asmdef 引用：插件内部要把名字拼成输出文件名。
                fields["hotUpdateAssemblies"].SetValue(settings, assemblyNames);
                // 清空 asmdef 引用列表：它与 hotUpdateAssemblies 是两条并行来源，
                // 同时保留会让产物里出现配置之外的 dll。用反射取元素类型构造同型空数组，
                // 因为该字段在插件不同版本里可能是 string[] 也可能是 List<string> 的包装。
                fields["hotUpdateAssemblyDefinitions"].SetValue(settings, EmptyArray(fields["hotUpdateAssemblyDefinitions"].FieldType));
                // 清空「保留程序集」与「外部目录」：前者会额外产出不需要的 dll，
                // 后者会把工程外的文件混进包内，两者都会让清单与实际内容不一致。
                fields["preserveHotUpdateAssemblies"].SetValue(settings, Array.Empty<string>());
                fields["externalHotUpdateAssembliyDirs"].SetValue(settings, Array.Empty<string>());
                // 写回资产。Prebuild 读取的是磁盘上的设置，漏掉这一步等于什么都没改。
                Invoke(settingsType.GetMethod("Save", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null));

                // ---- 步骤二：执行 Prebuild。这是耗时最长的一步，会跑完整的 IL 分析 ----
                var prebuild = RequireType(PrebuildTypeName);
                Invoke(prebuild.GetMethod("GenerateAll", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null));

                // ---- 步骤三：收集产物并做存在性检查 ----
                var outputDirectory = GetOutputDirectory(context.Target);
                Directory.CreateDirectory(outputDirectory);
                var assemblyPaths = assemblyNames
                    .Select(name => Path.Combine(outputDirectory, name + ".dll"))
                    .ToArray();
                // 逐个核对文件是否存在。Prebuild 对「找不到源程序集」往往只是静默跳过，
                // 若不检查，清单会引用不存在的文件，客户端下载后必然校验失败。
                var missing = assemblyPaths.Where(path => !File.Exists(path)).ToArray();
                if (missing.Length > 0)
                    throw new InvalidOperationException($"HybridCLR did not produce hot update assembl(ies): {string.Join(", ", missing)}.");

                // ---- 步骤四：收集补充元数据（AOT 泛型实例化所需的 dll） ----
                // 这些文件由「IL2CPP 裁剪后」产出，目录可能还不存在（首次构建尚未裁剪），
                // 此时视为「没有元数据」而不是错误——某些平台/配置下确实不需要。
                var metadataPaths = Directory.Exists(GetMetadataDirectory(context.Target))
                    ? Directory.GetFiles(GetMetadataDirectory(context.Target), "*.dll", SearchOption.TopDirectoryOnly)
                        // 排除掉热更程序集本身：它们也在同一批文件里，重复计入会导致清单出现同名两条记录。
                        .Where(path => !assemblyNames.Contains(Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase))
                        .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                        .ToArray()
                    : Array.Empty<string>();
                // 新产出的 dll 需要被 Unity 导入，否则后续拷贝阶段可能拿不到最新的资产状态。
                AssetDatabase.Refresh();
                return new HotUpdateBuildArtifacts(
                    assemblyPaths,
                    metadataPaths,
                    manifestPath: null,
                    codePackagePath: outputDirectory,
                    // 还原委托交给调用方在构建结束时执行：此时不能立刻还原，
                    // 因为后续的拷贝/打包流程可能还需要插件保持「构建态」。
                    restore: () => Restore(settingsType, settings, fields, originalValues));
            }
            catch
            {
                // 失败路径就地还原：异常会向上抛给构建流程，而构建流程只会在 finally 里
                // Dispose 一个「从未成功返回」的产物，拿不到还原委托，所以必须在这里补上。
                Restore(settingsType, settings, fields, originalValues);
                throw;
            }
        }

        /// <summary>
        /// 关闭热更时把 HybridCLR 的 <c>enable</c> 置为 <c>false</c>。
        /// </summary>
        /// <remarks>
        /// 与 <see cref="Generate"/> 不同，这里用的是宽松的查找方式（找不到就静默返回）：
        /// 关闭热更的场景往往就是「没装插件」或「插件已被移除」，
        /// 此时抛异常会让「关闭热更」这个操作本身无法完成，属于本末倒置。
        /// <para>
        /// 只改 <c>enable</c>，不动程序集列表：保留用户的配置，下次重新开启时无需重填。
        /// </para>
        /// </remarks>
        public void Disable()
        {
            var settingsType = FindType(SettingsTypeName);
            // 插件不存在：没有需要关闭的东西。
            if (settingsType == null)
                return;
            var instanceProperty = settingsType.GetProperty("instance", BindingFlags.Public | BindingFlags.Static);
            var settings = instanceProperty?.GetValue(null);
            var enable = settingsType.GetField("enable", BindingFlags.Public | BindingFlags.Instance);
            // 实例或字段缺失（版本差异）：静默放弃，不阻断构建。
            if (settings == null || enable == null)
                return;
            enable.SetValue(settings, false);
            // 必须写回资产，否则下次打开工程时开关又是打开的。
            Invoke(settingsType.GetMethod("Save", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null));
        }

        /// <summary>取得指定平台的热更 dll 输出目录。</summary>
        /// <param name="target">目标平台。</param>
        /// <returns>绝对目录路径。</returns>
        /// <remarks>
        /// 优先调用插件的 <c>SettingsUtil.GetHotUpdateDllsOutputDirByTarget</c>：
        /// 它知道插件自己的目录约定，未来插件改布局也不影响本钩子。
        /// <para>
        /// 若该方法不存在或签名变了，回退到按插件默认布局手拼路径。
        /// 这种「有则用、无则回退」的宽松策略与 <see cref="Validate"/> 里的严格策略是刻意区分的：
        /// 输出目录错了会导致找不到文件从而报错，可自愈；而设置字段错了会静默产出错误的包。
        /// </para>
        /// </remarks>
        private static string GetOutputDirectory(BuildTarget target)
        {
            var settingsUtil = RequireType(SettingsUtilTypeName);
            var method = settingsUtil.GetMethod("GetHotUpdateDllsOutputDirByTarget", BindingFlags.Public | BindingFlags.Static);
            // 严格校验参数签名：泛型解析到错误重载时直接调用会抛参数错误，信息很难读。
            if (method != null && method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType == typeof(BuildTarget))
                return (string)Invoke(method, target)!;
            return Path.Combine(Directory.GetParent(Application.dataPath)!.FullName, "Library", "HybridCLR", "HotUpdateDlls", target.ToString());
        }

        /// <summary>取得指定平台的「IL2CPP 裁剪后程序集」目录，用于收集补充元数据。</summary>
        /// <param name="target">目标平台。</param>
        /// <returns>绝对目录路径。</returns>
        /// <remarks>
        /// 回退路径指向 <c>Library/HybridCLR/AssembliesPostIl2CppStrip</c>，
        /// 这是插件固定的中间产物位置；它与输出目录一样属于「可推导」的信息，
        /// 因此同样采用宽松解析。
        /// </remarks>
        private static string GetMetadataDirectory(BuildTarget target)
        {
            var settingsUtil = RequireType(SettingsUtilTypeName);
            var method = settingsUtil.GetMethod("GetAssembliesPostIl2CppStripOutputDirByTarget", BindingFlags.Public | BindingFlags.Static);
            if (method != null && method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType == typeof(BuildTarget))
                return (string)Invoke(method, target)!;
            return Path.Combine(Directory.GetParent(Application.dataPath)!.FullName, "Library", "HybridCLR", "AssembliesPostIl2CppStrip", target.ToString());
        }

        /// <summary>把五个字段恢复成构建前的原值并写回资产。</summary>
        /// <param name="settingsType">设置类型，用于定位静态 <c>Save</c>。</param>
        /// <param name="settings">设置实例。</param>
        /// <param name="fields">字段名到 <see cref="FieldInfo"/> 的映射。</param>
        /// <param name="originalValues">字段名到原值的映射。</param>
        /// <remarks>
        /// 逐个写回而不是跳过「值未变」的字段：判断「是否变化」需要在写入前再比一次，
        /// 而写回本身极其廉价，多做几次不会成为瓶颈，却能让逻辑保持线性可读。
        /// </remarks>
        private static void Restore(
            Type settingsType,
            object settings,
            IReadOnlyDictionary<string, FieldInfo> fields,
            IReadOnlyDictionary<string, object?> originalValues)
        {
            foreach (var pair in fields)
                pair.Value.SetValue(settings, originalValues[pair.Key]);
            // 同样必须 Save：只改内存不落盘，下次打开工程仍是被污染的值。
            Invoke(settingsType.GetMethod("Save", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null));
        }

        /// <summary>按目标字段的实际类型构造一个同型空数组。</summary>
        /// <param name="arrayType">数组字段的 <see cref="Type"/>。</param>
        /// <returns>长度为零的数组实例。</returns>
        /// <exception cref="InvalidOperationException">目标类型不是数组。</exception>
        /// <remarks>
        /// 不能直接传 <c>Array.Empty&lt;string&gt;()</c>：若插件把字段声明为 <c>string[]</c>
        /// 以外的数组类型（或子类化数组），<see cref="FieldInfo.SetValue(object, object)"/>
        /// 会因类型不匹配抛 <see cref="ArgumentException"/>。按元素类型动态构造最稳妥。
        /// </remarks>
        private static Array EmptyArray(Type arrayType)
        {
            var elementType = arrayType.GetElementType()
                ?? throw new InvalidOperationException($"HybridCLR setting '{arrayType.Name}' is not an array.");
            return Array.CreateInstance(elementType, 0);
        }

        /// <summary>要求类型的某个成员存在（字段或属性皆可）。</summary>
        /// <param name="type">目标类型。</param>
        /// <param name="name">成员名。</param>
        /// <param name="flags">绑定标志。</param>
        /// <returns>找到的成员。</returns>
        /// <exception cref="InvalidOperationException">成员不存在。</exception>
        private static MemberInfo RequireMember(Type type, string name, BindingFlags flags)
            => type.GetMember(name, flags).FirstOrDefault()
                ?? throw new InvalidOperationException($"HybridCLR type '{type.FullName}' does not expose '{name}'.");

        /// <summary>要求类型的某个公开实例字段存在。</summary>
        /// <param name="type">目标类型。</param>
        /// <param name="name">字段名。</param>
        /// <returns>字段信息。</returns>
        /// <exception cref="InvalidOperationException">字段不存在。</exception>
        /// <remarks>
        /// 与 <see cref="RequireMember"/> 分开是因为后续需要用 <see cref="FieldInfo"/> 读写，
        /// 而 <see cref="MemberInfo"/> 无法直接赋值。
        /// </remarks>
        private static FieldInfo RequireField(Type type, string name)
            => type.GetField(name, BindingFlags.Public | BindingFlags.Instance)
                ?? throw new InvalidOperationException($"HybridCLR type '{type.FullName}' does not expose field '{name}'.");

        /// <summary>要求类型存在。</summary>
        /// <param name="name">类型全名。</param>
        /// <returns>解析到的类型。</returns>
        /// <exception cref="InvalidOperationException">未找到该类型，异常信息给出安装指引。</exception>
        private static Type RequireType(string name)
            => FindType(name)
                ?? throw new InvalidOperationException($"HybridCLR type '{name}' was not found. Install and initialize com.code-philosophy.hybridclr before enabling hot update.");

        /// <summary>
        /// 在所有已加载程序集中按全名查找类型。
        /// </summary>
        /// <param name="name">类型全名。</param>
        /// <returns>找到的类型；不存在返回 null。</returns>
        /// <remarks>
        /// 不用 <see cref="Type.GetType(string)"/>：它只查当前程序集与 mscorlib，
        /// 找不到插件程序集里的类型。遍历 <see cref="AppDomain.CurrentDomain"/> 的已加载程序集最可靠。
        /// <para>
        /// <c>throwOnError: false</c> 是必要的：某些程序集在类型加载失败时会抛异常，
        /// 而我们要的只是「能解析就解析」，失败就跳过。
        /// </para>
        /// </remarks>
        private static Type? FindType(string name)
            => AppDomain.CurrentDomain.GetAssemblies()
                .Select(assembly => assembly.GetType(name, throwOnError: false))
                .FirstOrDefault(type => type != null);

        /// <summary>调用静态方法，并把内部异常解包后原样抛出。</summary>
        /// <param name="method">要调用的方法；为 null 视为配置错误。</param>
        /// <param name="arguments">调用参数。</param>
        /// <returns>方法返回值。</returns>
        /// <exception cref="InvalidOperationException">方法为 null。</exception>
        /// <remarks>
        /// <see cref="MethodInfo.Invoke(object, object[])"/> 会把被调方抛出的异常包进
        /// <see cref="TargetInvocationException"/>。直接向上抛会让调用栈里多一层无意义的包装，
        /// 也让「捕获 HybridCLR 的特定异常」变得困难，因此这里解包后重新抛出原始异常。
        /// <para>
        /// 用 <c>when</c> 过滤保证 <c>InnerException</c> 非空——理论上必然非空，
        /// 但显式判断能避免空引用掩盖问题。
        /// </para>
        /// </remarks>
        private static object? Invoke(MethodInfo? method, params object?[] arguments)
        {
            if (method == null)
                throw new InvalidOperationException("Required HybridCLR method was not found.");
            try
            {
                return method.Invoke(null, arguments);
            }
            catch (TargetInvocationException exception) when (exception.InnerException != null)
            {
                throw exception.InnerException;
            }
        }
    }
}

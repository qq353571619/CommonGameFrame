#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Core
{
    /// <summary>已成功加载的热更程序集记录。</summary>
    public sealed class LoadedHotUpdateAssembly
    {
        public LoadedHotUpdateAssembly(string assemblyName, string sha256)
        {
            AssemblyName = assemblyName;
            Sha256 = sha256;
        }

        /// <summary>程序集名。</summary>
        public string AssemblyName { get; }

        /// <summary>加载时的内容哈希。用于下次启动判断「同一个程序集内容是否变了」。</summary>
        public string Sha256 { get; }
    }

    /// <summary>
    /// 底层加载后端抽象。把 HybridCLR 的具体调用隔离出去，
    /// 好处是单测里可以注入假后端，不必真的跑起来一整套 HybridCLR 运行时。
    /// </summary>
    public interface IHybridClrLoadBackend
    {
        /// <summary>加载 AOT 补充元数据（HybridCLR 泛型实例化所需）。</summary>
        void LoadMetadata(byte[] bytes, string assemblyName);

        /// <summary>加载业务程序集并返回加载结果。</summary>
        Assembly LoadAssembly(byte[] bytes, string assemblyName);
    }

    /// <summary>
    /// 程序集加载失败异常。额外携带「已经成功加载的程序集清单」，
    /// 因为 CLR 无法卸载程序集，上层需要知道进程已被污染到什么程度，才能决定是回滚还是要求重启。
    /// </summary>
    public sealed class HotUpdateAssemblyLoadException : InvalidOperationException
    {
        public HotUpdateAssemblyLoadException(
            string assemblyName,
            Exception innerException,
            IReadOnlyList<LoadedHotUpdateAssembly>? loadedAssemblies = null)
            : base($"Failed to load hot update assembly '{assemblyName}'.", innerException)
        {
            AssemblyName = assemblyName;
            LoadedAssemblies = (loadedAssemblies ?? Array.Empty<LoadedHotUpdateAssembly>()).ToArray();
        }

        /// <summary>失败的（或引发失败的）程序集名。</summary>
        public string AssemblyName { get; }

        /// <summary>失败发生时已经加载成功的热更程序集。</summary>
        public IReadOnlyList<LoadedHotUpdateAssembly> LoadedAssemblies { get; }
    }

    /// <summary>热更程序集加载器契约。</summary>
    public interface IHotUpdateAssemblyLoader
    {
        /// <summary>按清单加载全部元数据与业务程序集。</summary>
        /// <param name="manifest">已校验的清单。</param>
        /// <param name="packageDirectory">包目录。</param>
        /// <returns>本次新加载的程序集（已加载过的不会重复返回）。</returns>
        Task<IReadOnlyList<LoadedHotUpdateAssembly>> LoadAsync(
            HotUpdateManifest manifest,
            string packageDirectory,
            CancellationToken cancellationToken = default);
    }

    /// <summary>HybridCLR 加载器选项。</summary>
    public sealed class HybridClrAssemblyLoaderOptions
    {
        /// <summary>
        /// 元数据加载模式。SuperSet 是官方推荐值，兼容性最好；
        /// 可选值由 HybridCLR 枚举定义，运行时通过反射校验。
        /// </summary>
        public string MetadataMode { get; set; } = "SuperSet";
    }

    /// <summary>
    /// 基于 HybridCLR 的热更程序集加载器。
    /// </summary>
    /// <remarks>
    /// 两个关键约束决定了这里的实现形态：
    /// <list type="number">
    /// <item>CLR 中程序集<b>加载后无法卸载</b>，所以已加载记录必须是进程级静态状态，
    /// 并且同一个程序集名不允许以不同内容重复加载——只能提示用户重启。</item>
    /// <item>元数据必须先于业务程序集加载，否则泛型代码会在运行期抛异常。</item>
    /// </list>
    /// 加载顺序：先全部元数据，再按依赖 DFS 加载业务程序集。
    /// </remarks>
    public sealed class HybridClrAssemblyLoader : IHotUpdateAssemblyLoader
    {
        /// <summary>进程级已加载程序集表。静态是刻意的：它跟随进程生命周期，不能随对象回收。</summary>
        private static readonly ConcurrentDictionary<string, LoadedHotUpdateAssembly> LoadedAssemblies = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>进程级已加载元数据表。记录哈希与模式，用于检测「同名字不同内容」。</summary>
        private static readonly Dictionary<string, (string Sha256, string MetadataMode)> LoadedMetadata = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>串行化整个加载过程。并发加载同一批程序集会触发 CLR 的重复定义错误。</summary>
        private static readonly object LoadGate = new();

        /// <summary>底层加载后端。为 null 时延迟创建默认的 HybridCLR 反射后端。</summary>
        private IHybridClrLoadBackend? _backend;

        /// <summary>构造时保存的选项。反射后端需要从中读取元数据模式。</summary>
        private readonly HybridClrAssemblyLoaderOptions _options;

        /// <summary>本实例使用的元数据模式字符串。</summary>
        private readonly string _metadataMode;

        /// <param name="backend">自定义后端，测试时可传假实现。</param>
        /// <param name="options">加载选项。</param>
        public HybridClrAssemblyLoader(IHybridClrLoadBackend? backend = null, HybridClrAssemblyLoaderOptions? options = null)
        {
            _options = options ?? new HybridClrAssemblyLoaderOptions();
            _metadataMode = _options.MetadataMode;
            _backend = backend;
        }

        /// <summary>当前进程是否已经加载过热更程序集。用于判断「热更代码是否已生效」。</summary>
        internal static bool HasLoadedAssemblies => !LoadedAssemblies.IsEmpty;

        /// <summary>加载清单中的全部程序集。</summary>
        public Task<IReadOnlyList<LoadedHotUpdateAssembly>> LoadAsync(
            HotUpdateManifest manifest,
            string packageDirectory,
            CancellationToken cancellationToken = default)
        {
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));

            // 加载前再校验一次文件哈希：从「清单校验通过」到「此刻读文件」之间，磁盘内容可能已变。
            HotUpdatePackageVerifier.Verify(manifest, packageDirectory);

            lock (LoadGate)
            {
                // 延迟创建后端：只有真的要加载时才去反射找 HybridCLR 类型，
                // 这样没装 HybridCLR 的项目在不开热更时不会因为类型缺失而报错。
                var backend = _backend ??= new HybridClrReflectionBackend(_options);

                var loaded = new List<LoadedHotUpdateAssembly>();

                // 第一步：全部元数据。必须在任何业务程序集之前完成。
                foreach (var metadata in manifest.Metadata)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    LoadMetadata(backend, metadata, packageDirectory);
                }

                var byName = manifest.Assemblies.ToDictionary(assembly => assembly.AssemblyName, StringComparer.OrdinalIgnoreCase);
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // 记录第一个失败。为什么不在第一个失败处直接抛出？
                // 因为要让尽可能多的程序集加载完，才能准确报告「进程已被污染到哪一步」，
                // 上层据此决定是否需要强制重启。
                HotUpdateAssemblyLoadException? failure = null;
                foreach (var assembly in manifest.Assemblies)
                {
                    try
                    {
                        LoadAssembly(backend, assembly, byName, visited, packageDirectory, cancellationToken, loaded);
                    }
                    catch (OperationCanceledException)
                    {
                        // 取消是控制流信号，不是加载失败，必须原样抛出而不是被记成 failure。
                        throw;
                    }
                    catch (Exception exception)
                    {
                        // 已有失败记录时继续尝试后续程序集，但不覆盖首个失败信息。
                        if (failure != null)
                            continue;

                        // 若本身就是加载异常，沿用其内部异常，保留最原始的根因。
                        var loadException = exception as HotUpdateAssemblyLoadException;
                        failure = new HotUpdateAssemblyLoadException(
                            loadException?.AssemblyName ?? assembly.AssemblyName,
                            loadException?.InnerException ?? exception);
                    }
                }

                if (failure != null)
                {
                    // 汇总「确实已成功加载且哈希与清单一致」的程序集，供上层判断污染范围。
                    var availableAssemblies = manifest.Assemblies
                        .Where(candidate => LoadedAssemblies.TryGetValue(candidate.AssemblyName, out var record) &&
                            string.Equals(record.Sha256, candidate.Sha256, StringComparison.OrdinalIgnoreCase))
                        .Select(candidate => LoadedAssemblies[candidate.AssemblyName])
                        .ToArray();
                    throw new HotUpdateAssemblyLoadException(failure.AssemblyName, failure.InnerException, availableAssemblies);
                }

                return Task.FromResult<IReadOnlyList<LoadedHotUpdateAssembly>>(loaded);
            }
        }

        /// <summary>加载单个元数据程序集，已加载且一致时直接跳过。</summary>
        private void LoadMetadata(IHybridClrLoadBackend backend, HotUpdateMetadataManifest metadata, string packageDirectory)
        {
            if (LoadedMetadata.TryGetValue(metadata.AssemblyName, out var existing))
            {
                // 同名元数据已加载：内容与模式都一致才算「重复加载」，可以安全跳过。
                if (!string.Equals(existing.Sha256, metadata.Sha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(existing.MetadataMode, _metadataMode, StringComparison.Ordinal))
                    throw new InvalidOperationException($"AOT metadata assembly '{metadata.AssemblyName}' is already loaded with different content or mode. Restart the application to change it.");
                return;
            }

            var path = HotUpdatePackagePaths.ResolvePackageFile(packageDirectory, metadata.FileName);

            // 元数据必须整块读入内存交给 HybridCLR，格式上就是内存中的 PE 镜像。
            backend.LoadMetadata(File.ReadAllBytes(path), metadata.AssemblyName);
            LoadedMetadata.Add(metadata.AssemblyName, (metadata.Sha256, _metadataMode));
        }

        /// <summary>
        /// 递归加载单个业务程序集：先加载其依赖（后序 DFS），再加载自身。
        /// </summary>
        /// <remarks>
        /// <paramref name="visited"/> 兼作两用：既避免重复加载，也天然处理了菱形依赖。
        /// 清单在读取阶段已校验无环，因此这里不需要额外的环检测。
        /// </remarks>
        private void LoadAssembly(
            IHybridClrLoadBackend backend,
            HotUpdateAssemblyManifest assembly,
            IReadOnlyDictionary<string, HotUpdateAssemblyManifest> byName,
            HashSet<string> visited,
            string packageDirectory,
            CancellationToken cancellationToken,
            List<LoadedHotUpdateAssembly> loaded)
        {
            // 首次访问标记；已在集合内说明本次已处理过（或正在上层递归中）。
            if (!visited.Add(assembly.AssemblyName))
                return;

            // 后序处理：依赖先加载，保证 CLR 解析类型时依赖已就绪。
            foreach (var dependency in assembly.Dependencies)
                LoadAssembly(backend, byName[dependency], byName, visited, packageDirectory, cancellationToken, loaded);

            cancellationToken.ThrowIfCancellationRequested();

            if (LoadedAssemblies.TryGetValue(assembly.AssemblyName, out var existing))
            {
                // 已加载但内容不同：无法卸载旧程序集，只能要求重启。
                if (!string.Equals(existing.Sha256, assembly.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new HotUpdateAssemblyLoadException(
                        assembly.AssemblyName,
                        new InvalidOperationException($"Hot update assembly '{assembly.AssemblyName}' is already loaded with different content. Restart the application to change it."));

                // 内容一致，视为幂等复用。
                return;
            }

            var path = HotUpdatePackagePaths.ResolvePackageFile(packageDirectory, assembly.FileName);
            var bytes = File.ReadAllBytes(path);

            Assembly runtimeAssembly;
            try
            {
                runtimeAssembly = backend.LoadAssembly(bytes, assembly.AssemblyName);
            }
            catch (Exception exception)
            {
                // 包一层以补充程序集名，原始异常通过 InnerException 保留。
                throw new HotUpdateAssemblyLoadException(assembly.AssemblyName, exception);
            }

            // 校验加载结果：确保加载到的确实是清单声明的那个程序集。
            // 这一步能挡住「文件名对但内容被换成另一个程序集」的情况。
            if (runtimeAssembly == null || !string.Equals(runtimeAssembly.GetName().Name, assembly.AssemblyName, StringComparison.OrdinalIgnoreCase))
                throw new HotUpdateAssemblyLoadException(
                    assembly.AssemblyName,
                    new InvalidOperationException($"Loaded assembly name does not match manifest entry '{assembly.AssemblyName}'."));

            var record = new LoadedHotUpdateAssembly(assembly.AssemblyName, assembly.Sha256);

            // TryAdd 而非索引赋值：并发下可能已被别的实例加载完成，此时保持先到的那份。
            LoadedAssemblies.TryAdd(assembly.AssemblyName, record);
            loaded.Add(record);
        }

        /// <summary>
        /// 通过反射调用 HybridCLR 的默认后端。
        /// </summary>
        /// <remarks>
        /// 为什么用反射而不是直接引用：框架核心包不能在编译期依赖 HybridCLR，
        /// 否则没装热更的项目会直接编译失败。反射把依赖推迟到运行期，找不到就给出明确提示。
        /// </remarks>
        private sealed class HybridClrReflectionBackend : IHybridClrLoadBackend
        {
            /// <summary>HybridCLR 的 RuntimeApi 类型。</summary>
            private readonly Type _runtimeApi;

            /// <summary>元数据加载方法。</summary>
            private readonly MethodInfo _loadMetadata;

            /// <summary>已解析好的元数据模式枚举值（装箱后作为调用参数）。</summary>
            private readonly object _metadataMode;

            public HybridClrReflectionBackend(HybridClrAssemblyLoaderOptions options)
            {
                _runtimeApi = ResolveType("HybridCLR.RuntimeApi")
                    ?? throw new InvalidOperationException("HybridCLR.RuntimeApi was not found. Install and initialize HybridCLR, or inject a loader backend for tests.");

                _loadMetadata = _runtimeApi.GetMethod("LoadMetadataForAOTAssembly", BindingFlags.Public | BindingFlags.Static)
                    ?? throw new InvalidOperationException("HybridCLR.RuntimeApi.LoadMetadataForAOTAssembly was not found.");

                // 签名校验：HybridCLR 不同版本可能改动方法签名，提前检查能给出可读的报错，
                // 而不是等到 Invoke 时才抛参数不匹配。
                var parameters = _loadMetadata.GetParameters();
                if (parameters.Length != 2 || parameters[0].ParameterType != typeof(byte[]) ||
                    !parameters[1].ParameterType.IsEnum || !_loadMetadata.ReturnType.IsEnum)
                    throw new InvalidOperationException("HybridCLR.RuntimeApi.LoadMetadataForAOTAssembly has an unsupported signature.");

                // 把配置里的字符串模式解析成真实枚举值，并确认该值在枚举中有定义
                // （Enum.TryParse 对数字字符串也会成功，所以还要 IsDefined 兜一层）。
                if (!Enum.TryParse(parameters[1].ParameterType, options.MetadataMode, ignoreCase: false, out var mode) || !Enum.IsDefined(parameters[1].ParameterType, mode!))
                    throw new InvalidOperationException($"HybridCLR metadata mode '{options.MetadataMode}' is invalid.");
                _metadataMode = mode!;
            }

            /// <summary>调用 HybridCLR 加载元数据。</summary>
            public void LoadMetadata(byte[] bytes, string assemblyName)
            {
                try
                {
                    var result = _loadMetadata.Invoke(null, new[] { bytes, _metadataMode });

                    // HybridCLR 用枚举返回值表示错误码，0 为成功。
                    if (Convert.ToInt32(result) != 0)
                        throw new InvalidOperationException($"HybridCLR returned error code {result}.");
                }
                catch (TargetInvocationException exception) when (exception.InnerException != null)
                {
                    // 反射调用会把真实异常包一层，这里剥开以保留根因。
                    throw new InvalidOperationException($"Failed to load AOT metadata for '{assemblyName}'.", exception.InnerException);
                }
            }

            /// <summary>加载业务程序集。HybridCLR 场景下 <see cref="Assembly.Load(byte[])"/> 会被其运行时接管。</summary>
            public Assembly LoadAssembly(byte[] bytes, string assemblyName) => Assembly.Load(bytes);

            /// <summary>
            /// 查找 HybridCLR 类型。先按无程序集限定的全名找，失败再依次尝试已知程序集名，
            /// 因为不同版本的 HybridCLR 程序集命名有过变化。
            /// </summary>
            private static Type? ResolveType(string fullName)
            {
                var type = Type.GetType(fullName, throwOnError: false);
                if (type != null)
                    return type;

                foreach (var assemblyName in new[] { "HybridCLR.Runtime", "HybridCLR" })
                {
                    type = Type.GetType($"{fullName}, {assemblyName}", throwOnError: false);
                    if (type != null)
                        return type;
                }
                return null;
            }
        }
    }
}

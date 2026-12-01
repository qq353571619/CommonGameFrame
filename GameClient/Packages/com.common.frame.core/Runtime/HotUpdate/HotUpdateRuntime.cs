#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.Core
{
    /// <summary>热更激活结果。把「成功与否」拆成多个维度，便于上层做精细决策。</summary>
    public sealed class HotUpdateActivationResult
    {
        public HotUpdateActivationResult(
            bool succeeded,
            bool degraded,
            bool usedBundledFallback,
            HotUpdateActivatedPackage? package,
            IReadOnlyList<string> rejectedModuleIds,
            bool restartRequired,
            int loadedAssemblyCount)
        {
            Succeeded = succeeded;
            Degraded = degraded;
            UsedBundledFallback = usedBundledFallback;
            Package = package;
            RejectedModuleIds = rejectedModuleIds;
            RestartRequired = restartRequired;
            LoadedAssemblyCount = loadedAssemblyCount;
        }

        /// <summary>是否成功激活。</summary>
        public bool Succeeded { get; }

        /// <summary>是否为降级运行：有模块因加载失败被剔除。</summary>
        public bool Degraded { get; }

        /// <summary>是否使用了随包内置版本作为回退。</summary>
        public bool UsedBundledFallback { get; }

        /// <summary>实际生效的包；全流程失败时为上一个可用包。</summary>
        public HotUpdateActivatedPackage? Package { get; }

        /// <summary>被剔除的模块 Id 列表。</summary>
        public IReadOnlyList<string> RejectedModuleIds { get; }

        /// <summary>
        /// 是否需要重启才能完全生效。程序集一旦加载就无法卸载，
        /// 因此只要加载过任何热更程序集，回滚就只能延期到下次启动。
        /// </summary>
        public bool RestartRequired { get; }

        /// <summary>本次加载的程序集数量。</summary>
        public int LoadedAssemblyCount { get; }
    }

    /// <summary>热更运行时选项。</summary>
    public sealed class HotUpdateRuntimeOptions
    {
        /// <summary>失败处置策略。</summary>
        public HotUpdateFailurePolicy FailurePolicy { get; set; } = HotUpdateFailurePolicy.FailFast;

        /// <summary>随包内置包源，用于 BundledFallback 策略。</summary>
        public IHotUpdatePackageSource? BundledPackageSource { get; set; }

        /// <summary>包存储，默认落在 persistentDataPath。</summary>
        public HotUpdatePackageStore? PackageStore { get; set; }

        /// <summary>程序集加载器，默认 HybridCLR。</summary>
        public IHotUpdateAssemblyLoader? AssemblyLoader { get; set; }
    }

    /// <summary>
    /// 热更运行时：编排「拿包 → 校验 → 落盘 → 加载程序集 → 重启内核 → 改激活指针」整条链路。
    /// </summary>
    /// <remarks>
    /// 最重要的设计原则是<b>「指针最后改」</b>：整个流程中只要有任何一步失败，
    /// 激活指针仍指向旧版本，下次启动依然可用。因此失败最坏的结果是「这次热更没生效」，
    /// 而不是「游戏起不来」。
    ///
    /// 另一个现实约束是程序集无法卸载：已经加载进来的东西收不回去，
    /// 所以所有回滚都只能回滚「模块清单」与「指针」，并把 <c>RestartRequired</c> 置为 true 提示重启。
    /// </remarks>
    public sealed class HotUpdateRuntime
    {
        /// <summary>串行化激活流程（信号量而非 lock，因为内部要 await）。</summary>
        private readonly SemaphoreSlim _gate = new(1, 1);

        /// <summary>代码包名，参与所有路径拼接。</summary>
        private readonly string _codePackageName;

        /// <summary>失败处置策略。</summary>
        private readonly HotUpdateFailurePolicy _failurePolicy;

        /// <summary>可选的随包内置包源。</summary>
        private readonly IHotUpdatePackageSource? _bundledSource;

        /// <summary>包存储。</summary>
        private readonly HotUpdatePackageStore _store;

        /// <summary>程序集加载器。</summary>
        private readonly IHotUpdateAssemblyLoader _loader;

        /// <summary>热更模块注册表。</summary>
        private readonly HotUpdateModuleRegistry _registry;

        /// <summary>基础模块清单的取值委托。每次现取，避免持有过期快照。</summary>
        private readonly Func<IReadOnlyList<ModuleDescriptor>> _baseModules;

        /// <summary>内核单例。热更需要重启内核才能让新模块生效。</summary>
        private readonly CommonKernel _kernel;

        /// <summary>本次运行期内是否已加载过热更程序集。用于判断重启是否必要。</summary>
        private bool _hotAssembliesLoaded;

        /// <param name="codePackageName">代码包名。</param>
        /// <param name="baseModules">基础模块清单提供者。</param>
        /// <param name="options">可选配置。</param>
        public HotUpdateRuntime(
            string codePackageName,
            Func<IReadOnlyList<ModuleDescriptor>> baseModules,
            HotUpdateRuntimeOptions? options = null)
        {
            _codePackageName = HotUpdatePackagePaths.ValidateCodePackageName(codePackageName);
            _baseModules = baseModules ?? throw new ArgumentNullException(nameof(baseModules));

            options ??= new HotUpdateRuntimeOptions();
            _failurePolicy = options.FailurePolicy;
            _bundledSource = options.BundledPackageSource;

            // 未注入则用默认实现，保证开箱可用。
            _store = options.PackageStore ?? new HotUpdatePackageStore();
            _loader = options.AssemblyLoader ?? new HybridClrAssemblyLoader();
            _registry = new HotUpdateModuleRegistry();
            _kernel = CommonKernel.Instance;
        }

        /// <summary>热更模块注册表，供内核启动时读取。</summary>
        public HotUpdateModuleRegistry Modules => _registry;

        /// <summary>读取当前激活的包。无激活版本时返回 null。</summary>
        public HotUpdateActivatedPackage? GetActivePackage() => _store.GetActive(_codePackageName);

        /// <summary>
        /// 恢复上次成功激活的版本。启动时最常用：不需要下载，直接把磁盘上已提交的包重新加载进来。
        /// </summary>
        /// <returns>无可用包时返回 null。非 FailFast 策略下读取出错也返回 null（视为无包）。</returns>
        public async Task<HotUpdateActivationResult?> ResumeAsync(CancellationToken cancellationToken = default)
        {
            HotUpdateActivatedPackage? active;
            try
            {
                active = GetActivePackage();
            }
            catch (Exception exception) when (_failurePolicy != HotUpdateFailurePolicy.FailFast && exception is not OperationCanceledException)
            {
                // 指针被写坏等情况：宽松策略下记录后当作「没有激活版本」继续启动，
                // 这样玩家至少能进到基础版本的游戏里。
                Debug.LogException(exception);
                return null;
            }

            // 从未热更过，交给正常启动流程。
            if (active == null)
                return null;

            // 已提交的包必然在磁盘上，用目录包源即可。
            return await ActivateAsync(new HotUpdateDirectoryPackageSource(active.PackageDirectory), cancellationToken);
        }

        /// <summary>
        /// 从指定包源激活热更包。这是整条链路的主入口。
        /// </summary>
        /// <param name="source">首选包源（远端、本地目录等）。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        public async Task<HotUpdateActivationResult> ActivateAsync(
            IHotUpdatePackageSource source,
            CancellationToken cancellationToken = default)
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));

            // 同一时刻只允许一个激活流程，避免两个包同时改激活指针。
            await _gate.WaitAsync(cancellationToken);
            try
            {
                var events = CaptureEvents();

                // 记录「失败时要回到哪里」：旧包 + 旧模块清单。
                // 注意这里用 GetRecoverableActivePackage 而非 GetActivePackage：
                // 旧指针读不出来时不应该让新包也装不了。
                var previousPackage = GetRecoverableActivePackage();
                var previousModules = _registry.Modules;
                events?.Publish(new HotUpdateCheckStarted(_codePackageName));

                Exception? lastException = null;
                Exception? rollbackFailure = null;

                // 候选包源列表：首选源 + （策略允许时）内置回退源。
                var sources = new List<(IHotUpdatePackageSource Source, bool Bundled)>
                {
                    (source, false)
                };
                if (_failurePolicy == HotUpdateFailurePolicy.BundledFallback && _bundledSource != null)
                    sources.Add((_bundledSource, true));

                for (var index = 0; index < sources.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // 每个源各自使用独立的暂存包与状态变量，避免上一轮的残留影响下一轮。
                    HotUpdateStagedPackage? staged = null;
                    HotUpdateActivatedPackage? activated = null;
                    IReadOnlyList<LoadedHotUpdateAssembly> loadedAssemblies = Array.Empty<LoadedHotUpdateAssembly>();
                    IReadOnlyList<ModuleDescriptor> descriptors = Array.Empty<ModuleDescriptor>();
                    var rejected = new List<string>();
                    try
                    {
                        // ---- 第一步：落盘 ----
                        staged = _store.CreateStagedPackage(_codePackageName);
                        await sources[index].Source.CopyManifestAsync(staged.ManifestPath, cancellationToken);
                        var manifest = HotUpdateManifestReader.Read(staged.ManifestPath, Application.platform);

                        // 包名必须与本次激活的包一致，否则可能把另一个功能的包装进来。
                        if (!string.Equals(manifest.CodePackageName, _codePackageName, StringComparison.Ordinal))
                            throw new InvalidDataException($"Manifest code package '{manifest.CodePackageName}' does not match '{_codePackageName}'.");

                        // 清单里的策略必须与运行时配置一致，避免「配置说回退、包里说快速失败」的错位。
                        if (manifest.FailurePolicy != _failurePolicy.ToString())
                            throw new InvalidDataException($"Manifest failure policy '{manifest.FailurePolicy}' does not match configured policy '{_failurePolicy}'.");

                        // 按清单逐个拉取文件到暂存目录。
                        foreach (var metadata in manifest.Metadata)
                            await sources[index].Source.CopyFileAsync(metadata.FileName, Path.Combine(staged.DirectoryPath, metadata.FileName), cancellationToken);
                        foreach (var assembly in manifest.Assemblies)
                            await sources[index].Source.CopyFileAsync(assembly.FileName, Path.Combine(staged.DirectoryPath, assembly.FileName), cancellationToken);

                        // ---- 第二步：校验落地内容 ----
                        // 必须校验「磁盘上的实际文件」而不是信任下载过程，传输截断/磁盘写入失败都能在这里暴露。
                        HotUpdatePackageVerifier.Verify(manifest, staged.DirectoryPath);

                        // ---- 第三步：升格为正式版本（但先不改激活指针）----
                        activated = _store.Promote(staged, manifest);
                        events?.Publish(new HotUpdateCheckSucceeded(manifest.Version, manifest.BuildNumber, manifest.CodePackageName));
                        events?.Publish(new HotUpdateActivationStarted(manifest.Version, manifest.BuildNumber));

                        // ---- 第四步：加载程序集 ----
                        loadedAssemblies = await _loader.LoadAsync(manifest, activated.PackageDirectory, cancellationToken);
                        _hotAssembliesLoaded |= loadedAssemblies.Count > 0;

                        descriptors = manifest.Assemblies.SelectMany(assembly => assembly.Modules).ToArray();

                        // ---- 第五步：校验模块类型是否真的可解析 ----
                        // 程序集可能加载成功但模块类型名写错，这种情况必须在重启内核前发现。
                        if (!TryValidateModuleTypes(descriptors, out var unresolved))
                        {
                            // 严格策略：类型解析不了就不能继续。
                            if (_failurePolicy != HotUpdateFailurePolicy.ContinueWithoutOptionalFeatures)
                                throw new InvalidOperationException($"Hot update modules could not be resolved: {string.Join(", ", unresolved)}.");

                            // 宽松策略：剔除无法解析的模块及其下游依赖，降级启动。
                            var filtered = FilterRejected(descriptors, unresolved);
                            rejected = descriptors.Where(descriptor => filtered.All(module => module.Id != descriptor.Id)).Select(descriptor => descriptor.Id).ToList();
                            descriptors = filtered;
                        }

                        // ---- 第六步：注册模块并重启内核 ----
                        _registry.Replace(descriptors);
                        await RestartKernelAsync(ComposeModules(descriptors), cancellationToken);

                        // ---- 第七步：一切就绪，才改激活指针 ----
                        // 顺序不能提前：指针一旦改掉，失败时就无法自动回到旧版本。
                        _store.Activate(_codePackageName, activated);
                        events?.Publish(new HotUpdateActivationSucceeded(manifest.Version, manifest.BuildNumber));
                        return new HotUpdateActivationResult(
                            succeeded: true,
                            degraded: rejected.Count > 0,
                            usedBundledFallback: sources[index].Bundled,
                            activated,
                            rejected,
                            restartRequired: false,
                            loadedAssemblyCount: loadedAssemblies.Count);
                    }
                    catch (Exception exception)
                    {
                        lastException = exception;

                        // 部分加载的情况：加载器报告了「已经进去的程序集」，要把这个事实记下来，
                        // 因为它决定了回滚是否只能延后到重启。
                        var partiallyLoaded = (exception as HotUpdateAssemblyLoadException)?.LoadedAssemblies;
                        if (partiallyLoaded != null && partiallyLoaded.Count > 0)
                        {
                            loadedAssemblies = partiallyLoaded;
                            _hotAssembliesLoaded = true;
                        }

                        events?.Publish(new HotUpdateActivationFailed(
                            activated?.Manifest.Version ?? "unknown",
                            activated?.Manifest.BuildNumber ?? 0,
                            exception.Message));

                        // 清理暂存包。已升格（Promote 成功）的包不会真的被删除，Dispose 内部会判断。
                        if (staged != null)
                        {
                            try
                            {
                                staged.Dispose();
                            }
                            catch (Exception cleanupException)
                            {
                                // 清理失败不能盖掉真正的激活异常。
                                Debug.LogException(cleanupException);
                            }
                        }

                        // ---- 宽松策略的降级恢复路径 ----
                        // 前提：包已经升格成功（activated != null），只是加载/重启阶段出的问题。
                        if (_failurePolicy == HotUpdateFailurePolicy.ContinueWithoutOptionalFeatures && activated != null)
                        {
                            var recoveryRejected = rejected
                                .Concat(GetRejectedModules(activated.Manifest, exception))
                                .Distinct(StringComparer.Ordinal)
                                .ToList();
                            if (recoveryRejected.Count > 0)
                            {
                                var manifest = activated.Manifest;

                                // 候选集：优先用已解出的 descriptors；为空时退回清单里的全部模块。
                                var candidates = descriptors.Count > 0
                                    ? descriptors
                                    : manifest.Assemblies.SelectMany(assembly => assembly.Modules).ToArray();
                                var recovered = FilterRejected(candidates, recoveryRejected);

                                // 若加载器报告了部分成功，则只保留「所属程序集确实已加载」的模块，
                                // 否则重启内核时会找不到类型而再次失败。
                                if (partiallyLoaded != null)
                                {
                                    var loadedAssemblyNames = partiallyLoaded.Select(assembly => assembly.AssemblyName).ToArray();
                                    recovered = recovered.Where(descriptor => loadedAssemblyNames.Contains(descriptor.AssemblyName, StringComparer.OrdinalIgnoreCase)).ToArray();
                                }

                                rejected = recoveryRejected
                                    .Concat(candidates.Where(descriptor => recovered.All(module => module.Id != descriptor.Id)).Select(descriptor => descriptor.Id))
                                    .Distinct(StringComparer.Ordinal)
                                    .ToList();
                                descriptors = recovered;

                                // 回滚到「上一个可用包 + 保留下来的模块」，得到一个能跑的组合。
                                var retainedModules = previousModules.Count > 0 ? previousModules : descriptors;
                                var restoreFailure = await RollbackAsync(events, activated.Manifest, previousPackage, retainedModules);

                                // 取消优先原样抛出，但回滚也失败时要一起报告。
                                if (exception is OperationCanceledException)
                                {
                                    if (restoreFailure != null)
                                        throw new AggregateException("Hot update activation cancellation and rollback failed.", exception, restoreFailure);
                                    throw;
                                }
                                if (restoreFailure != null)
                                    throw restoreFailure;

                                // 降级成功：succeeded = true 但 degraded = true，调用方据此提示功能受限。
                                return new HotUpdateActivationResult(true, true, sources[index].Bundled, previousPackage, rejected, restartRequired: HasLoadedHotAssemblies, loadedAssemblyCount: loadedAssemblies.Count);
                            }
                        }

                        // ---- 通用回滚路径 ----
                        if (activated != null)
                        {
                            var restoreFailure = await RollbackAsync(events, activated.Manifest, previousPackage, previousModules);

                            // ??= 只保留第一个回滚失败原因，避免被后续覆盖。
                            rollbackFailure ??= restoreFailure;
                        }

                        // 取消：直接结束，不再尝试下一个包源。
                        if (exception is OperationCanceledException)
                        {
                            if (rollbackFailure != null)
                                throw new AggregateException("Hot update activation cancellation and rollback failed.", exception, rollbackFailure);
                            throw;
                        }

                        // 快速失败：立即抛出，不再尝试内置回退。
                        if (_failurePolicy == HotUpdateFailurePolicy.FailFast)
                        {
                            if (rollbackFailure != null)
                                throw new AggregateException("Hot update activation and rollback failed.", exception, rollbackFailure);
                            throw;
                        }

                        // 其余策略：继续循环，尝试下一个包源（即内置回退版本）。
                    }
                }

                // ---- 所有包源都失败 ----
                if (lastException is OperationCanceledException)
                    throw lastException;

                if (rollbackFailure != null)
                {
                    // 避免把同一个异常包两次。
                    var failures = lastException == null || ReferenceEquals(lastException, rollbackFailure)
                        ? new Exception[] { rollbackFailure }
                        : new Exception[] { lastException, rollbackFailure };
                    throw new AggregateException("Hot update activation and rollback failed.", failures);
                }

                if (_failurePolicy == HotUpdateFailurePolicy.FailFast)
                    throw lastException ?? new InvalidOperationException("Hot update activation failed.");

                // 宽松策略：不抛异常，返回降级结果，让上层继续用基础版本启动。
                return new HotUpdateActivationResult(false, true, false, previousPackage, Array.Empty<string>(), HasLoadedHotAssemblies, loadedAssemblyCount: 0);
            }
            finally
            {
                // 必须释放，否则后续激活会永久阻塞。
                _gate.Release();
            }
        }

        /// <summary>把基础模块与热更模块合并成最终清单，并校验依赖图。</summary>
        private IReadOnlyList<ModuleDescriptor> ComposeModules(IReadOnlyList<ModuleDescriptor> hotModules)
            => ModuleGraph.Validate(_baseModules().Concat(hotModules));

        /// <summary>
        /// 读取旧激活包，失败时不抛异常而是返回 null。
        /// 用途是「准备回滚目标」——就算旧指针坏了，也不该让新的热更流程直接失败。
        /// </summary>
        private HotUpdateActivatedPackage? GetRecoverableActivePackage()
        {
            try
            {
                return GetActivePackage();
            }
            catch (Exception exception) when (_failurePolicy != HotUpdateFailurePolicy.FailFast && exception is not OperationCanceledException)
            {
                Debug.LogException(exception);
                return null;
            }
        }

        /// <summary>
        /// 回滚：恢复模块清单、重启内核、把激活指针指回旧版本。
        /// </summary>
        /// <returns>回滚过程中的失败；全部成功返回 null。</returns>
        /// <remarks>
        /// 三段回滚彼此独立 try/catch，保证「模块恢复失败」不会阻止「指针恢复」——
        /// 指针恢复更重要，它决定了下次启动用哪个版本。
        /// </remarks>
        private async Task<Exception?> RollbackAsync(
            IEventBus? events,
            HotUpdateManifest activatedManifest,
            HotUpdateActivatedPackage? previousPackage,
            IReadOnlyList<ModuleDescriptor> previousModules)
        {
            events?.Publish(new HotUpdateRollbackStarted(activatedManifest.Version, activatedManifest.BuildNumber));
            Exception? failure = null;

            try
            {
                // 先恢复模块清单，再用旧清单重启内核（不带新热更模块）。
                _registry.Replace(previousModules);

                // 回滚不响应取消：已经到这一步了，半途停下会留下不一致状态。
                await RestartKernelAsync(ComposeModules(previousModules), CancellationToken.None);
            }
            catch (Exception exception)
            {
                failure = exception;
                Debug.LogException(exception);
            }

            try
            {
                // 指针回退。这是保证「下次启动可用」的关键一步。
                _store.Rollback(_codePackageName, previousPackage);
            }
            catch (Exception exception)
            {
                // 两个失败要合并报告，不能只留后一个。
                failure = failure == null
                    ? exception
                    : new AggregateException("Hot update rollback failed.", failure, exception);
                Debug.LogException(exception);
            }

            events?.Publish(new HotUpdateRollbackCompleted(
                activatedManifest.Version,
                activatedManifest.BuildNumber,

                // 只要加载过任何热更程序集，就必须重启才能彻底回到旧状态。
                restartRequired: HasLoadedHotAssemblies));
            return failure;
        }

        /// <summary>重启内核以应用新的模块清单。</summary>
        private async Task RestartKernelAsync(IReadOnlyList<ModuleDescriptor> modules, CancellationToken cancellationToken)
        {
            // 先关闭（若在运行中）。关闭不响应取消：模块关闭必须走完，否则资源泄漏。
            if (_kernel.State is not (KernelState.Created or KernelState.Stopped))
                await _kernel.ShutdownAsync(CancellationToken.None);

            // 再用新清单启动。这一步失败会抛异常，由调用方按策略处理。
            await _kernel.BootstrapAsync(modules, cancellationToken);
        }

        /// <summary>取内核的事件总线。热更事件都通过它广播，因此订阅方在热更代码加载前就能挂上。</summary>
        private IEventBus CaptureEvents() => _kernel.Events;

        /// <summary>逐个尝试解析模块类型，收集解析失败的模块 Id。</summary>
        /// <returns>全部可解析时返回 true。</returns>
        private static bool TryValidateModuleTypes(IReadOnlyList<ModuleDescriptor> descriptors, out List<string> rejected)
        {
            rejected = new List<string>();
            foreach (var descriptor in descriptors)
            {
                try
                {
                    // 只做类型解析，不实例化——既验证了类型名与程序集名，又不产生副作用。
                    descriptor.ResolveType();
                }
                catch (Exception)
                {
                    // 任何解析异常都视为该模块不可用，具体原因不再细分：
                    // 反正结果都是「这个模块这次装不上」。
                    rejected.Add(descriptor.Id);
                }
            }
            return rejected.Count == 0;
        }

        /// <summary>根据异常推断出「哪些模块应当被剔除」。</summary>
        private List<string> GetRejectedModules(HotUpdateManifest manifest, Exception exception)
        {
            var rejected = new HashSet<string>(StringComparer.Ordinal);

            // 情形一：某个程序集加载失败 —— 该程序集及其所有下游程序集提供的模块都要剔除。
            var failedAssembly = (exception as HotUpdateAssemblyLoadException)?.AssemblyName;
            if (failedAssembly != null)
            {
                rejected.UnionWith(manifest.Assemblies
                    .Where(assembly => DependsOn(manifest, assembly.AssemblyName, failedAssembly))
                    .SelectMany(assembly => assembly.Modules.Select(module => module.Id)));
            }
            // 情形二：内核启动时某个模块初始化失败 —— 只剔除那一个模块。
            else if (_kernel.LastFailedModuleId is { } moduleId)
            {
                rejected.Add(moduleId);
            }
            return rejected.ToList();
        }

        /// <summary>判断 <paramref name="assemblyName"/> 是否（直接或间接）依赖 <paramref name="dependencyName"/>。</summary>
        private static bool DependsOn(HotUpdateManifest manifest, string assemblyName, string dependencyName)
        {
            var byName = manifest.Assemblies.ToDictionary(assembly => assembly.AssemblyName, StringComparer.OrdinalIgnoreCase);

            // visited 防止在（理论上不存在的）环上无限递归，同时也避免重复遍历。
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return Visit(assemblyName);

            // 局部函数：深度优先寻找目标依赖。
            bool Visit(string current)
            {
                if (!visited.Add(current))
                    return false;

                // 自己是目标依赖也算「依赖它」（保留自身提供的模块判定一致性）。
                if (string.Equals(current, dependencyName, StringComparison.OrdinalIgnoreCase))
                    return true;
                return byName[current].Dependencies.Any(Visit);
            }
        }

        /// <summary>剔除指定模块及其下游依赖，并重新校验依赖图。</summary>
        private static IReadOnlyList<ModuleDescriptor> FilterRejected(
            IReadOnlyList<ModuleDescriptor> descriptors,
            IReadOnlyList<string> rejectedModuleIds)
        {
            // 借用一个临时注册表实例来复用其 FilterDependents 的级联剔除逻辑。
            var registry = new HotUpdateModuleRegistry();
            var filtered = registry.FilterDependents(descriptors, rejectedModuleIds);

            // 剔除后必须重新校验：确保没有留下「依赖已被删掉」的孤儿模块。
            return ModuleGraph.ValidateHotUpdateDescriptors(filtered);
        }

        /// <summary>
        /// 是否已加载过热更程序集。同时看本实例标记与加载器的进程级状态：
        /// 后者能覆盖「另一个运行时实例加载过」的情况。
        /// </summary>
        private bool HasLoadedHotAssemblies => _hotAssembliesLoaded || HybridClrAssemblyLoader.HasLoadedAssemblies;
    }
}

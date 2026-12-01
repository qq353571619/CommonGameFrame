#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.UI
{
    /// <summary>
    /// 缓存键：唯一标识「哪一种可复用实例」。
    /// </summary>
    /// <remarks>
    /// 四个字段缺一不可，少任何一个都会导致「看起来同一种界面却拿到错误的实例」：
    /// <list type="bullet">
    /// <item><see cref="BackendId"/>：切换后端后旧实例不能复用，二者的宿主类型根本不兼容。</item>
    /// <item><see cref="Address"/>：资源地址决定外观与结构。</item>
    /// <item><see cref="ViewType"/>：同一份预制体可以绑到不同面板类上，业务逻辑不同就不能混用。</item>
    /// <item><see cref="LayerId"/>：实例归还时被挂进对应层，层级不同意味着排序与父节点不同，复用会打乱叠放顺序。</item>
    /// </list>
    /// 用 readonly struct 是因为它会被当作字典键高频创建与比较，避免每次查找都分配堆对象。
    /// </remarks>
    public readonly struct UIInstanceKey : IEquatable<UIInstanceKey>
    {
        /// <summary>创建一个缓存键。</summary>
        /// <param name="backendId">后端标识。</param>
        /// <param name="address">资源地址。</param>
        /// <param name="viewType">视图类型。</param>
        /// <param name="layerId">目标层级 Id。</param>
        public UIInstanceKey(string backendId, string address, Type viewType, string layerId)
        {
            BackendId = backendId;
            Address = address;
            ViewType = viewType;
            LayerId = layerId;
        }

        /// <summary>后端标识，来自 <see cref="IUIBackend.Id"/>。</summary>
        public string BackendId { get; }

        /// <summary>资源地址。</summary>
        public string Address { get; }

        /// <summary>视图类型。</summary>
        public Type ViewType { get; }

        /// <summary>目标层级 Id。</summary>
        public string LayerId { get; }

        /// <summary>
        /// 逐字段比较。用 <c>==</c> 而非 <c>Equals</c> 比较字符串，
        /// 是为了拿到「引用相等优先」的短路快路径 —— 缓存键里的地址通常都来自同一份字符串常量。
        /// </summary>
        /// <param name="other">另一个键。</param>
        /// <returns>四个字段全部相等时返回 true。</returns>
        public bool Equals(UIInstanceKey other)
            => BackendId == other.BackendId && Address == other.Address && ViewType == other.ViewType && LayerId == other.LayerId;

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is UIInstanceKey other && Equals(other);

        /// <summary>用 <see cref="HashCode"/> 组合四个字段，避免手写乘法哈希在字段分布不均时出现大量冲突。</summary>
        /// <returns>哈希值。</returns>
        public override int GetHashCode() => HashCode.Combine(BackendId, Address, ViewType, LayerId);
    }

    /// <summary>
    /// 缓存运行统计。用于诊断「缓存是否真的在起作用」以及「是否在频繁淘汰」。
    /// </summary>
    /// <remarks>
    /// 命中率长期偏低说明缓存策略或容量配置有问题（实例刚归还就被淘汰，等于没缓存）；
    /// 淘汰数持续上涨则说明全局上限偏小。所有字段都由缓存内部在持锁状态下写入。
    /// 不提供重置接口，因为统计值只在单个 UIService 生命周期内累计，重建服务即归零。
    /// </remarks>
    public sealed class UIInstanceCacheStats
    {
        /// <summary>命中次数：请求时从空闲池成功取到实例。</summary>
        public long Hits { get; internal set; }

        /// <summary>未命中次数：请求时池里没有可用实例，需要重新加载。</summary>
        public long Misses { get; internal set; }

        /// <summary>淘汰次数：因容量或过期而被销毁的空闲实例数量。</summary>
        public long Evictions { get; internal set; }

        /// <summary>当前空闲实例数量。</summary>
        public int IdleInstances { get; internal set; }
    }

    /// <summary>
    /// 空闲 UI 实例池。按 <see cref="UIInstanceKey"/> 分组，并额外维护一份全局列表用于容量与过期淘汰。
    /// </summary>
    /// <remarks>
    /// 为什么要维护两个索引（<see cref="_idle"/> 与 <see cref="_entries"/>）：
    /// 取用时只关心「某一类还有没有空闲实例」，用字典按 key 分组最快；
    /// 但淘汰要按「归还时间」全局排序，必须有一条全局时间序。让两个结构指向同一批
    /// <see cref="CacheEntry"/> 对象，避免数据重复，代价是所有增删都要同时维护两处 ——
    /// 这也是本类每个改动路径都显式同步两个结构的原因。
    ///
    /// 线程模型：所有公开方法内部加 <see cref="_sync"/> 锁，因此可以被任意线程调用；
    /// 但内部的 <see cref="IUIBackend"/> 与 <see cref="UIView"/> 操作实际仍要求主线程。
    /// 换句话说：锁只保护数据结构一致性，不改变「UI 操作必须在主线程」的前提。
    /// </remarks>
    internal sealed class UIInstanceCache
    {
        /// <summary>后端，用于提供对象池根节点与后端标识。</summary>
        private readonly IUIBackend _backend;

        /// <summary>容量与过期配置。</summary>
        private readonly UIServiceOptions _options;

        /// <summary>键 → 该键下的空闲实例栈。用 List 尾部当栈顶，后进先出。</summary>
        private readonly Dictionary<UIInstanceKey, List<CacheEntry>> _idle = new();

        /// <summary>全局空闲实例列表，按归还时间先后排列（索引 0 最早）。容量与过期淘汰都从这里取。</summary>
        private readonly List<CacheEntry> _entries = new();

        /// <summary>保护两个索引与统计值的锁。</summary>
        private readonly object _sync = new();

        /// <summary>是否已释放。释放后拒绝租用与归还。</summary>
        private bool _disposed;

        /// <summary>创建缓存。</summary>
        /// <param name="backend">后端实例。</param>
        /// <param name="options">容量与过期配置。</param>
        public UIInstanceCache(IUIBackend backend, UIServiceOptions options)
        {
            _backend = backend;
            _options = options;
        }

        /// <summary>运行统计。</summary>
        public UIInstanceCacheStats Stats { get; } = new();

        /// <summary>
        /// 用后端标识补全缓存键。集中在这里生成，保证所有调用点算出的键完全一致。
        /// </summary>
        /// <param name="address">资源地址。</param>
        /// <param name="viewType">视图类型。</param>
        /// <param name="layerId">目标层级 Id。</param>
        /// <returns>完整的缓存键。</returns>
        public UIInstanceKey CreateKey(string address, Type viewType, string layerId)
            => new(_backend.Id, address, viewType, layerId);

        /// <summary>
        /// 尝试从池中取出一个可用实例。
        /// </summary>
        /// <param name="key">目标缓存键。</param>
        /// <param name="lease">取到的租约；失败时为 null。</param>
        /// <param name="view">取到的视图；失败时为 null。</param>
        /// <returns>取到返回 true。</returns>
        /// <remarks>
        /// 取用前先做过期清理：若不清理，一条早已超时的实例可能被租出去，表现为「打开界面时先闪一帧旧内容」。
        /// 取用遵循「后进先出」，取最近归还的那个 —— 它最可能还留在显存/对象池的热区里，
        /// 而且它承载的状态最接近上一次使用，PoolInstance 策略下重新初始化也最快。
        /// </remarks>
        public bool TryRent(UIInstanceKey key, out IUIViewLease lease, out UIView view)
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                var errors = new List<Exception>();

                // 顺手做过期清理，顺便把 IdleInstances 刷新成真实值。
                TrimExpired(errors);
                Stats.IdleInstances = _entries.Count;
                if (errors.Count > 0)
                    ThrowErrors(errors, "Expired UI instances failed to release.");

                if (!_idle.TryGetValue(key, out var entries) || entries.Count == 0)
                {
                    Stats.Misses++;
                    lease = null!;
                    view = null!;
                    return false;
                }

                // 从栈顶取：最近归还的实例。
                var entry = entries[^1];
                entries.RemoveAt(entries.Count - 1);

                // 该键下已经没有空闲实例就把整个键删掉，避免字典里堆积大量空 List。
                if (entries.Count == 0)
                    _idle.Remove(key);
                _entries.Remove(entry);
                Stats.IdleInstances = _entries.Count;
                Stats.Hits++;
                lease = entry.Lease;
                view = entry.View;
                return true;
            }
        }

        /// <summary>
        /// 归还一个实例：要么销毁，要么转入空闲池。
        /// </summary>
        /// <param name="key">缓存键。</param>
        /// <param name="policy">该实例的缓存策略。</param>
        /// <param name="lease">实例租约。</param>
        /// <param name="view">实例视图。</param>
        /// <exception cref="AggregateException">实例本身缓存成功，但清理其他空闲实例时出错。</exception>
        /// <remarks>
        /// 归还流程的顺序不能乱：先关激活态、再按策略回收、最后改父节点。
        /// 反过来的话，视图会在「已经挂到池根节点」的状态下收到 OnDisable，
        /// 而 OnDisable 里若有依赖自身层级位置的逻辑就会读到错误的值。
        /// </remarks>
        public void Return(UIInstanceKey key, UICachePolicy policy, IUIViewLease lease, UIView view)
        {
            lock (_sync)
            {
                ThrowIfDisposed();

                // 这两类实例没有缓存价值：策略要求销毁，或者视图已经被销毁（比如面板自己在关闭时清了自己），
                // 继续缓存只会得到一个空壳。
                if (policy == UICachePolicy.DestroyOnClose || view.IsDestroyed)
                {
                    Destroy(lease, view);
                    return;
                }

                try
                {
                    view.Deactivate();

                    // 只有 PoolInstance 才清空视图状态；CacheInstance 的语义就是「保留现场」。
                    if (policy == UICachePolicy.PoolInstance)
                        view.Recycle();

                    // 挂到池根节点：既让它在层级上脱离原位置（不会残留在界面层里被误渲染），
                    // 又保证它仍在被某个节点持有，不会被 Unity 当作无主对象回收。
                    lease.Host.SetParent(_backend.PoolRoot);

                    // 归还时统一恢复可见：出池后框架只重设层级与交互，不再重复设置可见性。
                    // 若归还时留着隐藏状态，池中实例被复用时可能出现一帧空白。
                    lease.Host.SetVisible(true);
                }
                catch (Exception exception)
                {
                    // 缓存失败就地销毁：宁可多一次加载，也不能把一个状态异常的对象塞进池子污染后续使用者。
                    var cleanupErrors = new List<Exception> { exception };
                    try
                    {
                        Destroy(lease, view);
                    }
                    catch (Exception cleanupException)
                    {
                        cleanupErrors.Add(cleanupException);
                    }

                    ThrowErrors(cleanupErrors, "The UI instance could not be cached and was destroyed.");
                    return;
                }

                if (!_idle.TryGetValue(key, out var entries))
                {
                    entries = new List<CacheEntry>();
                    _idle.Add(key, entries);
                }

                var errors = new List<Exception>();

                // 单键容量：CacheInstance 只允许 1 个（它的价值就在于「唯一的那一份现场」，多份没有意义，
                // 复用哪一份还会变成随机行为）；PoolInstance 才按配置容量堆积。
                var capacity = policy == UICachePolicy.CacheInstance ? 1 : Math.Max(1, _options.CapacityPerKey);
                while (entries.Count >= capacity)
                {
                    // 淘汰同一键下最老的那个（List 头部），保留最新归还的实例 —— 它最可能被立刻再次用到。
                    var evicted = entries[0];
                    entries.RemoveAt(0);
                    _entries.Remove(evicted);
                    CollectEvictionError(evicted, errors);
                }

                var entry = new CacheEntry(key, lease, view, DateTime.UtcNow);
                entries.Add(entry);
                _entries.Add(entry);

                // 先按时间淘汰，再按总量淘汰：过期是「确定不该留」的，容量是「不得已」的，
                // 优先释放确无价值的那部分，能少误伤刚归还的实例。
                TrimExpired(errors);
                EnforceGlobalCapacity(errors);
                Stats.IdleInstances = _entries.Count;
                if (errors.Count > 0)
                    throw new AggregateException("The UI instance was cached, but other idle instances failed to release.", errors);
            }
        }

        /// <summary>
        /// 清空缓存并销毁全部空闲实例。已租出的实例不受影响。
        /// </summary>
        /// <exception cref="AggregateException">部分实例释放失败。</exception>
        /// <remarks>
        /// 用于「切换大场景 / 内存告警」这类需要立刻归还内存的时机。
        /// 先整体摘空两个索引再逐个销毁，避免销毁过程中回调又触发了缓存操作而看到半清的中间状态。
        /// </remarks>
        public void Clear()
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                var entries = _entries.ToArray();
                _entries.Clear();
                _idle.Clear();
                var errors = new List<Exception>();
                foreach (var entry in entries)
                {
                    try
                    {
                        Destroy(entry.Lease, entry.View);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }

                Stats.IdleInstances = 0;
                Stats.Evictions += entries.Length;
                if (errors.Count > 0)
                    throw new AggregateException("One or more cached UI instances failed to release.", errors);
            }
        }

        /// <summary>
        /// 释放缓存。幂等，重复调用无副作用。
        /// </summary>
        /// <exception cref="AggregateException">部分实例释放失败。</exception>
        /// <remarks>
        /// 与 <see cref="Clear"/> 的区别是这里会置 <see cref="_disposed"/>，此后缓存彻底不可用。
        /// 释放后仍尝试销毁全部空闲实例 —— 即使已经进入销毁流程，也不能把资源留给 GC 去收（Unity 对象它收不了）。
        /// </remarks>
        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                var entries = _entries.ToArray();
                _entries.Clear();
                _idle.Clear();
                Stats.IdleInstances = 0;
                var errors = new List<Exception>();
                foreach (var entry in entries)
                {
                    try
                    {
                        Destroy(entry.Lease, entry.View);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }

                if (errors.Count > 0)
                    throw new AggregateException("One or more cached UI instances failed to dispose.", errors);
            }
        }

        /// <summary>
        /// 淘汰超出空闲时长的实例。
        /// </summary>
        /// <param name="errors">异常收集器。</param>
        /// <remarks>
        /// 倒序遍历 <see cref="_entries"/>：<see cref="_entries"/> 按归还时间升序，越靠后越新，
        /// 倒序扫描可以在第一次遇到「未过期」时直接跳过而不是逐一判断，同时也让 RemoveAt 不会影响未访问的索引。
        /// 过期配置为 null 或非正数时直接跳过 —— 那是「不按时间淘汰」的显式配置。
        /// </remarks>
        private void TrimExpired(List<Exception> errors)
        {
            var expiration = _options.IdleExpiration;
            if (expiration is null || expiration.Value <= TimeSpan.Zero)
                return;

            var now = DateTime.UtcNow;
            for (var index = _entries.Count - 1; index >= 0; index--)
            {
                if (now - _entries[index].ReturnedAt < expiration.Value)
                    continue;

                var entry = _entries[index];
                _entries.RemoveAt(index);

                // 两个索引必须同步删；该键下空了就连键一起删。
                if (_idle.TryGetValue(entry.Key, out var entries))
                {
                    entries.Remove(entry);
                    if (entries.Count == 0)
                        _idle.Remove(entry.Key);
                }
                CollectEvictionError(entry, errors);
            }
        }

        /// <summary>
        /// 把空闲实例总量压到全局上限以内。
        /// </summary>
        /// <param name="errors">异常收集器。</param>
        /// <remarks>
        /// 从 <see cref="_entries"/> 头部淘汰，即「最久没有归还动作」的实例，等价于 LRU 的近似实现。
        /// 不复用 <see cref="TrimExpired"/> 的倒序遍历，是因为这里的目标相反：要优先扔掉最老的。
        /// 用 while 而不是 if：一次归还可能触发链式淘汰，必须一直压到上限以内。
        /// </remarks>
        private void EnforceGlobalCapacity(List<Exception> errors)
        {
            while (_entries.Count > Math.Max(1, _options.MaxIdleInstances))
            {
                var entry = _entries[0];
                _entries.RemoveAt(0);
                if (_idle.TryGetValue(entry.Key, out var entries))
                {
                    entries.Remove(entry);
                    if (entries.Count == 0)
                        _idle.Remove(entry.Key);
                }
                CollectEvictionError(entry, errors);
            }
        }

        /// <summary>记录一次淘汰并执行销毁；销毁失败只记账不中断，避免一个坏实例卡住整个淘汰流程。</summary>
        /// <param name="entry">被淘汰的条目。</param>
        /// <param name="errors">异常收集器。</param>
        private void CollectEvictionError(CacheEntry entry, List<Exception> errors)
        {
            Stats.Evictions++;
            try
            {
                Destroy(entry.Lease, entry.View);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        /// <summary>
        /// 销毁一个缓存实例：先销毁视图，再释放租约。
        /// </summary>
        /// <param name="lease">实例租约。</param>
        /// <param name="view">实例视图。</param>
        /// <exception cref="AggregateException">视图或租约释放失败。</exception>
        /// <remarks>
        /// 顺序必须是「视图先、租约后」：<see cref="UIView.OnDestroy"/> 里可能还要访问宿主
        /// （例如把某个子控件挂回原处），而租约一释放宿主就跟着失效了。
        /// 两步都不做短路处理，即使视图销毁失败也要释放租约，否则宿主资源会彻底泄漏。
        /// </remarks>
        private static void Destroy(IUIViewLease lease, UIView view)
        {
            var errors = new List<Exception>();
            try
            {
                view.DestroyView();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            try
            {
                lease.Dispose();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            ThrowErrors(errors, "The UI instance failed to release.");
        }

        /// <summary>释放后拒绝操作。</summary>
        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(UIInstanceCache));
        }

        /// <summary>把收集到的异常统一抛出：单个原样抛，多个聚合。</summary>
        /// <param name="errors">异常列表。</param>
        /// <param name="message">聚合时使用的说明。</param>
        private static void ThrowErrors(List<Exception> errors, string message)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException(message, errors);
        }

        /// <summary>一条缓存记录：实例本身 + 归还时间。</summary>
        /// <remarks>
        /// 归还时间在这里记录而不是在 <see cref="Return"/> 里散着传，是为了让「创建记录」与「打时间戳」是同一个动作 ——
        /// 少一处能写错的环节，过期判断就少一类偏差。
        /// </remarks>
        private sealed class CacheEntry
        {
            /// <summary>创建一条缓存记录。</summary>
            /// <param name="key">缓存键。</param>
            /// <param name="lease">实例租约。</param>
            /// <param name="view">实例视图。</param>
            /// <param name="returnedAt">归还时刻（UTC）。</param>
            public CacheEntry(UIInstanceKey key, IUIViewLease lease, UIView view, DateTime returnedAt)
            {
                Key = key;
                Lease = lease;
                View = view;
                ReturnedAt = returnedAt;
            }

            /// <summary>缓存键。</summary>
            public UIInstanceKey Key { get; }

            /// <summary>实例租约，缓存期间持有实例的所有权。</summary>
            public IUIViewLease Lease { get; }

            /// <summary>实例视图，缓存期间保持存活。</summary>
            public UIView View { get; }

            /// <summary>归还时刻，用于计算空闲时长。</summary>
            public DateTime ReturnedAt { get; }
        }
    }
}

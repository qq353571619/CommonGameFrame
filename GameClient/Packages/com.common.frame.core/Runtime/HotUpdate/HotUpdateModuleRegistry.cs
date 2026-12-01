#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace Frame.Core
{
    /// <summary>
    /// 热更模块注册表。存放「来自热更程序集」的模块声明，
    /// 与模块目录里的基础模块分开管理，热更失败时可以整体清空而不影响基础模块。
    /// </summary>
    public sealed class HotUpdateModuleRegistry
    {
        /// <summary>保护模块列表的锁。热更激活与内核读取可能并发。</summary>
        private readonly object _gate = new();

        /// <summary>当前热更模块（不可变数组，整体替换）。</summary>
        private IReadOnlyList<ModuleDescriptor> _modules = Array.Empty<ModuleDescriptor>();

        /// <summary>当前热更模块的快照。返回拷贝，防止调用方遍历时被并发替换影响。</summary>
        public IReadOnlyList<ModuleDescriptor> Modules
        {
            get
            {
                lock (_gate)
                    return _modules.ToArray();
            }
        }

        /// <summary>整体替换热更模块集合。写入前先做依赖校验。</summary>
        public void Replace(IEnumerable<ModuleDescriptor> modules)
        {
            // 先落地成数组：校验与写入用的是同一份数据，避免两次遍历之间集合被改动。
            var snapshot = modules.ToArray();

            // 热更场景允许依赖基础包里的模块（不在本集合内），因此用宽松校验。
            // 校验失败会抛异常，此时旧模块保持不变 —— 保证替换是原子的。
            ModuleGraph.ValidateHotUpdateDescriptors(snapshot);
            lock (_gate)
                _modules = snapshot;
        }

        /// <summary>清空热更模块。热更回滚或卸载时调用。</summary>
        public void Clear() => Replace(Array.Empty<ModuleDescriptor>());

        /// <summary>
        /// 剔除被拒绝的模块，并级联剔除所有（直接或间接）依赖它们的模块。
        /// </summary>
        /// <param name="descriptors">候选模块集合。</param>
        /// <param name="rejectedModuleIds">要剔除的模块 Id。</param>
        /// <returns>剔除后仍然合法的模块列表。</returns>
        /// <remarks>
        /// 为什么必须级联：若 A 依赖 B，只删 B 会让 A 变成「依赖缺失」，
        /// 内核启动时的依赖校验会直接失败。所以剔除必须是传递闭包。
        /// </remarks>
        public IReadOnlyList<ModuleDescriptor> FilterDependents(
            IReadOnlyList<ModuleDescriptor> descriptors,
            IEnumerable<string> rejectedModuleIds)
        {
            if (descriptors == null)
                throw new ArgumentNullException(nameof(descriptors));

            // 用 HashSet 去重，避免同一个 Id 被处理多次。
            var rejected = new HashSet<string>(rejectedModuleIds ?? Array.Empty<string>(), StringComparer.Ordinal);

            // 建立 Id 索引，便于判断依赖是否存在于本次集合内。
            var byId = descriptors.ToDictionary(descriptor => descriptor.Id, StringComparer.Ordinal);

            // 广度优先扩散：从直接拒绝的模块出发，反复扫描，把依赖它们的一并加入拒绝集。
            // 这样天然支持多级依赖链（A→B→C，删 C 时 B、A 依次被剔除）。
            var queue = new Queue<string>(rejected.Where(byId.ContainsKey));
            while (queue.Count > 0)
            {
                var rejectedId = queue.Dequeue();
                foreach (var descriptor in byId.Values)
                {
                    // 已在拒绝集内，无需重复处理。
                    if (rejected.Contains(descriptor.Id))
                        continue;

                    // 该模块依赖了刚被拒绝的模块，它也必须一起剔除。
                    if ((descriptor.Dependencies ?? Array.Empty<string>()).Contains(rejectedId, StringComparer.Ordinal))
                    {
                        rejected.Add(descriptor.Id);
                        queue.Enqueue(descriptor.Id);
                    }
                }
            }

            // 保留未被拒绝的模块，维持原有顺序。
            return descriptors.Where(descriptor => !rejected.Contains(descriptor.Id)).ToArray();
        }
    }
}

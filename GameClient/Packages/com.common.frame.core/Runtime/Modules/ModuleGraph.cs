#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace Frame.Core
{
    /// <summary>
    /// 模块依赖图。核心职责：把一份无序的模块清单，变成一份满足依赖关系、且结果稳定的初始化序列。
    /// 使用 Kahn 拓扑排序，同层按 <see cref="ModuleDescriptor.InitializeOrder"/> + Id 字典序排序，
    /// 保证同样的清单每次启动都得到完全相同的顺序。
    /// </summary>
    public static class ModuleGraph
    {
        /// <summary>校验依赖图并实例化所有模块，返回按初始化顺序排好的实例列表。</summary>
        /// <param name="descriptors">模块描述集合。</param>
        /// <returns>已实例化、已排序的模块数组。</returns>
        public static IReadOnlyList<IModule> Resolve(IEnumerable<ModuleDescriptor> descriptors)
        {
            // 先校验并排序，排序失败会在这里抛异常，避免实例化到一半才发现图有问题。
            var ordered = OrderDescriptors(descriptors, allowExternalDependencies: false);

            // nonPublic: true —— 允许模块类使用私有构造函数，防止外部误 new 出脱离内核管理的实例。
            return ordered
                .Select(descriptor => (IModule)Activator.CreateInstance(descriptor.ResolveType(), nonPublic: true))
                .ToArray();
        }

        /// <summary>只校验依赖图（重复 Id、缺失依赖、环）并返回排序结果，不实例化。</summary>
        /// <returns>按初始化顺序排好的描述列表。</returns>
        public static IReadOnlyList<ModuleDescriptor> Validate(IEnumerable<ModuleDescriptor> descriptors)
            => OrderDescriptors(descriptors, allowExternalDependencies: false);

        /// <summary>
        /// 校验热更模块描述。与主流程的唯一区别是允许依赖「未随包提供、由运行时补上」的模块，
        /// 因此缺失依赖不会报错，而是在建图时直接跳过。
        /// </summary>
        internal static IReadOnlyList<ModuleDescriptor> ValidateHotUpdateDescriptors(IEnumerable<ModuleDescriptor> descriptors)
            => OrderDescriptors(descriptors, allowExternalDependencies: true);

        /// <summary>拓扑排序主流程。</summary>
        /// <param name="descriptors">模块描述集合。</param>
        /// <param name="allowExternalDependencies">是否允许依赖不在集合内的模块。</param>
        private static IReadOnlyList<ModuleDescriptor> OrderDescriptors(
            IEnumerable<ModuleDescriptor> descriptors,
            bool allowExternalDependencies)
        {
            // 采样点：模块图解析通常发生在启动早期，单独计时便于定位启动耗时。
            using var marker = PerformanceMarkers.ModuleResolve.Auto();

            // 第一步：按 Id 建索引，同时拦截空 Id 与重复 Id。
            var byId = new Dictionary<string, ModuleDescriptor>(StringComparer.Ordinal);
            foreach (var descriptor in descriptors)
            {
                if (descriptor == null || string.IsNullOrWhiteSpace(descriptor.Id))
                    throw new InvalidOperationException("Every module requires a non-empty Id.");

                // TryAdd 返回 false 说明 Id 已被占用，重名会导致依赖指向歧义，直接失败。
                if (!byId.TryAdd(descriptor.Id, descriptor))
                    throw new InvalidOperationException($"Duplicate module Id '{descriptor.Id}'.");
            }

            // 第二步：建立入度表与反向边表。
            // indegree[x] = x 还有几个未满足的依赖
            // dependents[y] = 依赖 y 的那些模块，用于 y 出队后递减它们的入度
            var indegree = new Dictionary<string, int>(StringComparer.Ordinal);
            var dependents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var descriptor in byId.Values)
            {
                indegree.Add(descriptor.Id, 0);
                dependents.Add(descriptor.Id, new List<string>());
            }

            // 遍历每个模块声明的依赖，填充上面两张表。
            foreach (var descriptor in byId.Values)
            {
                foreach (var dependency in descriptor.Dependencies ?? Array.Empty<string>())
                {
                    // 非热更场景下依赖必须存在；热更场景允许指向运行时才补进来的模块。
                    if (!allowExternalDependencies && !byId.TryGetValue(dependency, out _))
                        throw new InvalidOperationException($"Module '{descriptor.Id}' depends on missing module '{dependency}'.");

                    // 外部依赖图里不参与建图，跳过即可，不递增入度（否则永远无法满足）。
                    if (!byId.ContainsKey(dependency))
                        continue;
                    indegree[descriptor.Id]++;
                    dependents[dependency].Add(descriptor.Id);
                }
            }

            // 第三步：Kahn 算法。每轮取一批入度为 0 的节点，排序后依次出队，形成稳定的同层顺序。
            var ordered = new List<ModuleDescriptor>();
            var ready = byId.Values.Where(value => indegree[value.Id] == 0).ToList();
            while (ready.Count > 0)
            {
                // 同层排序：先比权重，权重相同再比 Id，确保结果与字典遍历顺序无关。
                ready.Sort(static (left, right) =>
                {
                    var order = left.InitializeOrder.CompareTo(right.InitializeOrder);
                    return order != 0 ? order : StringComparer.Ordinal.Compare(left.Id, right.Id);
                });

                // 本轮出队会让一批新节点入度归零，收集到 next 里作为下一轮候选，
                // 而不是边出队边加入 ready，避免破坏本轮的排序快照。
                var next = new List<ModuleDescriptor>();
                foreach (var descriptor in ready)
                {
                    ordered.Add(descriptor);
                    foreach (var dependentId in dependents[descriptor.Id])
                    {
                        // 递减依赖方入度，尚未归零说明它还有别的依赖没出队。
                        if (--indegree[dependentId] != 0)
                            continue;
                        next.Add(byId[dependentId]);
                    }
                }
                ready = next;
            }

            // 出队数量少于总数，说明剩下的节点互相等待，即存在环。
            if (ordered.Count != byId.Count)
                throw new InvalidOperationException($"Module dependency cycle: {FindCycle(byId)}");

            return ordered;
        }

        /// <summary>
        /// 在确实存在环时，找出具体的一条环路径用于报错。
        /// 采用 DFS 三色标记：Visiting 表示在当前递归栈上，再次遇到即为环。
        /// </summary>
        /// <returns>形如 "A -> B -> A" 的环描述。</returns>
        private static string FindCycle(IReadOnlyDictionary<string, ModuleDescriptor> descriptors)
        {
            // 每个节点只有两种持久状态（Visiting 只在本轮递归栈内有效，出栈后即变成 Visited）。
            var states = new Dictionary<string, VisitState>(StringComparer.Ordinal);

            // 当前递归路径，用于回溯出完整环路。
            var path = new Stack<string>();

            // 局部函数：返回 null 表示该子树无环，返回字符串表示找到的环。
            string? Visit(ModuleDescriptor descriptor)
            {
                if (states.TryGetValue(descriptor.Id, out var state))
                {
                    // 已完成遍历的节点无需重复访问。
                    if (state == VisitState.Visited)
                        return null;

                    // 仍在栈上 —— 撞回自己，把栈内容拼成 A -> B -> ... -> A。
                    return string.Join(" -> ", path.Reverse().Append(descriptor.Id));
                }

                // 标记为「访问中」并入栈，再递归依赖。
                states[descriptor.Id] = VisitState.Visiting;
                path.Push(descriptor.Id);
                foreach (var dependency in descriptor.Dependencies ?? Array.Empty<string>())
                {
                    var cycle = Visit(descriptors[dependency]);
                    if (cycle != null)
                        return cycle;
                }

                // 子树无环，出栈并标记完成。
                path.Pop();
                states[descriptor.Id] = VisitState.Visited;
                return null;
            }

            // 按确定的顺序遍历起点，保证报错内容可复现。
            foreach (var descriptor in descriptors.Values.OrderBy(value => value.InitializeOrder).ThenBy(value => value.Id, StringComparer.Ordinal))
            {
                var cycle = Visit(descriptor);
                if (cycle != null)
                    return cycle;
            }
            return "unknown";
        }

        /// <summary>DFS 节点访问状态。</summary>
        private enum VisitState
        {
            /// <summary>在当前递归栈上，再次遇到即构成环。</summary>
            Visiting,

            /// <summary>已完整遍历，无环。</summary>
            Visited
        }
    }
}

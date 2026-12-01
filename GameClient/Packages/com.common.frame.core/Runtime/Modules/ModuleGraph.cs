#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace Frame.Core
{
    public static class ModuleGraph
    {
        public static IReadOnlyList<IModule> Resolve(IEnumerable<ModuleDescriptor> descriptors)
        {
            var ordered = OrderDescriptors(descriptors, allowExternalDependencies: false);
            return ordered
                .Select(descriptor => (IModule)Activator.CreateInstance(descriptor.ResolveType(), nonPublic: true))
                .ToArray();
        }

        public static IReadOnlyList<ModuleDescriptor> Validate(IEnumerable<ModuleDescriptor> descriptors)
            => OrderDescriptors(descriptors, allowExternalDependencies: false);

        internal static IReadOnlyList<ModuleDescriptor> ValidateHotUpdateDescriptors(IEnumerable<ModuleDescriptor> descriptors)
            => OrderDescriptors(descriptors, allowExternalDependencies: true);

        private static IReadOnlyList<ModuleDescriptor> OrderDescriptors(
            IEnumerable<ModuleDescriptor> descriptors,
            bool allowExternalDependencies)
        {
            using var marker = PerformanceMarkers.ModuleResolve.Auto();
            var byId = new Dictionary<string, ModuleDescriptor>(StringComparer.Ordinal);
            foreach (var descriptor in descriptors)
            {
                if (descriptor == null || string.IsNullOrWhiteSpace(descriptor.Id))
                    throw new InvalidOperationException("Every module requires a non-empty Id.");
                if (!byId.TryAdd(descriptor.Id, descriptor))
                    throw new InvalidOperationException($"Duplicate module Id '{descriptor.Id}'.");
            }

            var indegree = new Dictionary<string, int>(StringComparer.Ordinal);
            var dependents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var descriptor in byId.Values)
            {
                indegree.Add(descriptor.Id, 0);
                dependents.Add(descriptor.Id, new List<string>());
            }

            foreach (var descriptor in byId.Values)
            {
                foreach (var dependency in descriptor.Dependencies ?? Array.Empty<string>())
                {
                    if (!allowExternalDependencies && !byId.TryGetValue(dependency, out _))
                        throw new InvalidOperationException($"Module '{descriptor.Id}' depends on missing module '{dependency}'.");
                    if (!byId.ContainsKey(dependency))
                        continue;
                    indegree[descriptor.Id]++;
                    dependents[dependency].Add(descriptor.Id);
                }
            }

            var ordered = new List<ModuleDescriptor>();
            var ready = byId.Values.Where(value => indegree[value.Id] == 0).ToList();
            while (ready.Count > 0)
            {
                ready.Sort(static (left, right) =>
                {
                    var order = left.InitializeOrder.CompareTo(right.InitializeOrder);
                    return order != 0 ? order : StringComparer.Ordinal.Compare(left.Id, right.Id);
                });

                var next = new List<ModuleDescriptor>();
                foreach (var descriptor in ready)
                {
                    ordered.Add(descriptor);
                    foreach (var dependentId in dependents[descriptor.Id])
                    {
                        if (--indegree[dependentId] != 0)
                            continue;
                        next.Add(byId[dependentId]);
                    }
                }
                ready = next;
            }

            if (ordered.Count != byId.Count)
                throw new InvalidOperationException($"Module dependency cycle: {FindCycle(byId)}");

            return ordered;
        }

        private static string FindCycle(IReadOnlyDictionary<string, ModuleDescriptor> descriptors)
        {
            var states = new Dictionary<string, VisitState>(StringComparer.Ordinal);
            var path = new Stack<string>();

            string? Visit(ModuleDescriptor descriptor)
            {
                if (states.TryGetValue(descriptor.Id, out var state))
                {
                    if (state == VisitState.Visited)
                        return null;
                    return string.Join(" -> ", path.Reverse().Append(descriptor.Id));
                }

                states[descriptor.Id] = VisitState.Visiting;
                path.Push(descriptor.Id);
                foreach (var dependency in descriptor.Dependencies ?? Array.Empty<string>())
                {
                    var cycle = Visit(descriptors[dependency]);
                    if (cycle != null)
                        return cycle;
                }
                path.Pop();
                states[descriptor.Id] = VisitState.Visited;
                return null;
            }

            foreach (var descriptor in descriptors.Values.OrderBy(value => value.InitializeOrder).ThenBy(value => value.Id, StringComparer.Ordinal))
            {
                var cycle = Visit(descriptor);
                if (cycle != null)
                    return cycle;
            }
            return "unknown";
        }

        private enum VisitState
        {
            Visiting,
            Visited
        }
    }
}

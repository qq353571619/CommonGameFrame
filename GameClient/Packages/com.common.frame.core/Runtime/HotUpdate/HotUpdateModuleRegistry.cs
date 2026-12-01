#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace Frame.Core
{
    public sealed class HotUpdateModuleRegistry
    {
        private readonly object _gate = new();
        private IReadOnlyList<ModuleDescriptor> _modules = Array.Empty<ModuleDescriptor>();

        public IReadOnlyList<ModuleDescriptor> Modules
        {
            get
            {
                lock (_gate)
                    return _modules.ToArray();
            }
        }

        public void Replace(IEnumerable<ModuleDescriptor> modules)
        {
            var snapshot = modules.ToArray();
            ModuleGraph.ValidateHotUpdateDescriptors(snapshot);
            lock (_gate)
                _modules = snapshot;
        }

        public void Clear() => Replace(Array.Empty<ModuleDescriptor>());

        public IReadOnlyList<ModuleDescriptor> FilterDependents(
            IReadOnlyList<ModuleDescriptor> descriptors,
            IEnumerable<string> rejectedModuleIds)
        {
            if (descriptors == null)
                throw new ArgumentNullException(nameof(descriptors));
            var rejected = new HashSet<string>(rejectedModuleIds ?? Array.Empty<string>(), StringComparer.Ordinal);
            var byId = descriptors.ToDictionary(descriptor => descriptor.Id, StringComparer.Ordinal);
            var queue = new Queue<string>(rejected.Where(byId.ContainsKey));
            while (queue.Count > 0)
            {
                var rejectedId = queue.Dequeue();
                foreach (var descriptor in byId.Values)
                {
                    if (rejected.Contains(descriptor.Id))
                        continue;
                    if ((descriptor.Dependencies ?? Array.Empty<string>()).Contains(rejectedId, StringComparer.Ordinal))
                    {
                        rejected.Add(descriptor.Id);
                        queue.Enqueue(descriptor.Id);
                    }
                }
            }
            return descriptors.Where(descriptor => !rejected.Contains(descriptor.Id)).ToArray();
        }
    }
}

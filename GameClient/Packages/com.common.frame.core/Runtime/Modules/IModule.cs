#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Core
{
    public interface IModule
    {
        string Id { get; }
        IReadOnlyList<string> Dependencies { get; }
        int InitializeOrder { get; }
        void ConfigureServices(IServiceRegistry services);
        Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken);
        Task ShutdownAsync(CancellationToken cancellationToken);
    }

    public abstract class ModuleBase : IModule
    {
        public abstract string Id { get; }
        public virtual IReadOnlyList<string> Dependencies => Array.Empty<string>();
        public virtual int InitializeOrder => 0;
        public abstract void ConfigureServices(IServiceRegistry services);

        public virtual Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public virtual Task ShutdownAsync(CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}

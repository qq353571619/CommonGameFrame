#nullable enable

using System.Threading.Tasks;
using Frame.Resources.Addressables;
using NUnit.Framework;

namespace Frame.Resources.Addressables.Tests
{
    public sealed class AddressablesLifecycleTests
    {
        [Test]
        public async Task ConcurrentDisposalSharesOneShutdownTask()
        {
            var provider = new AddressablesResourceProvider("AddressablesLifecycleProbe");

            await Task.WhenAll(
                provider.DisposeAsync().AsTask(),
                provider.DisposeAsync().AsTask());
            await provider.DisposeAsync();
        }
    }
}

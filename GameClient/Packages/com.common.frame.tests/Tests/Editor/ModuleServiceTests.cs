#nullable enable

using System;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Gameplay;
using Frame.Input;
using Frame.Net;
using Frame.Resources;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.InputSystem;
using Object = UnityEngine.Object;

namespace Frame.Tests
{
    public sealed class ModuleServiceTests
    {
        [Test]
        public void GameFlowPauseDoesNotRecurseAndResumeRestoresState()
        {
            using var events = new EventBus();
            var flow = new GameFlowService(events);
            CommonKernel.Instance.Clock.SetPaused(false);
            try
            {
                flow.Enter(GameFlowState.Gameplay);
                flow.Pause();

                Assert.AreEqual(GameFlowState.Paused, flow.State);
                Assert.IsTrue(CommonKernel.Instance.Clock.IsPaused);

                flow.Resume();
                Assert.AreEqual(GameFlowState.Gameplay, flow.State);
                Assert.IsFalse(CommonKernel.Instance.Clock.IsPaused);
            }
            finally
            {
                CommonKernel.Instance.Clock.SetPaused(false);
            }
        }

        [Test]
        public void EnterAndStartSessionResumeAPausedClock()
        {
            using var events = new EventBus();
            var flow = new GameFlowService(events);
            CommonKernel.Instance.Clock.SetPaused(false);
            try
            {
                flow.Enter(GameFlowState.Gameplay);
                flow.Pause();
                flow.Enter(GameFlowState.Gameplay);

                Assert.AreEqual(GameFlowState.Gameplay, flow.State);
                Assert.IsFalse(CommonKernel.Instance.Clock.IsPaused);

                flow.Pause();
                flow.StartSession(GameMode.SinglePlayer, "player", "session");

                Assert.AreEqual(GameFlowState.Gameplay, flow.State);
                Assert.IsFalse(CommonKernel.Instance.Clock.IsPaused);
            }
            finally
            {
                CommonKernel.Instance.Clock.SetPaused(false);
            }
        }

        [Test]
        public async Task NetworkSessionRejectsASecondConnect()
        {
            using var events = new EventBus();
            using var transport = new LoopbackTransport();
            using var session = new NetworkSession(transport, events);
            var endpoint = new Uri("loopback://local");

            await session.ConnectAsync(endpoint);

            Assert.ThrowsAsync<InvalidOperationException>(() => session.ConnectAsync(endpoint));
            Assert.AreEqual(NetworkConnectionState.Connected, session.State);
        }

        [Test]
        public void DisabledInputCannotActivateOrSwitchMaps()
        {
            var actions = ScriptableObject.CreateInstance<InputActionAsset>();
            actions.AddActionMap("Gameplay");
            using var events = new EventBus();
            var input = new InputService(actions, new TickDispatcher(), events);
            try
            {
                input.SetInputEnabled(false);

                Assert.Throws<InvalidOperationException>(() => input.ActivateMap("Gameplay"));
                Assert.Throws<InvalidOperationException>(() => input.SwitchMap("Gameplay"));
                Assert.IsFalse(actions.FindActionMap("Gameplay")!.enabled);
            }
            finally
            {
                Object.DestroyImmediate(actions);
            }
        }

        [Test]
        public void EconomyGrantThrowsOnOverflowWithoutChangingBalance()
        {
            using var events = new EventBus();
            var economy = new EconomyService(events);
            economy.SetBalance("coin", long.MaxValue);

            Assert.Throws<OverflowException>(() => economy.Grant("coin", 1));
            Assert.AreEqual(long.MaxValue, economy.GetBalance("coin"));
        }

        [Test]
        public void ResourceServiceRejectsLoadsAfterDisposal()
        {
            var resources = new ResourceService();
            resources.Dispose();

            Assert.ThrowsAsync<ObjectDisposedException>(() => resources.LoadAssetAsync<Object>("missing"));
        }
    }
}

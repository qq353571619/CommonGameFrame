#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Data;
using Frame.Gameplay;
using Frame.Input;
using Frame.Localization;
using Game.Client;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.InputSystem;
using Object = UnityEngine.Object;

namespace Game.Client.Tests
{
    public sealed class SampleGameSessionTests
    {
        private EventBus _events = null!;
        private TickDispatcher _ticks = null!;
        private EconomyService _economy = null!;
        private LocalizationService _localization = null!;
        private FakeSaveService _saves = null!;
        private FakeInputService _input = null!;
        private SampleGameSession _session = null!;
        private readonly List<LocalizationCatalog> _catalogs = new();

        [SetUp]
        public void SetUp()
        {
            _events = new EventBus();
            _ticks = new TickDispatcher();
            _economy = new EconomyService(_events);
            _localization = new LocalizationService(_events);
            _saves = new FakeSaveService();
            _input = new FakeInputService();
            AddCatalog("en");
            AddCatalog("zh-Hans");
            _session = CreateSession();
        }

        [TearDown]
        public void TearDown()
        {
            _session.Dispose();
            _events.Dispose();
            foreach (var catalog in _catalogs)
                Object.DestroyImmediate(catalog);
            _catalogs.Clear();
        }

        [Test]
        public void EarnUpdatesEconomyAndMarksProfileDirty()
        {
            _session.Earn();
            _session.Earn();

            Assert.AreEqual(20, _session.Coins);
            Assert.AreEqual(20, _session.TotalEarned);
            Assert.IsTrue(_session.HasUnsavedChanges);
            Assert.AreEqual("status.earned", _session.StatusKey);
        }

        [Test]
        public async Task SaveAndLoadRoundTripTheProfile()
        {
            _session.Earn();
            await _session.SaveAsync();
            Assert.IsTrue(_session.HasValidSaveState);
            Assert.IsFalse(_session.HasUnsavedChanges);

            _economy.SetBalance(SampleGameSession.Currency, 999);
            await _session.LoadAsync();

            Assert.AreEqual(10, _session.Coins);
            Assert.AreEqual(10, _session.TotalEarned);
            Assert.IsFalse(_session.HasUnsavedChanges);
            Assert.AreEqual("status.loaded", _session.StatusKey);
        }

        [Test]
        public async Task MissingSaveStartsCleanlyWithoutResettingTheCurrentBalance()
        {
            _economy.SetBalance(SampleGameSession.Currency, 7);

            await _session.LoadAsync();

            Assert.AreEqual(7, _session.Coins);
            Assert.IsTrue(_session.HasValidSaveState);
            Assert.IsFalse(_session.HasUnsavedChanges);
            Assert.AreEqual("status.new_game", _session.StatusKey);
        }

        [Test]
        public async Task MissingSaveDoesNotDiscardUnsavedProgress()
        {
            _session.Earn();

            await _session.LoadAsync();

            Assert.AreEqual(10, _session.Coins);
            Assert.IsTrue(_session.HasUnsavedChanges);
            Assert.IsTrue(_session.HasValidSaveState);
            Assert.AreEqual("status.new_game", _session.StatusKey);
        }

        [Test]
        public void InvalidLoadedProfileIsRejectedWithoutChangingTheBalance()
        {
            _saves.Seed(SampleGameSession.SaveSlot, new SampleProfile { Coins = -1, TotalEarned = 10 });
            _economy.SetBalance(SampleGameSession.Currency, 5);

            var exception = Assert.ThrowsAsync<InvalidDataException>(() => _session.LoadAsync());

            StringAssert.Contains("negative coin balance", exception!.Message);
            Assert.AreEqual(5, _session.Coins);
            Assert.IsFalse(_session.HasValidSaveState);
            Assert.IsFalse(_session.HasUnsavedChanges);
            Assert.AreEqual("status.load_failed", _session.StatusKey);
            Assert.IsFalse(_session.IsBusy);
        }

        [Test]
        public void FailedSaveRetainsUnsavedChangesAndClearsBusyState()
        {
            _session.Earn();
            _saves.FailWrites = true;

            Assert.ThrowsAsync<IOException>(() => _session.SaveAsync());

            Assert.IsTrue(_session.HasUnsavedChanges);
            Assert.IsFalse(_session.IsBusy);
            Assert.AreEqual("status.save_failed", _session.StatusKey);
        }

        [Test]
        public async Task ConcurrentSaveRequestsShareTheInFlightTask()
        {
            _session.Earn();
            _saves.WriteGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var firstSave = _session.SaveAsync();
            var secondSave = _session.SaveAsync();
            Assert.AreSame(firstSave, secondSave);
            Assert.IsTrue(_session.IsBusy);
            Assert.AreEqual(1, _saves.WriteCount);

            _saves.WriteGate.SetResult(true);
            await Task.WhenAll(firstSave, secondSave);

            Assert.IsFalse(_session.IsBusy);
            Assert.AreEqual(1, _saves.WriteCount);
            Assert.IsFalse(_session.HasUnsavedChanges);
        }

        [Test]
        public async Task ConcurrentLoadRequestsShareTheInFlightTask()
        {
            _saves.Seed(SampleGameSession.SaveSlot, new SampleProfile { Coins = 25, TotalEarned = 20 });
            _saves.LoadGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var firstLoad = _session.LoadAsync();
            var secondLoad = _session.LoadAsync();
            Assert.AreSame(firstLoad, secondLoad);
            Assert.IsTrue(_session.IsBusy);

            _saves.LoadGate.SetResult(true);
            await Task.WhenAll(firstLoad, secondLoad);

            Assert.AreEqual(25, _session.Coins);
            Assert.AreEqual(20, _session.TotalEarned);
            Assert.IsFalse(_session.IsBusy);
        }

        [Test]
        public void DisposeDuringLoadPreventsLateProfileApplication()
        {
            _saves.Seed(SampleGameSession.SaveSlot, new SampleProfile { Coins = 25, TotalEarned = 20 });
            _saves.LoadGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _economy.SetBalance(SampleGameSession.Currency, 5);

            var load = _session.LoadAsync();
            _session.Dispose();
            _saves.LoadGate.SetResult(true);

            Assert.ThrowsAsync<ObjectDisposedException>(() => load);
            Assert.AreEqual(5, _session.Coins);
            Assert.AreEqual(0, _session.TotalEarned);
            Assert.IsFalse(_session.IsBusy);
        }

        [Test]
        public void SaveCancellationIsForwardedBeforeWriting()
        {
            _session.Earn();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            Assert.CatchAsync<OperationCanceledException>(() => _session.SaveAsync(cancellation.Token));

            Assert.AreEqual(0, _saves.WriteCount);
            Assert.IsTrue(_session.HasUnsavedChanges);
            Assert.IsFalse(_session.IsBusy);
        }

        [Test]
        public void CancelInputTogglesLocaleOnlyOncePerPress()
        {
            var changes = new List<LocaleChanged>();
            using var subscription = _events.Subscribe<LocaleChanged>(changes.Add);
            _input.CancelPressed = true;

            _session.OnUpdate(0f);
            _input.CancelPressed = false;
            _session.OnUpdate(0f);

            Assert.AreEqual("zh-Hans", _localization.CurrentLocale);
            Assert.AreEqual(1, changes.Count);
            Assert.AreEqual("status.locale_changed", _session.StatusKey);
        }

        [Test]
        public void DisposeRejectsFurtherOperations()
        {
            _session.Dispose();

            Assert.Throws<ObjectDisposedException>(() => _session.Earn());
            Assert.Throws<ObjectDisposedException>(() => _session.ToggleLocale());
            Assert.ThrowsAsync<ObjectDisposedException>(async () => await _session.SaveAsync());
            Assert.DoesNotThrow(() => _session.OnUpdate(0f));
        }

        private SampleGameSession CreateSession() => new(_ticks, _saves, _economy, _input, _localization);

        private void AddCatalog(string locale)
        {
            var catalog = ScriptableObject.CreateInstance<LocalizationCatalog>();
            catalog.name = $"Test-{locale}";
            catalog.Locale = locale;
            catalog.Entries = new List<LocalizationCatalog.Entry>();
            _catalogs.Add(catalog);
            _localization.AddCatalog(catalog);
        }

        private sealed class FakeSaveService : ISaveService
        {
            private readonly Dictionary<string, object> _slots = new(StringComparer.Ordinal);

            public string SaveRoot => "FakeSaveRoot";
            public int WriteCount { get; private set; }
            public bool FailWrites { get; set; }
            public TaskCompletionSource<bool>? WriteGate { get; set; }
            public TaskCompletionSource<bool>? LoadGate { get; set; }

            public void Seed(string slot, object value) => _slots[slot] = value;

            public async Task SaveAsync<T>(string slot, T data, int schemaVersion, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WriteCount++;
                if (WriteGate != null)
                    await WriteGate.Task;
                cancellationToken.ThrowIfCancellationRequested();
                if (FailWrites)
                    throw new IOException("Simulated write failure.");
                _slots[slot] = data!;
            }

            public async Task<T> LoadAsync<T>(string slot, int expectedSchemaVersion, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (LoadGate != null)
                    await LoadGate.Task;
                cancellationToken.ThrowIfCancellationRequested();
                if (!_slots.TryGetValue(slot, out var value))
                    throw new FileNotFoundException("Simulated missing save.", slot);
                return (T)value;
            }

            public Task<SaveMetadata> GetMetadataAsync(string slot, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public Task<IReadOnlyList<string>> ListSlotsAsync(CancellationToken cancellationToken = default)
                => Task.FromResult<IReadOnlyList<string>>(new List<string>(_slots.Keys));

            public Task BackupAsync(string slot, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public Task RestoreAsync(string slot, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public void Delete(string slot) => _slots.Remove(slot);

            public bool Exists(string slot) => _slots.ContainsKey(slot);

            public void RegisterMigration(int fromVersion, int toVersion, Func<string, string> migrate)
                => throw new NotSupportedException();
        }

        private sealed class FakeInputService : IInputService
        {
            public InputScheme CurrentScheme => InputScheme.KeyboardMouse;
            public bool InputEnabled => true;
            public InputActionAsset Actions => null!;
            public string CurrentMap => "UI";
            public bool CancelPressed { get; set; }

            public void SetInputEnabled(bool enabled) => throw new NotSupportedException();
            public void ActivateMap(string mapName) => throw new NotSupportedException();
            public void DeactivateMap(string mapName) => throw new NotSupportedException();
            public void SwitchMap(string mapName) => throw new NotSupportedException();
            public InputAction FindAction(string actionName) => throw new NotSupportedException();

            public T ReadValue<T>(string actionName) where T : struct => throw new NotSupportedException();

            public bool WasPressedThisFrame(string actionName) => actionName == "Cancel" && CancelPressed;

            public bool WasReleasedThisFrame(string actionName) => false;
        }
    }
}

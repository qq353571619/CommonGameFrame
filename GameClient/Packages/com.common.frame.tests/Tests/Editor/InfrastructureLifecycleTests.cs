#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Frame.Audio;
using Frame.Core;
using Frame.Input;
using Frame.Resources;
using Frame.Scenes;
using Frame.UI;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Frame.Tests
{
    public sealed class InfrastructureLifecycleTests
    {
        private static readonly Type AudioServiceType =
            Type.GetType("Frame.Audio.AudioService, Frame.Audio", throwOnError: true)!;

        private static readonly Type AudioChannelType =
            Type.GetType("Frame.Audio.AudioChannel, Frame.Audio", throwOnError: true)!;

        [OneTimeSetUp]
        public void InitializeMainThread() => MainThread.Initialize();

        [Test]
        public async Task PausedNonLoopingAudioSurvivesUpdate()
        {
            var resources = new FakeResourceService();
            var clip = CreateClip("PausedSfx");
            var handle = new FakeAssetHandle<AudioClip>("PausedSfx", clip);
            resources.EnqueueAsset(handle);
            var audio = CreateAudioService(resources);

            try
            {
                var playback = await AwaitResultAsync(InvokeTask(
                    audio, "PlayAsync", "PausedSfx", AudioChannelValue("Sfx"), CancellationToken.None));

                Invoke(audio, "Pause", AudioChannelValue("Sfx"), true);
                Invoke(audio, "OnUpdate", 0.1f);

                Assert.IsTrue(PlaybackProperty(playback, "IsPaused"));
                Assert.IsFalse(PlaybackProperty(playback, "IsPlaying"));
                Assert.AreEqual(1, ActiveVoices(audio));
                Assert.AreEqual(0, handle.ReleaseCount);
                Assert.IsFalse(handle.IsReleased);
            }
            finally
            {
                try
                {
                    await ((IAsyncDisposable)audio).DisposeAsync();
                }
                finally
                {
                    Object.DestroyImmediate(clip);
                }
            }
        }

        [Test]
        public async Task FailedMusicLoadKeepsCurrentMusicAndItsHandle()
        {
            var resources = new FakeResourceService();
            var oldClip = CreateClip("OldMusic");
            var oldHandle = new FakeAssetHandle<AudioClip>("OldMusic", oldClip);
            resources.AssetLoader = (key, _) => key == "OldMusic"
                ? Task.FromResult<IAssetHandle<AudioClip>>(oldHandle)
                : Task.FromException<IAssetHandle<AudioClip>>(new InvalidOperationException("Music load failed."));
            var audio = CreateAudioService(resources);

            try
            {
                var current = await AwaitResultAsync(InvokeTask(
                    audio, "PlayMusicAsync", "OldMusic", true, CancellationToken.None));

                await AssertThrowsAsync<InvalidOperationException>(async () =>
                {
                    await InvokeTask(audio, "PlayMusicAsync", "MissingMusic", true, CancellationToken.None);
                });
                Invoke(audio, "OnUpdate", 0.1f);

                Assert.AreEqual(1, ActiveVoices(audio));
                Assert.IsTrue(PlaybackProperty(current, "IsPlaying"));
                Assert.AreEqual(0, oldHandle.ReleaseCount);
                Assert.IsFalse(oldHandle.IsReleased);
            }
            finally
            {
                try
                {
                    await ((IAsyncDisposable)audio).DisposeAsync();
                }
                finally
                {
                    Object.DestroyImmediate(oldClip);
                }
            }
        }

        [Test]
        public async Task FailedMusicSourceStartKeepsCurrentMusicAndItsHandle()
        {
            var resources = new FakeResourceService();
            var currentClip = CreateClip("StartCurrentMusic");
            var replacementClip = CreateClip("StartReplacementMusic");
            var currentHandle = new FakeAssetHandle<AudioClip>("StartCurrentMusic", currentClip);
            var replacementHandle = new FakeAssetHandle<AudioClip>("StartReplacementMusic", replacementClip);
            resources.EnqueueAsset(currentHandle);
            resources.EnqueueAsset(replacementHandle);
            var audio = new AudioService(resources, new TickDispatcher());

            try
            {
                var current = await audio.PlayMusicAsync("StartCurrentMusic");
                var invalidSource = new GameObject("InvalidAudioSource").AddComponent<AudioSource>();
                Object.DestroyImmediate(invalidSource.gameObject);
                var pools = (Dictionary<AudioChannel, ObjectPool<AudioSource>>)typeof(AudioService)
                    .GetField("_pools", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(audio)!;
                pools[AudioChannel.Music].Return(invalidSource);

                await AssertThrowsAsync<InvalidOperationException>(async () =>
                    await audio.PlayMusicAsync("StartReplacementMusic"));

                Assert.IsTrue(current.IsPlaying);
                Assert.AreEqual(1, audio.ActiveVoices);
                Assert.AreEqual(0, currentHandle.ReleaseCount);
                Assert.AreEqual(1, replacementHandle.ReleaseCount);
            }
            finally
            {
                await audio.DisposeAsync();
                Object.DestroyImmediate(currentClip);
                Object.DestroyImmediate(replacementClip);
            }
        }

        [Test]
        public async Task MusicSupersededDuringSourcePreparationDoesNotStart()
        {
            var resources = new FakeResourceService();
            var currentClip = CreateClip("RaceCurrentMusic");
            var supersededClip = CreateClip("RaceSupersededMusic");
            var newestClip = CreateClip("RaceNewestMusic");
            var currentHandle = new FakeAssetHandle<AudioClip>("RaceCurrentMusic", currentClip);
            var newestHandle = new FakeAssetHandle<AudioClip>("RaceNewestMusic", newestClip);
            var newestLoad = new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var newestCancellation = new CancellationTokenSource();
            AudioService audio = null!;
            Task<IAudioPlayback>? newestRequest = null;
            var supersededHandle = new FakeAssetHandle<AudioClip>("RaceSupersededMusic", supersededClip, () =>
            {
                newestRequest = audio.PlayMusicAsync("RaceNewestMusic", true, newestCancellation.Token);
            });
            resources.AssetLoader = (key, _) =>
            {
                if (key == "RaceCurrentMusic")
                    return Task.FromResult<IAssetHandle<AudioClip>>(currentHandle);
                if (key == "RaceSupersededMusic")
                    return Task.FromResult<IAssetHandle<AudioClip>>(supersededHandle);
                return newestLoad.Task;
            };
            audio = (AudioService)CreateAudioService(resources);

            try
            {
                var current = await audio.PlayMusicAsync("RaceCurrentMusic");

                await AssertThrowsAsync<OperationCanceledException>(async () =>
                    await audio.PlayMusicAsync("RaceSupersededMusic"), allowDerived: true);

                Assert.IsNotNull(newestRequest);
                Assert.IsTrue(current.IsPlaying);
                Assert.AreEqual(1, audio.ActiveVoices);
                Assert.AreEqual(0, currentHandle.ReleaseCount);
                Assert.AreEqual(1, supersededHandle.ReleaseCount);
                Assert.AreEqual(0, newestHandle.ReleaseCount);

                newestLoad.SetResult(newestHandle);
                var newest = await newestRequest!;
                Assert.IsTrue(newest.IsPlaying);
                Assert.AreEqual(1, audio.ActiveVoices);
                Assert.AreEqual(1, currentHandle.ReleaseCount);
                Assert.AreEqual(0, newestHandle.ReleaseCount);
            }
            finally
            {
                newestCancellation.Cancel();
                newestLoad.TrySetResult(newestHandle);
                if (newestRequest != null)
                {
                    try
                    {
                        await newestRequest;
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
                await audio.DisposeAsync();
                Object.DestroyImmediate(currentClip);
                Object.DestroyImmediate(supersededClip);
                Object.DestroyImmediate(newestClip);
            }
        }

        [Test]
        public async Task AudioDisposeStopsIdlePlaybackSynchronously()
        {
            var resources = new FakeResourceService();
            var clip = CreateClip("DisposableSfx");
            var handle = new FakeAssetHandle<AudioClip>("DisposableSfx", clip);
            resources.EnqueueAsset(handle);
            var audio = CreateAudioService(resources);

            try
            {
                await AwaitResultAsync(InvokeTask(
                    audio, "PlayAsync", "DisposableSfx", AudioChannelValue("Sfx"), CancellationToken.None));
                ((IDisposable)audio).Dispose();

                Assert.AreEqual(0, ActiveVoices(audio));
                Assert.AreEqual(1, handle.ReleaseCount);
                Assert.IsTrue(handle.IsReleased);
                await ((IAsyncDisposable)audio).DisposeAsync();
            }
            finally
            {
                Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public async Task GenericMusicPlaybackReplacesExistingMusicAndRejectsPositionalMusic()
        {
            var resources = new FakeResourceService();
            var oldClip = CreateClip("GenericOldMusic");
            var newClip = CreateClip("GenericNewMusic");
            var oldHandle = new FakeAssetHandle<AudioClip>("GenericOldMusic", oldClip);
            var newHandle = new FakeAssetHandle<AudioClip>("GenericNewMusic", newClip);
            resources.EnqueueAsset(oldHandle);
            resources.EnqueueAsset(newHandle);
            var audio = CreateAudioService(resources);

            try
            {
                await AwaitResultAsync(InvokeTask(
                    audio, "PlayMusicAsync", "GenericOldMusic", true, CancellationToken.None));
                var replacement = await AwaitResultAsync(InvokeTask(
                    audio, "PlayAsync", "GenericNewMusic", AudioChannelValue("Music"), CancellationToken.None));

                Assert.AreEqual(1, ActiveVoices(audio));
                Assert.IsTrue(PlaybackProperty(replacement, "IsPlaying"));
                Assert.AreEqual(1, oldHandle.ReleaseCount);
                Assert.AreEqual(0, newHandle.ReleaseCount);

                var exception = Assert.Throws<TargetInvocationException>(() => Invoke(
                    audio, "PlayAtAsync", "GenericNewMusic", Vector3.zero, AudioChannelValue("Music"), CancellationToken.None));
                Assert.That(exception!.InnerException, Is.TypeOf<ArgumentOutOfRangeException>());
                StringAssert.Contains("PlayMusicAsync", exception.InnerException!.Message);
            }
            finally
            {
                try
                {
                    await ((IAsyncDisposable)audio).DisposeAsync();
                }
                finally
                {
                    Object.DestroyImmediate(oldClip);
                    Object.DestroyImmediate(newClip);
                }
            }
        }

        [Test]
        public async Task SupersededMusicRequestIsCanceledAndReleasesItsHandle()
        {
            var resources = new FakeResourceService();
            var oldClip = CreateClip("CurrentMusic");
            var oldHandle = new FakeAssetHandle<AudioClip>("CurrentMusic", oldClip);
            resources.EnqueueAsset(oldHandle);
            var audio = CreateAudioService(resources);

            var firstClip = CreateClip("SupersededMusic");
            var secondClip = CreateClip("LatestMusic");
            var firstHandle = new FakeAssetHandle<AudioClip>("SupersededMusic", firstClip);
            var secondHandle = new FakeAssetHandle<AudioClip>("LatestMusic", secondClip);
            var firstLoad = new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondLoad = new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstLoadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            resources.AssetLoader = (key, _) =>
            {
                if (key == "CurrentMusic")
                    return Task.FromResult<IAssetHandle<AudioClip>>(oldHandle);
                if (key == "SupersededMusic")
                {
                    firstLoadStarted.SetResult(true);
                    return firstLoad.Task;
                }
                return secondLoad.Task;
            };

            try
            {
                await AwaitResultAsync(InvokeTask(
                    audio, "PlayMusicAsync", "CurrentMusic", true, CancellationToken.None));

                var firstRequest = InvokeTask(
                    audio, "PlayMusicAsync", "SupersededMusic", true, CancellationToken.None);
                await firstLoadStarted.Task;
                var secondRequest = InvokeTask(
                    audio, "PlayMusicAsync", "LatestMusic", true, CancellationToken.None);

                firstLoad.SetResult(firstHandle);
                await AssertThrowsAsync<OperationCanceledException>(async () => await firstRequest, allowDerived: true);
                Assert.AreEqual(1, firstHandle.ReleaseCount);

                secondLoad.SetResult(secondHandle);
                await AwaitResultAsync(secondRequest);

                Assert.AreEqual(1, ActiveVoices(audio));
                Assert.AreEqual(1, oldHandle.ReleaseCount);
                Assert.AreEqual(1, firstHandle.ReleaseCount);
                Assert.AreEqual(0, secondHandle.ReleaseCount);
            }
            finally
            {
                if (!firstLoad.Task.IsCompleted)
                    firstLoad.TrySetResult(firstHandle);
                if (!secondLoad.Task.IsCompleted)
                    secondLoad.TrySetResult(secondHandle);
                try
                {
                    await ((IAsyncDisposable)audio).DisposeAsync();
                }
                finally
                {
                    Object.DestroyImmediate(oldClip);
                    Object.DestroyImmediate(firstClip);
                    Object.DestroyImmediate(secondClip);
                }
            }
        }

        [Test]
        public async Task AudioDisposalCancelsPendingPlayWithoutWaitingForResource()
        {
            var resources = new FakeResourceService();
            var clip = CreateClip("PendingSfx");
            var handle = new FakeAssetHandle<AudioClip>("PendingSfx", clip);
            var load = new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            resources.AssetLoader = (_, _) =>
            {
                loadStarted.SetResult(true);
                return load.Task;
            };
            var audio = new AudioService(resources, new TickDispatcher());

            try
            {
                var playback = audio.PlayAsync("PendingSfx");
                await loadStarted.Task;
                var disposal = audio.DisposeAsync();
                await disposal;

                Assert.IsTrue(disposal.IsCompleted);
                Assert.AreEqual(0, audio.ActiveVoices);
                load.SetResult(handle);
                await AssertThrowsAsync<ObjectDisposedException>(async () => await playback);
                Assert.AreEqual(1, handle.ReleaseCount);
            }
            finally
            {
                if (!load.Task.IsCompleted)
                    load.TrySetResult(handle);
                await audio.DisposeAsync();
                Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public async Task NewestMusicLoadStartsBeforeSupersededLoadCompletes()
        {
            var resources = new FakeResourceService();
            var firstClip = CreateClip("FirstMusic");
            var secondClip = CreateClip("SecondMusic");
            var firstHandle = new FakeAssetHandle<AudioClip>("FirstMusic", firstClip);
            var secondHandle = new FakeAssetHandle<AudioClip>("SecondMusic", secondClip);
            var firstLoad = new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondLoad = new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            resources.AssetLoader = (key, _) =>
            {
                if (key == "FirstMusic")
                {
                    firstStarted.SetResult(true);
                    return firstLoad.Task;
                }
                secondStarted.SetResult(true);
                return secondLoad.Task;
            };
            var audio = new AudioService(resources, new TickDispatcher());

            try
            {
                var firstRequest = audio.PlayMusicAsync("FirstMusic");
                await firstStarted.Task;
                var secondRequest = audio.PlayMusicAsync("SecondMusic");
                await secondStarted.Task;

                firstLoad.SetResult(firstHandle);
                await AssertThrowsAsync<OperationCanceledException>(async () => await firstRequest, allowDerived: true);
                Assert.AreEqual(1, firstHandle.ReleaseCount);

                secondLoad.SetResult(secondHandle);
                var current = await secondRequest;
                Assert.IsTrue(current.IsPlaying);
                Assert.AreEqual(1, audio.ActiveVoices);
                Assert.AreEqual(0, secondHandle.ReleaseCount);
            }
            finally
            {
                if (!firstLoad.Task.IsCompleted)
                    firstLoad.TrySetResult(firstHandle);
                if (!secondLoad.Task.IsCompleted)
                    secondLoad.TrySetResult(secondHandle);
                await audio.DisposeAsync();
                Object.DestroyImmediate(firstClip);
                Object.DestroyImmediate(secondClip);
            }
        }

        [Test]
        public async Task MusicPlaybackOptionsUseTheChannelDefaultPriority()
        {
            var resources = new FakeResourceService();
            var currentClip = CreateClip("PriorityCurrentMusic");
            var currentHandle = new FakeAssetHandle<AudioClip>("PriorityCurrentMusic", currentClip);
            resources.EnqueueAsset(currentHandle);
            var audio = new AudioService(resources, new TickDispatcher());

            try
            {
                var current = await audio.PlayMusicAsync("PriorityCurrentMusic", new AudioPlaybackOptions());
                var priority = (int)current.GetType().GetProperty("Priority")!.GetValue(current)!;

                Assert.AreEqual(255, priority);
                Assert.IsTrue(current.IsPlaying);
                Assert.AreEqual(1, audio.ActiveVoices);
                Assert.AreEqual(0, currentHandle.ReleaseCount);
            }
            finally
            {
                await audio.DisposeAsync();
                Object.DestroyImmediate(currentClip);
            }
        }

        [Test]
        public async Task VoiceBudgetRejectsExcessVoiceAndReleasesItsHandle()
        {
            var resources = new FakeResourceService();
            var firstClip = CreateClip("BudgetFirst");
            var secondClip = CreateClip("BudgetSecond");
            var firstHandle = new FakeAssetHandle<AudioClip>("BudgetFirst", firstClip);
            var secondHandle = new FakeAssetHandle<AudioClip>("BudgetSecond", secondClip);
            resources.EnqueueAsset(firstHandle);
            resources.EnqueueAsset(secondHandle);
            var audio = new AudioService(resources, new TickDispatcher(), new AudioServiceOptions
            {
                MaxActiveVoices = 1,
                MaxVoicesPerChannel = 1,
                RetainedSourcesPerChannel = 0
            });

            try
            {
                await audio.PlayAsync("BudgetFirst", AudioChannel.Sfx);
                await AssertThrowsAsync<AudioVoiceLimitException>(async () =>
                    await audio.PlayAsync("BudgetSecond", AudioChannel.Sfx));

                Assert.AreEqual(1, audio.ActiveVoices);
                Assert.AreEqual(0, firstHandle.ReleaseCount);
                Assert.AreEqual(1, secondHandle.ReleaseCount);
                Assert.AreEqual(1, audio.Stats.VoiceLimitRejections);
            }
            finally
            {
                await audio.DisposeAsync();
                Object.DestroyImmediate(firstClip);
                Object.DestroyImmediate(secondClip);
            }
        }

        [Test]
        public async Task GlobalVoiceBudgetNeverStealsMusicForNonMusicPlayback()
        {
            var resources = new FakeResourceService();
            var musicClip = CreateClip("ProtectedMusic");
            var sfxClip = CreateClip("RejectedSfx");
            var musicHandle = new FakeAssetHandle<AudioClip>("ProtectedMusic", musicClip);
            var sfxHandle = new FakeAssetHandle<AudioClip>("RejectedSfx", sfxClip);
            resources.EnqueueAsset(musicHandle);
            resources.EnqueueAsset(sfxHandle);
            var audio = new AudioService(resources, new TickDispatcher(), new AudioServiceOptions
            {
                MaxActiveVoices = 1,
                MaxVoicesPerChannel = 2
            });

            try
            {
                var music = await audio.PlayMusicAsync("ProtectedMusic");
                await AssertThrowsAsync<AudioVoiceLimitException>(async () =>
                    await audio.PlayAsync("RejectedSfx", AudioChannel.Sfx,
                        new AudioPlaybackOptions { Priority = 255 }));

                Assert.IsTrue(music.IsPlaying);
                Assert.AreEqual(1, audio.ActiveVoices);
                Assert.AreEqual(0, musicHandle.ReleaseCount);
                Assert.AreEqual(1, sfxHandle.ReleaseCount);
            }
            finally
            {
                await audio.DisposeAsync();
                Object.DestroyImmediate(musicClip);
                Object.DestroyImmediate(sfxClip);
            }
        }

        [Test]
        public async Task GlobalVoiceBudgetStealsLowerPriorityNonMusicVoice()
        {
            var resources = new FakeResourceService();
            var ambientClip = CreateClip("StealableAmbient");
            var sfxClip = CreateClip("ImportantSfx");
            var ambientHandle = new FakeAssetHandle<AudioClip>("StealableAmbient", ambientClip);
            var sfxHandle = new FakeAssetHandle<AudioClip>("ImportantSfx", sfxClip);
            resources.EnqueueAsset(ambientHandle);
            resources.EnqueueAsset(sfxHandle);
            var audio = new AudioService(resources, new TickDispatcher(), new AudioServiceOptions
            {
                MaxActiveVoices = 1,
                MaxVoicesPerChannel = 2
            });

            try
            {
                var ambient = await audio.PlayAsync("StealableAmbient", AudioChannel.Ambient);
                var sfx = await audio.PlayAsync("ImportantSfx", AudioChannel.Sfx);

                Assert.IsFalse(ambient.IsPlaying);
                Assert.IsTrue(sfx.IsPlaying);
                Assert.AreEqual(1, ambientHandle.ReleaseCount);
                Assert.AreEqual(0, sfxHandle.ReleaseCount);
                Assert.AreEqual(1, audio.Stats.VoicesStolen);
            }
            finally
            {
                await audio.DisposeAsync();
                Object.DestroyImmediate(ambientClip);
                Object.DestroyImmediate(sfxClip);
            }
        }

        [Test]
        public async Task AudioOptionsAreSnapshottedAtConstruction()
        {
            var resources = new FakeResourceService();
            var firstClip = CreateClip("SnapshotFirst");
            var secondClip = CreateClip("SnapshotSecond");
            var firstHandle = new FakeAssetHandle<AudioClip>("SnapshotFirst", firstClip);
            var secondHandle = new FakeAssetHandle<AudioClip>("SnapshotSecond", secondClip);
            resources.EnqueueAsset(firstHandle);
            resources.EnqueueAsset(secondHandle);
            var options = new AudioServiceOptions
            {
                MaxActiveVoices = 1,
                MaxVoicesPerChannel = 1,
                RetainedSourcesPerChannel = 1
            };
            var audio = new AudioService(resources, new TickDispatcher(), options);
            options.MaxActiveVoices = 4;
            options.MaxVoicesPerChannel = 4;
            options.RetainedSourcesPerChannel = 4;

            try
            {
                var first = await audio.PlayAsync("SnapshotFirst", AudioChannel.Sfx);
                await AssertThrowsAsync<AudioVoiceLimitException>(async () =>
                    await audio.PlayAsync("SnapshotSecond", AudioChannel.Sfx));
                first.Stop();

                Assert.AreEqual(1, audio.Stats.PooledSources);
                Assert.AreEqual(1, firstHandle.ReleaseCount);
                Assert.AreEqual(1, secondHandle.ReleaseCount);
            }
            finally
            {
                await audio.DisposeAsync();
                Object.DestroyImmediate(firstClip);
                Object.DestroyImmediate(secondClip);
            }
        }

        [Test]
        public async Task HigherPriorityVoiceStealsLowerPriorityVoice()
        {
            var resources = new FakeResourceService();
            var lowClip = CreateClip("LowPriority");
            var highClip = CreateClip("HighPriority");
            var lowHandle = new FakeAssetHandle<AudioClip>("LowPriority", lowClip);
            var highHandle = new FakeAssetHandle<AudioClip>("HighPriority", highClip);
            resources.EnqueueAsset(lowHandle);
            resources.EnqueueAsset(highHandle);
            var audio = new AudioService(resources, new TickDispatcher(), new AudioServiceOptions
            {
                MaxActiveVoices = 1,
                MaxVoicesPerChannel = 1,
                RetainedSourcesPerChannel = 0
            });

            try
            {
                var low = await audio.PlayAsync("LowPriority", AudioChannel.Sfx, new AudioPlaybackOptions { Priority = 10 });
                var high = await audio.PlayAsync("HighPriority", AudioChannel.Sfx, new AudioPlaybackOptions { Priority = 200 });

                Assert.IsFalse(low.IsPlaying);
                Assert.IsTrue(high.IsPlaying);
                Assert.AreEqual(1, lowHandle.ReleaseCount);
                Assert.AreEqual(0, highHandle.ReleaseCount);
                Assert.AreEqual(1, audio.ActiveVoices);
                Assert.AreEqual(1, audio.Stats.VoicesStolen);
            }
            finally
            {
                await audio.DisposeAsync();
                Object.DestroyImmediate(lowClip);
                Object.DestroyImmediate(highClip);
            }
        }

        [Test]
        public async Task RetainedSourcePoolNeverExceedsConfiguredCapacity()
        {
            var resources = new FakeResourceService();
            var clips = new[] { CreateClip("PoolA"), CreateClip("PoolB"), CreateClip("PoolC") };
            var handles = new[]
            {
                new FakeAssetHandle<AudioClip>("PoolA", clips[0]),
                new FakeAssetHandle<AudioClip>("PoolB", clips[1]),
                new FakeAssetHandle<AudioClip>("PoolC", clips[2])
            };
            foreach (var handle in handles)
                resources.EnqueueAsset(handle);
            var audio = new AudioService(resources, new TickDispatcher(), new AudioServiceOptions
            {
                MaxActiveVoices = 4,
                MaxVoicesPerChannel = 4,
                RetainedSourcesPerChannel = 1
            });

            try
            {
                await audio.PlayAsync("PoolA", AudioChannel.Sfx);
                await audio.PlayAsync("PoolB", AudioChannel.Sfx);
                await audio.PlayAsync("PoolC", AudioChannel.Sfx);
                audio.StopAll(AudioChannel.Sfx);

                Assert.AreEqual(0, audio.ActiveVoices);
                Assert.AreEqual(1, audio.Stats.PooledSources);
                Assert.AreEqual(3, audio.Stats.PlaybacksStopped);
                Assert.IsTrue(handles.All(handle => handle.ReleaseCount == 1));
            }
            finally
            {
                await audio.DisposeAsync();
                foreach (var clip in clips)
                    Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public async Task PreloadRetainsHandlesForReuseUntilServiceDisposal()
        {
            var resources = new FakeResourceService();
            var firstClip = CreateClip("PreloadA");
            var secondClip = CreateClip("PreloadB");
            var firstHandle = new FakeAssetHandle<AudioClip>("PreloadA", firstClip);
            var secondHandle = new FakeAssetHandle<AudioClip>("PreloadB", secondClip);
            resources.EnqueueAsset(firstHandle);
            resources.EnqueueAsset(secondHandle);
            var audio = new AudioService(resources, new TickDispatcher());

            try
            {
                await audio.PreloadAsync(new[] { "PreloadA", "PreloadB", "PreloadA" });

                Assert.AreEqual(2, resources.AssetLoadCount);
                Assert.AreEqual(0, firstHandle.ReleaseCount);
                Assert.AreEqual(0, secondHandle.ReleaseCount);
                Assert.AreEqual(2, audio.Stats.PreloadedClips);
                Assert.AreEqual(2, audio.Stats.ClipsPreloaded);

                var first = await audio.PlayAsync("PreloadA", AudioChannel.Sfx);
                var second = await audio.PlayAsync("PreloadA", AudioChannel.Sfx);
                Assert.AreEqual(2, resources.AssetLoadCount);
                Assert.AreEqual(0, firstHandle.ReleaseCount);

                first.Stop();
                Assert.AreEqual(0, firstHandle.ReleaseCount);
                await audio.DisposeAsync();
                Assert.IsFalse(second.IsPlaying);
                Assert.AreEqual(1, firstHandle.ReleaseCount);
                Assert.AreEqual(1, secondHandle.ReleaseCount);
                Assert.AreEqual(0, audio.Stats.PreloadedClips);
            }
            finally
            {
                await audio.DisposeAsync();
                Object.DestroyImmediate(firstClip);
                Object.DestroyImmediate(secondClip);
            }
        }

        [Test]
        public async Task ChannelPausePersistsForPendingAndFutureVoices()
        {
            var resources = new FakeResourceService();
            var clip = CreateClip("PausePending");
            var handle = new FakeAssetHandle<AudioClip>("PausePending", clip);
            var load = new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            resources.AssetLoader = (_, _) =>
            {
                started.SetResult(true);
                return load.Task;
            };
            var audio = new AudioService(resources, new TickDispatcher());

            try
            {
                audio.Pause(AudioChannel.Sfx, true);
                var pending = audio.PlayAsync("PausePending", AudioChannel.Sfx);
                await started.Task;
                load.SetResult(handle);
                var playback = await pending;

                Assert.IsTrue(playback.IsPaused);
                Assert.IsFalse(playback.IsPlaying);
                Assert.AreEqual(1, audio.ActiveVoices);
                Assert.AreEqual(0, handle.ReleaseCount);

                audio.Pause(AudioChannel.Sfx, false);
                Assert.IsFalse(playback.IsPaused);
                Assert.IsTrue(playback.IsPlaying);
            }
            finally
            {
                load.TrySetResult(handle);
                await audio.DisposeAsync();
                Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public async Task StopAllCancelsMatchingPendingPlaybackAndLeavesOtherChannels()
        {
            var resources = new FakeResourceService();
            var sfxClip = CreateClip("StopPendingSfx");
            var firstMusicClip = CreateClip("StopPendingMusicA");
            var secondMusicClip = CreateClip("StopPendingMusicB");
            var sfxHandle = new FakeAssetHandle<AudioClip>("StopPendingSfx", sfxClip);
            var firstMusicHandle = new FakeAssetHandle<AudioClip>("StopPendingMusicA", firstMusicClip);
            var secondMusicHandle = new FakeAssetHandle<AudioClip>("StopPendingMusicB", secondMusicClip);
            var sfxLoad = new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstMusicLoad = new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondMusicLoad = new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sfxStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstMusicStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondMusicStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            resources.AssetLoader = (key, _) =>
            {
                switch (key)
                {
                    case "StopPendingSfx":
                        sfxStarted.SetResult(true);
                        return sfxLoad.Task;
                    case "StopPendingMusicA":
                        firstMusicStarted.SetResult(true);
                        return firstMusicLoad.Task;
                    default:
                        secondMusicStarted.SetResult(true);
                        return secondMusicLoad.Task;
                }
            };
            var audio = new AudioService(resources, new TickDispatcher());
            Task<IAudioPlayback>? sfxRequest = null;
            Task<IAudioPlayback>? firstMusicRequest = null;
            Task<IAudioPlayback>? secondMusicRequest = null;

            try
            {
                sfxRequest = audio.PlayAsync("StopPendingSfx", AudioChannel.Sfx);
                await sfxStarted.Task;
                firstMusicRequest = audio.PlayMusicAsync("StopPendingMusicA");
                await firstMusicStarted.Task;

                audio.StopAll(AudioChannel.Sfx);
                sfxLoad.SetResult(sfxHandle);
                await AssertThrowsAsync<OperationCanceledException>(async () => await sfxRequest!, allowDerived: true);
                Assert.AreEqual(1, sfxHandle.ReleaseCount);
                Assert.IsFalse(firstMusicRequest!.IsCompleted);

                firstMusicLoad.SetResult(firstMusicHandle);
                var currentMusic = await firstMusicRequest;
                Assert.IsTrue(currentMusic.IsPlaying);

                secondMusicRequest = audio.PlayMusicAsync("StopPendingMusicB");
                await secondMusicStarted.Task;
                audio.StopAll(AudioChannel.Music);
                Assert.IsFalse(currentMusic.IsPlaying);
                Assert.AreEqual(1, firstMusicHandle.ReleaseCount);
                secondMusicLoad.SetResult(secondMusicHandle);
                await AssertThrowsAsync<OperationCanceledException>(async () => await secondMusicRequest!, allowDerived: true);
                Assert.AreEqual(1, secondMusicHandle.ReleaseCount);
                Assert.AreEqual(0, audio.ActiveVoices);
            }
            finally
            {
                sfxLoad.TrySetResult(sfxHandle);
                firstMusicLoad.TrySetResult(firstMusicHandle);
                secondMusicLoad.TrySetResult(secondMusicHandle);
                await ObserveAudioRequestAsync(sfxRequest);
                await ObserveAudioRequestAsync(firstMusicRequest);
                await ObserveAudioRequestAsync(secondMusicRequest);
                await audio.DisposeAsync();
                Object.DestroyImmediate(sfxClip);
                Object.DestroyImmediate(firstMusicClip);
                Object.DestroyImmediate(secondMusicClip);
            }
        }

        [Test]
        public async Task FailedVoicePreparationKeepsExistingVoiceAndDropsInvalidSource()
        {
            var resources = new FakeResourceService();
            var currentClip = CreateClip("TransactionCurrent");
            var failedClip = CreateClip("TransactionFailed");
            var retryClip = CreateClip("TransactionRetry");
            var currentHandle = new FakeAssetHandle<AudioClip>("TransactionCurrent", currentClip);
            var failedHandle = new FakeAssetHandle<AudioClip>("TransactionFailed", failedClip);
            var retryHandle = new FakeAssetHandle<AudioClip>("TransactionRetry", retryClip);
            resources.EnqueueAsset(currentHandle);
            resources.EnqueueAsset(failedHandle);
            resources.EnqueueAsset(retryHandle);
            var audio = new AudioService(resources, new TickDispatcher(), new AudioServiceOptions
            {
                MaxActiveVoices = 1,
                MaxVoicesPerChannel = 1,
                RetainedSourcesPerChannel = 1
            });

            try
            {
                var current = await audio.PlayAsync("TransactionCurrent", AudioChannel.Sfx,
                    new AudioPlaybackOptions { Priority = 10 });
                var invalidSource = new GameObject("InvalidTransactionalSource").AddComponent<AudioSource>();
                Object.DestroyImmediate(invalidSource.gameObject);
                var pools = (Dictionary<AudioChannel, ObjectPool<AudioSource>>)typeof(AudioService)
                    .GetField("_pools", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(audio)!;
                pools[AudioChannel.Sfx].Return(invalidSource);

                await AssertThrowsAsync<InvalidOperationException>(async () =>
                    await audio.PlayAsync("TransactionFailed", AudioChannel.Sfx,
                        new AudioPlaybackOptions { Priority = 200 }));

                Assert.IsTrue(current.IsPlaying);
                Assert.AreEqual(1, audio.ActiveVoices);
                Assert.AreEqual(0, currentHandle.ReleaseCount);
                Assert.AreEqual(1, failedHandle.ReleaseCount);
                Assert.AreEqual(0, pools[AudioChannel.Sfx].Count);

                var retry = await audio.PlayAsync("TransactionRetry", AudioChannel.Sfx,
                    new AudioPlaybackOptions { Priority = 200 });
                Assert.IsFalse(current.IsPlaying);
                Assert.IsTrue(retry.IsPlaying);
                Assert.AreEqual(1, currentHandle.ReleaseCount);
                Assert.AreEqual(0, retryHandle.ReleaseCount);
            }
            finally
            {
                await audio.DisposeAsync();
                Object.DestroyImmediate(currentClip);
                Object.DestroyImmediate(failedClip);
                Object.DestroyImmediate(retryClip);
            }
        }

        [Test]
        public async Task ExternallyStoppedLoopingVoiceIsReleasedOnUpdate()
        {
            var resources = new FakeResourceService();
            var clip = CreateClip("ExternallyStoppedLoop");
            var handle = new FakeAssetHandle<AudioClip>("ExternallyStoppedLoop", clip);
            resources.EnqueueAsset(handle);
            var audio = new AudioService(resources, new TickDispatcher());

            try
            {
                var playback = await audio.PlayAsync("ExternallyStoppedLoop", AudioChannel.Sfx,
                    new AudioPlaybackOptions { Priority = 128 });
                PlaybackSource(playback).loop = true;
                PlaybackSource(playback).Stop();

                Assert.IsFalse(playback.IsPlaying);
                audio.OnUpdate(0.1f);
                Assert.AreEqual(0, audio.ActiveVoices);
                Assert.AreEqual(1, handle.ReleaseCount);
                playback.Stop();
                Assert.AreEqual(1, handle.ReleaseCount);
            }
            finally
            {
                await audio.DisposeAsync();
                Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public async Task ConcurrentPreloadsRespectConfiguredLimit()
        {
            var resources = new FakeResourceService();
            var clips = new[] { CreateClip("ConcurrentA"), CreateClip("ConcurrentB"), CreateClip("ConcurrentC") };
            var handles = new[]
            {
                new FakeAssetHandle<AudioClip>("ConcurrentA", clips[0]),
                new FakeAssetHandle<AudioClip>("ConcurrentB", clips[1]),
                new FakeAssetHandle<AudioClip>("ConcurrentC", clips[2])
            };
            var gates = new[]
            {
                new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            var started = new[]
            {
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            var sync = new object();
            var loadIndex = 0;
            var concurrent = 0;
            var maximumConcurrent = 0;
            resources.AssetLoader = async (_, _) =>
            {
                int index;
                lock (sync)
                {
                    index = loadIndex++;
                    concurrent++;
                    maximumConcurrent = Math.Max(maximumConcurrent, concurrent);
                }
                started[index].SetResult(true);
                try
                {
                    return await gates[index].Task;
                }
                finally
                {
                    lock (sync)
                        concurrent--;
                }
            };
            var audio = new AudioService(resources, new TickDispatcher(), new AudioServiceOptions
            {
                MaxConcurrentPreloads = 2
            });

            try
            {
                var preload = audio.PreloadAsync(new[] { "ConcurrentA", "ConcurrentB", "ConcurrentC" });
                await started[0].Task;
                await started[1].Task;
                Assert.AreEqual(2, loadIndex);

                gates[0].SetResult(handles[0]);
                await started[2].Task;
                gates[1].SetResult(handles[1]);
                gates[2].SetResult(handles[2]);
                await preload;

                Assert.AreEqual(2, maximumConcurrent);
                Assert.AreEqual(0, concurrent);
                Assert.AreEqual(3, audio.Stats.PreloadedClips);
                Assert.IsTrue(handles.All(handle => handle.ReleaseCount == 0));
            }
            finally
            {
                foreach (var gate in gates)
                    gate.TrySetResult(handles[Array.IndexOf(gates, gate)]);
                await audio.DisposeAsync();
                foreach (var clip in clips)
                    Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public async Task PendingOperationLimitRejectsExcessWork()
        {
            var resources = new FakeResourceService();
            var clip = CreateClip("PendingLimit");
            var handle = new FakeAssetHandle<AudioClip>("PendingLimit", clip);
            var load = new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            resources.AssetLoader = (_, _) =>
            {
                started.SetResult(true);
                return load.Task;
            };
            var audio = new AudioService(resources, new TickDispatcher(), new AudioServiceOptions
            {
                MaxPendingOperations = 1
            });

            try
            {
                var first = audio.PlayAsync("PendingLimit", AudioChannel.Sfx);
                await started.Task;
                var rejected = audio.PlayAsync("PendingLimit", AudioChannel.Sfx);
                var exception = Assert.ThrowsAsync<AudioOperationLimitException>(async () => await rejected);

                Assert.AreEqual(1, exception!.PendingOperations);
                Assert.AreEqual(1, exception.MaximumOperations);
                Assert.AreEqual(1, audio.Stats.PendingOperations);

                load.SetResult(handle);
                await first;
            }
            finally
            {
                load.TrySetResult(handle);
                await audio.DisposeAsync();
                Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public async Task VolumeAndMuteSettingsApplyToActiveAndFutureVoices()
        {
            var resources = new FakeResourceService();
            var sfxClip = CreateClip("SettingsSfx");
            var uiClip = CreateClip("SettingsUi");
            var futureClip = CreateClip("SettingsFuture");
            var sfxHandle = new FakeAssetHandle<AudioClip>("SettingsSfx", sfxClip);
            var uiHandle = new FakeAssetHandle<AudioClip>("SettingsUi", uiClip);
            var futureHandle = new FakeAssetHandle<AudioClip>("SettingsFuture", futureClip);
            resources.EnqueueAsset(sfxHandle);
            resources.EnqueueAsset(uiHandle);
            resources.EnqueueAsset(futureHandle);
            var audio = new AudioService(resources, new TickDispatcher());

            try
            {
                var sfx = await audio.PlayAsync("SettingsSfx", AudioChannel.Sfx);
                var ui = await audio.PlayAsync("SettingsUi", AudioChannel.UI);

                audio.SetVolume(AudioChannel.Sfx, 0.25f);
                Assert.AreEqual(0.25f, PlaybackSource(sfx).volume, 0.0001f);
                Assert.AreEqual(1f, PlaybackSource(ui).volume, 0.0001f);

                audio.SetMuted(AudioChannel.Sfx, true);
                Assert.AreEqual(0f, PlaybackSource(sfx).volume, 0.0001f);
                audio.SetMuted(AudioChannel.Sfx, false);
                Assert.AreEqual(0.25f, PlaybackSource(sfx).volume, 0.0001f);

                audio.SetVolume(AudioChannel.Voice, 2f);
                audio.SetMuted(AudioChannel.Voice, true);
                var future = await audio.PlayAsync("SettingsFuture", AudioChannel.Voice);
                Assert.AreEqual(0f, PlaybackSource(future).volume, 0.0001f);

                Assert.Throws<ArgumentOutOfRangeException>(() => audio.SetVolume(AudioChannel.UI, float.NaN));
                audio.SetMixerGroup(AudioChannel.UI, null);
                Assert.IsNull(PlaybackSource(ui).outputAudioMixerGroup);
            }
            finally
            {
                await audio.DisposeAsync();
                Object.DestroyImmediate(sfxClip);
                Object.DestroyImmediate(uiClip);
                Object.DestroyImmediate(futureClip);
            }
        }

        [Test]
        public async Task BackgroundPlaybackAndDisposalCompleteOnMainThread()
        {
            var resources = new FakeResourceService();
            var clip = CreateClip("BackgroundPlayback");
            var handle = new FakeAssetHandle<AudioClip>("BackgroundPlayback", clip);
            resources.EnqueueAsset(handle);
            var audio = new AudioService(resources, new TickDispatcher());

            try
            {
                var request = Task.Run(() => audio.PlayAsync("BackgroundPlayback", AudioChannel.Sfx));
                var playback = (IAudioPlayback)await AwaitResultAsync(request);
                Assert.IsTrue(playback.IsPlaying);
                Assert.AreEqual(1, audio.ActiveVoices);

                var disposal = Task.Run(() => audio.DisposeAsync().AsTask());
                await disposal;
                Assert.AreEqual(0, audio.ActiveVoices);
                Assert.IsFalse(playback.IsPlaying);
                Assert.AreEqual(1, handle.ReleaseCount);
            }
            finally
            {
                await audio.DisposeAsync();
                Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public async Task AudioModuleShutdownCleansUpWhenTokenAlreadyCanceled()
        {
            var resources = new FakeResourceService();
            var services = new ServiceContainer();
            services.RegisterInstance<IResourceService>(resources);
            services.RegisterInstance(new TickDispatcher());
            var module = new AudioModule();
            module.ConfigureServices(services);
            var service = services.Resolve<IAudioService>();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            try
            {
                await AssertThrowsAsync<OperationCanceledException>(
                    async () => await module.ShutdownAsync(cancellation.Token), allowDerived: true);
                await AssertThrowsAsync<ObjectDisposedException>(async () =>
                    await service.PlayAsync("AfterShutdown", AudioChannel.Sfx));
                await module.ShutdownAsync(CancellationToken.None);
            }
            finally
            {
                services.Dispose();
            }
        }

        [Test]
        public async Task MusicCancellationCallbackCanDisposeService()
        {
            var resources = new FakeResourceService();
            var clip = CreateClip("CancelCallbackMusic");
            var handle = new FakeAssetHandle<AudioClip>("CancelCallbackMusic", clip);
            var load = new TaskCompletionSource<IAssetHandle<AudioClip>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var disposalStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            AudioService audio = null!;
            resources.AssetLoader = (key, token) =>
            {
                if (key != "CancelCallbackMusic")
                    return Task.FromException<IAssetHandle<AudioClip>>(new InvalidOperationException("The replacement request should have been canceled."));
                token.Register(() =>
                {
                    audio.Dispose();
                    disposalStarted.TrySetResult(true);
                });
                started.SetResult(true);
                return load.Task;
            };
            audio = new AudioService(resources, new TickDispatcher());
            Task<IAudioPlayback>? firstRequest = null;
            Task<IAudioPlayback>? replacementRequest = null;

            try
            {
                firstRequest = audio.PlayMusicAsync("CancelCallbackMusic");
                await started.Task;
                replacementRequest = Task.Run(() => audio.PlayMusicAsync("CancelCallbackReplacement"));
                await disposalStarted.Task;

                Exception? replacementFailure = null;
                try
                {
                    await replacementRequest!;
                }
                catch (Exception exception)
                {
                    replacementFailure = exception;
                }
                Assert.That(replacementFailure, Is.InstanceOf<OperationCanceledException>(), replacementFailure?.ToString());
                load.SetResult(handle);
                await AssertThrowsAsync<OperationCanceledException>(async () => await firstRequest!, allowDerived: true);
                Assert.AreEqual(1, handle.ReleaseCount);
                await audio.DisposeAsync();
                Assert.AreEqual(0, audio.ActiveVoices);
            }
            finally
            {
                load.TrySetResult(handle);
                await ObserveAudioRequestAsync(firstRequest);
                await ObserveAudioRequestAsync(replacementRequest);
                await audio.DisposeAsync();
                Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public void MainThreadRejectsBackgroundInitializationAndPumping()
        {
            var initialize = Assert.Throws<InvalidOperationException>(() => Task.Run(() =>
                MainThread.Initialize()).GetAwaiter().GetResult());
            var pump = Assert.Throws<InvalidOperationException>(() => Task.Run(() =>
                MainThread.Pump()).GetAwaiter().GetResult());

            StringAssert.Contains("Unity main thread", initialize!.Message);
            StringAssert.Contains("registered Unity main thread", pump!.Message);
        }

        [Test]
        public void MainThreadPostFromBackgroundRunsOnMainThread()
        {
            var posted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var observedMainThread = false;
            Task.Run(() =>
            {
                MainThread.Post(() => observedMainThread = MainThread.IsMainThread);
                posted.SetResult(true);
            }).GetAwaiter().GetResult();

            posted.Task.GetAwaiter().GetResult();
            MainThread.Pump();
            Assert.IsTrue(observedMainThread);
        }

        [Test]
        public void AudioOptionsValidatePendingAndPreloadLimits()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new AudioService(
                new FakeResourceService(), new TickDispatcher(),
                new AudioServiceOptions { MaxPendingOperations = 0 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => new AudioService(
                new FakeResourceService(), new TickDispatcher(),
                new AudioServiceOptions { MaxConcurrentPreloads = 0 }));
        }

        [Test]
        public void AudioServiceRejectsBackgroundThreadConstruction()
        {
            var exception = Assert.Throws<InvalidOperationException>(() => Task.Run(() =>
                new AudioService(new FakeResourceService(), new TickDispatcher())).GetAwaiter().GetResult());

            StringAssert.Contains("constructed on the Unity main thread", exception!.Message);
        }

        [Test]
        public async Task AudioControlsRejectBackgroundThreadAccess()
        {
            var audio = new AudioService(new FakeResourceService(), new TickDispatcher());
            try
            {
                Assert.Throws<InvalidOperationException>(() => Task.Run(() =>
                    audio.SetVolume(AudioChannel.Sfx, 0.5f)).GetAwaiter().GetResult());
            }
            finally
            {
                await audio.DisposeAsync();
            }
        }

        [Test]
        public void ReenableRestoresOnlyTheMapsEnabledWhenInputWasDisabled()
        {
            var actions = ScriptableObject.CreateInstance<InputActionAsset>();
            var gameplay = actions.AddActionMap("Gameplay");
            var ui = actions.AddActionMap("UI");
            gameplay.AddAction("GameplayAction");
            ui.AddAction("UIAction");
            gameplay.Enable();
            ui.Enable();
            using var events = new EventBus();
            var input = new InputService(actions, new TickDispatcher(), events);

            try
            {
                input.SwitchMap("Gameplay");
                Assert.IsTrue(gameplay.enabled);
                Assert.IsFalse(ui.enabled);

                input.SetInputEnabled(false);
                input.SetInputEnabled(true);

                Assert.IsTrue(gameplay.enabled);
                Assert.IsFalse(ui.enabled);
                Assert.AreEqual("Gameplay", input.CurrentMap);
            }
            finally
            {
                input.Dispose();
                actions.Disable();
                Object.DestroyImmediate(actions);
            }
        }

        [Test]
        public void InputDisposeRestoresConstructionTimeMapStatesIndividually()
        {
            var actions = ScriptableObject.CreateInstance<InputActionAsset>();
            var gameplay = actions.AddActionMap("Gameplay");
            var ui = actions.AddActionMap("UI");
            gameplay.AddAction("GameplayAction");
            ui.AddAction("UIAction");
            gameplay.Enable();
            using var events = new EventBus();
            var input = new InputService(actions, new TickDispatcher(), events);

            try
            {
                input.SwitchMap("UI");
                Assert.IsFalse(gameplay.enabled);
                Assert.IsTrue(ui.enabled);

                // Maps added after construction are not owned by the service's restore snapshot.
                var laterMap = actions.AddActionMap("Later");
                laterMap.AddAction("LaterAction");
                laterMap.Enable();

                input.Dispose();
                input.Dispose();

                Assert.IsTrue(gameplay.enabled);
                Assert.IsFalse(ui.enabled);
                Assert.IsTrue(laterMap.enabled);
            }
            finally
            {
                actions.Disable();
                Object.DestroyImmediate(actions);
            }
        }

        [Test]
        public async Task SceneUnloadFailureCanBeRetriedAndModuleShutdownDisposesService()
        {
            var scene = SceneManager.GetActiveScene();
            var handle = new FakeSceneHandle(scene);
            var resources = new FakeResourceService();
            resources.EnqueueScene(handle);
            var services = new ServiceContainer();
            services.RegisterInstance<IResourceService>(resources);
            var module = new SceneModule();
            module.ConfigureServices(services);
            var service = services.Resolve<ISceneService>();

            try
            {
                Assert.AreEqual(scene, await service.LoadAsync("TestScene", LoadSceneMode.Additive));
                Assert.ThrowsAsync<InvalidOperationException>(() => service.UnloadAsync(scene));
                Assert.AreEqual(1, handle.UnloadCount);

                await service.UnloadAsync(scene);
                Assert.AreEqual(2, handle.UnloadCount);

                await module.ShutdownAsync(CancellationToken.None);
                Assert.ThrowsAsync<ObjectDisposedException>(() => service.LoadAsync("TestScene", LoadSceneMode.Additive));
            }
            finally
            {
                services.Dispose();
            }
        }

        [Test]
        public async Task ClosingPanelWithThrowingOnCloseReleasesLeaseAndRestoresPreviousPanel()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            var firstLease = new FakeLease("First");
            var secondLease = new FakeLease("Second");
            backend.Enqueue(firstLease);
            backend.Enqueue(secondLease);

            var first = await ui.PushAsync<TestPanel>("First");
            var second = await ui.PushAsync<TestPanel>("Second");
            second.ThrowOnClose = true;

            Assert.ThrowsAsync<InvalidOperationException>(async () => await ui.CloseAsync(second));

            Assert.AreEqual(1, secondLease.ReleaseCount);
            Assert.AreSame(first, ui.CurrentPanel);
            Assert.IsTrue(first.IsActive);
            Assert.AreEqual(1, first.RevealCount);
            Assert.AreEqual(1, ui.PanelStack.Count);
        }

        [Test]
        public async Task PushingPanelWithThrowingOnOpenRollsBackAndRestoresPreviousPanel()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            backend.Enqueue(new FakeLease("First"));
            var secondLease = new FakeLease("Second");
            backend.Enqueue(secondLease);

            var first = await ui.PushAsync<TestPanel>("First");
            Assert.ThrowsAsync<InvalidOperationException>(async () => await ui.PushAsync<TestPanel>("Second", new UIPanelOptions
            {
                Factory = _ => new TestPanel { ThrowOnOpen = true }
            }));

            Assert.AreEqual(1, secondLease.ReleaseCount);
            Assert.AreSame(first, ui.CurrentPanel);
            Assert.IsTrue(first.IsActive);
            Assert.AreEqual(2, first.FocusCount);
            Assert.AreEqual(1, ui.PanelStack.Count);
        }

        [Test]
        public async Task UiDisposeReleasesPanelLeasesSynchronously()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            var ui = new UIService(events, backend);
            var lease = new FakeLease("Idle");
            backend.Enqueue(lease);

            await ui.PushAsync<TestPanel>("Idle");
            ui.Dispose();

            Assert.AreEqual(1, lease.ReleaseCount);
            Assert.IsNull(ui.CurrentPanel);
            await ui.DisposeAsync();
        }

        [Test]
        public async Task UiDisposalAggregatesErrorsAndReleasesEveryPanelLease()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            var ui = new UIService(events, backend);
            var firstLease = new FakeLease("First");
            var secondLease = new FakeLease("Second");
            backend.Enqueue(firstLease);
            backend.Enqueue(secondLease);

            var first = await ui.PushAsync<TestPanel>("First");
            var second = await ui.PushAsync<TestPanel>("Second");
            first.ThrowOnDestroy = true;
            second.ThrowOnDestroy = true;

            var disposal = ui.DisposeAsync();
            var exception = Assert.ThrowsAsync<AggregateException>(async () => await disposal);
            var repeated = ui.DisposeAsync();

            Assert.AreEqual(2, exception!.InnerExceptions.Count);
            Assert.AreSame(disposal.AsTask(), repeated.AsTask());
            Assert.ThrowsAsync<AggregateException>(async () => await repeated);
            Assert.AreEqual(1, firstLease.ReleaseCount);
            Assert.AreEqual(1, secondLease.ReleaseCount);
            Assert.IsNull(ui.CurrentPanel);
            Assert.IsEmpty(ui.PanelStack);
        }

        [Test]
        public async Task PushCompletingAfterUiDisposalReleasesInstantiatedLease()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            var lease = new FakeLease("Pending");
            var instantiation = new TaskCompletionSource<IUIViewLease>(TaskCreationOptions.RunContinuationsAsynchronously);
            backend.PendingLoad = instantiation.Task;

            var push = ui.PushAsync<TestPanel>("Pending");
            var disposal = ui.DisposeAsync();
            instantiation.SetResult(lease);

            await AssertThrowsAsync<ObjectDisposedException>(async () => await push);
            await disposal;

            Assert.AreEqual(1, lease.ReleaseCount);
            Assert.IsNull(ui.CurrentPanel);
            Assert.IsEmpty(ui.PanelStack);
        }

        [Test]
        public async Task CloseCompletingAfterUiDisposalDoesNotReleaseTwice()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            var ui = new UIService(events, backend);
            var lease = new FakeLease("Closing");
            backend.Enqueue(lease);
            var panel = await ui.PushAsync<TestPanel>("Closing");
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            panel.CloseCompletion = completion.Task;

            var close = ui.CloseAsync(panel);
            var disposal = ui.DisposeAsync();
            completion.SetResult(true);

            await AssertThrowsAsync<ObjectDisposedException>(() => close);
            await disposal;
            Assert.AreEqual(1, lease.ReleaseCount);
            Assert.IsNull(ui.CurrentPanel);
            Assert.IsEmpty(ui.PanelStack);
        }

        private static object CreateAudioService(IResourceService resources)
            => Activator.CreateInstance(AudioServiceType, resources, new TickDispatcher())!;

        private static object AudioChannelValue(string name) => Enum.Parse(AudioChannelType, name);

        private static Task InvokeTask(object target, string methodName, params object?[] arguments)
            => (Task)Invoke(target, methodName, arguments)!;

        private static object? Invoke(object target, string methodName, params object?[] arguments)
        {
            var method = target.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .Single(candidate => candidate.Name == methodName && candidate.GetParameters().Length == arguments.Length);
            return method.Invoke(target, arguments);
        }

        private static async Task AssertThrowsAsync<T>(Func<Task> action, bool allowDerived = false) where T : Exception
        {
            Exception? caught = null;
            try
            {
                await action();
            }
            catch (Exception exception)
            {
                caught = exception;
            }
            Assert.That(caught, allowDerived ? Is.InstanceOf<T>() : Is.TypeOf<T>());
        }

        private static async Task<object> AwaitResultAsync(Task task)
        {
            await task;
            return task.GetType().GetProperty("Result")!.GetValue(task)!;
        }

        private static bool PlaybackProperty(object playback, string propertyName)
            => (bool)playback.GetType().GetProperty(propertyName)!.GetValue(playback)!;

        private static AudioSource PlaybackSource(object playback)
            => (AudioSource)playback.GetType().GetProperty("Source")!.GetValue(playback)!;

        private static async Task ObserveAudioRequestAsync(Task<IAudioPlayback>? request)
        {
            if (request == null)
                return;
            try
            {
                await request;
            }
            catch
            {
            }
        }

        private static int ActiveVoices(object audio)
            => (int)audio.GetType().GetProperty("ActiveVoices")!.GetValue(audio)!;

        private static AudioClip CreateClip(string name)
        {
            var clip = AudioClip.Create(name, 1, 1, 44100, false);
            clip.SetData(new[] { 0f }, 0);
            return clip;
        }

        public sealed class TestPanel : UIPanel
        {
            public bool ThrowOnClose { get; set; }
            public bool ThrowOnOpen { get; set; }
            public bool ThrowOnDestroy { get; set; }
            public Task? CloseCompletion { get; set; }
            public int FocusCount { get; private set; }
            public int RevealCount { get; private set; }

            protected override Task OnOpenAsync()
            {
                if (ThrowOnOpen)
                    return Task.FromException(new InvalidOperationException("OnOpen failed."));
                return Task.CompletedTask;
            }

            protected override Task OnCloseAsync()
                => CloseCompletion ?? (ThrowOnClose
                    ? Task.FromException(new InvalidOperationException("OnClose failed."))
                    : Task.CompletedTask);

            protected override Task OnRevealAsync()
            {
                RevealCount++;
                return Task.CompletedTask;
            }

            protected override void OnFocusGained() => FocusCount++;

            protected override void OnDestroy()
            {
                if (ThrowOnDestroy)
                    throw new InvalidOperationException("OnDestroy failed.");
            }
        }

        private sealed class FakeBackend : IUIBackend
        {
            private readonly Queue<IUIViewLease> _leases = new();
            private readonly FakeHost _pool = new("[Pool]");

            public string Id => "Fake";
            public string DefaultPanelLayer => "Default";
            public string DefaultWidgetLayer => "HUD";
            public IUIViewHost PoolRoot => _pool;
            public Task<IUIViewLease>? PendingLoad { get; set; }

            public void Enqueue(IUIViewLease lease) => _leases.Enqueue(lease);

            public Task<IUIViewLease> InstantiateAsync(string address, string layerId, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return PendingLoad ?? Task.FromResult(_leases.Dequeue());
            }

            public IUIViewLease CreateHost(string name, string layerId) => new FakeLease(name);
            public void Dispose() { }
        }

        private sealed class FakeLease : IUIViewLease
        {
            private int _released;

            public FakeLease(string name) => Host = new FakeHost(name);

            public IUIViewHost Host { get; }
            public int ReleaseCount => Volatile.Read(ref _released);
            public bool IsReleased => ReleaseCount != 0;

            public void Dispose() => Interlocked.Exchange(ref _released, 1);
        }

        private sealed class FakeHost : IUIViewHost
        {
            private readonly Dictionary<string, IUIViewHost> _children = new();

            public FakeHost(string name) => Name = name;

            public object Native => this;
            public string Name { get; set; }
            public bool IsActive { get; private set; } = true;
            public bool IsVisible { get; private set; } = true;
            public bool IsInteractable { get; private set; } = true;
            public IUIViewHost? Parent { get; private set; }
            public string Layer { get; private set; } = string.Empty;
            public int SiblingOrder { get; private set; }
            public Vector2 LocalPosition { get; private set; }
            public Vector3 WorldPosition { get; private set; }
            public Vector3 ScreenPosition { get; private set; }

            public void AddChild(string name, IUIViewHost child) => _children[name] = child;

            public IUIViewHost? FindChild(string path) => _children.GetValueOrDefault(path);

            public void SetParent(IUIViewHost? parent) => Parent = parent;
            public void SetActive(bool active) => IsActive = active;
            public void SetVisible(bool visible) => IsVisible = visible;
            public void SetInteractable(bool interactable) => IsInteractable = interactable;

            public void SetLayer(string layerId, int siblingOrder)
            {
                Layer = layerId;
                SiblingOrder = siblingOrder;
            }

            public void SetLocalPosition(Vector2 position) => LocalPosition = position;
            public void SetWorldPosition(Vector3 position) => WorldPosition = position;
            public void SetScreenPosition(Vector3 screenPosition, Camera? camera, Vector2 offset)
                => ScreenPosition = screenPosition + new Vector3(offset.x, offset.y, 0f);
        }

        private sealed class FakeResourceService : IResourceService
        {
            private readonly Queue<IAssetHandle<AudioClip>> _assets = new();
            private readonly Queue<Exception> _assetFailures = new();
            private readonly Queue<IObjectHandle<GameObject>> _objects = new();
            private readonly Queue<ISceneHandle> _scenes = new();

            public ResourceServiceStats Stats { get; } = new();
            public int AssetLoadCount => Volatile.Read(ref _assetLoadCount);
            public Func<string, CancellationToken, Task<IAssetHandle<AudioClip>>>? AssetLoader { get; set; }
            public Func<string, Transform?, CancellationToken, Task<IObjectHandle<GameObject>>>? ObjectLoader { get; set; }
            private int _assetLoadCount;

            public void EnqueueAsset(IAssetHandle<AudioClip> handle) => _assets.Enqueue(handle);

            public void EnqueueAssetFailure(Exception exception) => _assetFailures.Enqueue(exception);

            public void EnqueueObject(IObjectHandle<GameObject> handle) => _objects.Enqueue(handle);

            public void EnqueueScene(ISceneHandle handle) => _scenes.Enqueue(handle);

            public async Task<IAssetHandle<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken = default) where T : Object
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (typeof(T) != typeof(AudioClip))
                    throw new NotSupportedException("This fake only supplies audio assets.");

                Interlocked.Increment(ref _assetLoadCount);
                if (AssetLoader != null)
                    return (IAssetHandle<T>)(object)await AssetLoader(key, cancellationToken);
                if (_assetFailures.Count > 0)
                    return await Task.FromException<IAssetHandle<T>>(_assetFailures.Dequeue());
                return (IAssetHandle<T>)(object)_assets.Dequeue();
            }

            public async Task<IObjectHandle<GameObject>> InstantiateAsync(
                string key, Transform? parent = null, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ObjectLoader != null)
                    return await ObjectLoader(key, parent, cancellationToken);
                return _objects.Dequeue();
            }

            public Task<ISceneHandle> LoadSceneAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken = default)
                => Task.FromResult(_scenes.Dequeue());

            public Task PreloadAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();
        }

        private sealed class FakeSceneHandle : ISceneHandle
        {
            private int _unloadCount;

            public FakeSceneHandle(Scene scene) => Scene = scene;

            public string Key => "TestScene";
            public Scene Scene { get; }
            public bool IsReleased => Volatile.Read(ref _unloadCount) >= 2;
            public int UnloadCount => Volatile.Read(ref _unloadCount);

            public Task UnloadAsync()
            {
                if (Interlocked.Increment(ref _unloadCount) == 1)
                    return Task.FromException(new IOException("The first unload attempt failed."));
                return Task.CompletedTask;
            }

            public void Dispose() { }
        }

        private sealed class FakeAssetHandle<T> : IAssetHandle<T> where T : Object
        {
            private readonly T _asset;
            private readonly Action? _onAssetAccess;
            private int _assetAccessed;
            private int _released;

            public FakeAssetHandle(string key, T asset, Action? onAssetAccess = null)
            {
                Key = key;
                _asset = asset;
                _onAssetAccess = onAssetAccess;
            }

            public string Key { get; }
            public T Asset
            {
                get
                {
                    if (Interlocked.Exchange(ref _assetAccessed, 1) == 0)
                        _onAssetAccess?.Invoke();
                    return _asset;
                }
            }
            public int ReleaseCount => Volatile.Read(ref _released);
            public bool IsReleased => ReleaseCount != 0;

            public void Dispose() => Interlocked.Exchange(ref _released, 1);
        }

        private sealed class FakeObjectHandle : IObjectHandle<GameObject>
        {
            private int _released;

            public FakeObjectHandle(GameObject instance) => Instance = instance;

            public string Key => "UI/TestPanel";
            public GameObject Instance { get; }
            public int ReleaseCount => Volatile.Read(ref _released);
            public bool IsReleased => ReleaseCount != 0;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                    return;
                if (Instance != null)
                    Object.DestroyImmediate(Instance);
            }
        }
    }
}

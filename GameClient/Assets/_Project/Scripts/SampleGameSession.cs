#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Data;
using Frame.Gameplay;
using Frame.Input;
using Frame.Localization;

namespace Game.Client
{
    /// <summary>
    /// 示例会话。演示三件事：把 Tickable 用作轻量输入轮询、用单个槽位串行化异步存档操作、
    /// 以及把经济余额与本地存档组合成一份可验证的玩家档案。
    /// </summary>
    /// <remarks>
    /// 并发模型：同一时刻只允许一个存档/读档操作在跑。并发的第二个请求会直接拿到第一个的 Task，
    /// 而不是排队 —— 对「保存」这种幂等操作，复用结果比排队更符合用户预期（连点保存只写一次）。
    /// <para>
    /// 状态位 <see cref="HasUnsavedChanges"/> 与 <see cref="HasValidSaveState"/> 是关闭流程是否补存档的依据：
    /// 读档失败或从未读档时前者为 false，避免用空数据覆盖玩家的有效存档。
    /// </para>
    /// <para>
    /// 所有存档操作都经由 <see cref="ISaveService"/>，本类不直接触碰文件系统，
    /// 这样换存储后端（本地/云）时示例代码无需改动。
    /// </para>
    /// </remarks>
    public sealed class SampleGameSession : Tickable, IDisposable
    {
        /// <summary>货币标识。与 <see cref="EconomyService"/> 中的键一致。</summary>
        public const string Currency = "coin";

        /// <summary>存档槽位名。</summary>
        public const string SaveSlot = "sample-profile";

        /// <summary>存档结构版本，供存档服务做迁移判断。</summary>
        public const int SchemaVersion = 1;

        /// <summary>每次点击「赚取」增加的金币数。</summary>
        public const long EarnAmount = 10;

        /// <summary>Tick 调度器。</summary>
        private readonly TickDispatcher _ticks;

        /// <summary>存档服务。</summary>
        private readonly ISaveService _saves;

        /// <summary>经济服务。金币余额的唯一真相来源。</summary>
        private readonly IEconomyService _economy;

        /// <summary>输入服务。用于轮询取消键。</summary>
        private readonly IInputService _input;

        /// <summary>本地化服务。用于切换语言。</summary>
        private readonly ILocalizationService _localization;

        /// <summary>保护在途操作句柄与完成源的锁。</summary>
        private readonly object _operationGate = new();

        /// <summary>当前在途操作的完成源；没有在途操作时为 null。</summary>
        private TaskCompletionSource<bool>? _pendingCompletion;

        /// <summary>当前在途操作的 Task；用于去重与关闭时等待。</summary>
        private Task? _pendingOperation;

        /// <summary>历史累计赚取金币。金币余额由经济服务持有，这里只记累计值。</summary>
        private long _totalEarned;

        /// <summary>是否存在尚未写盘的变更。</summary>
        private bool _hasUnsavedChanges;

        /// <summary>是否已成功读档（或确认无档可读），决定关闭时能否安全保存。</summary>
        private bool _hasValidSaveState;

        /// <summary>是否已释放。用 volatile 保证 Tick 线程能及时看到。</summary>
        private volatile bool _disposed;

        /// <summary>创建会话并注册 Tick。</summary>
        /// <param name="ticks">Tick 调度器。</param>
        /// <param name="saves">存档服务。</param>
        /// <param name="economy">经济服务。</param>
        /// <param name="input">输入服务。</param>
        /// <param name="localization">本地化服务。</param>
        /// <exception cref="ArgumentNullException">任一依赖为 null。</exception>
        public SampleGameSession(
            TickDispatcher ticks,
            ISaveService saves,
            IEconomyService economy,
            IInputService input,
            ILocalizationService localization)
        {
            _ticks = ticks ?? throw new ArgumentNullException(nameof(ticks));
            _saves = saves ?? throw new ArgumentNullException(nameof(saves));
            _economy = economy ?? throw new ArgumentNullException(nameof(economy));
            _input = input ?? throw new ArgumentNullException(nameof(input));
            _localization = localization ?? throw new ArgumentNullException(nameof(localization));

            // 注册后每帧轮询取消键；顺序 10 只要求早于界面刷新即可。
            _ticks.Register(this);
        }

        /// <summary>Tick 顺序。</summary>
        public override int TickOrder => 10;

        /// <summary>当前金币余额，直接读经济服务，避免在会话里维护第二份真相。</summary>
        public long Coins => _economy.GetBalance(Currency);

        /// <summary>历史累计赚取金币。</summary>
        public long TotalEarned => _totalEarned;

        /// <summary>是否有存档/读档操作正在进行。</summary>
        public bool IsBusy
        {
            get
            {
                // 在途 Task 可能已同步完成，必须同时判断 IsCompleted，否则按钮会一直处于禁用态。
                lock (_operationGate)
                    return _pendingOperation is { IsCompleted: false };
            }
        }

        /// <summary>是否存在未保存的变更。</summary>
        public bool HasUnsavedChanges => _hasUnsavedChanges;

        /// <summary>存档状态是否有效（成功读档或确认无档）。</summary>
        public bool HasValidSaveState => _hasValidSaveState;

        /// <summary>当前在途操作；供关闭流程等待。仅程序集内可见。</summary>
        internal Task? PendingOperation
        {
            get
            {
                lock (_operationGate)
                    return _pendingOperation;
            }
        }

        /// <summary>用于界面展示的状态文案键，随操作结果变化。</summary>
        public string StatusKey { get; private set; } = "status.new_game";

        /// <summary>数据变化通知。界面订阅后刷新余额与按钮可用性。</summary>
        public event Action? Changed;

        /// <summary>赚取金币。余额或累计值溢出时回滚到操作前状态并上报失败。</summary>
        /// <exception cref="OverflowException">累计收益或余额超过 <see cref="long.MaxValue"/>。</exception>
        public void Earn()
        {
            ThrowIfDisposed();

            // 存档/读档期间不接受玩法操作，避免「正在写盘时余额又变了」导致存档内容不一致。
            if (IsBusy)
                return;

            try
            {
                // 先算累计值再发放：checked 让溢出在真正改动经济状态之前就抛出。
                var totalEarned = checked(_totalEarned + EarnAmount);

                // Grant 内部同样用 checked 防溢出；两者都通过后才提交累计值，保证不会只改一半。
                _economy.Grant(Currency, EarnAmount);
                _totalEarned = totalEarned;
                _hasUnsavedChanges = true;
                StatusKey = "status.earned";
                NotifyChanged();
            }
            catch (OverflowException)
            {
                // 这里已经处于溢出边界，无法「补偿」；只更新提示并把异常交给界面层记录。
                StatusKey = "status.earn_failed";
                NotifyChanged();
                throw;
            }
        }

        /// <summary>发起保存。已有在途操作时直接返回该操作，实现「连点只写一次」。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>表示保存完成的任务。</returns>
        public Task SaveAsync(CancellationToken cancellationToken = default)
        {
            TaskCompletionSource<bool> completion;
            Task operation;
            lock (_operationGate)
            {
                ThrowIfDisposed();

                // 单槽位串行化：复用正在进行的操作，而不是排队或并行写同一槽位。
                if (_pendingOperation is { IsCompleted: false })
                    return _pendingOperation;
                cancellationToken.ThrowIfCancellationRequested();

                // RunContinuationsAsynchronously：避免等待方在持锁或写盘线程上同步执行后续逻辑。
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingCompletion = completion;
                operation = completion.Task;
                _pendingOperation = operation;
            }

            // 锁外通知界面进入忙碌态，避免订阅方回调里再获取锁造成死锁。
            NotifyChanged();

            // 即发即忘：异常通过 completion 转交给调用方，不会在这里丢失。
            _ = RunOperationAsync(() => SaveCoreAsync(cancellationToken), completion, cancellationToken);
            return operation;
        }

        /// <summary>发起读档。语义与 <see cref="SaveAsync"/> 一致，共享同一个在途槽位。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>表示读档完成的任务。</returns>
        public Task LoadAsync(CancellationToken cancellationToken = default)
        {
            TaskCompletionSource<bool> completion;
            Task operation;
            lock (_operationGate)
            {
                ThrowIfDisposed();

                // 保存与读取共用槽位：二者都会改动同一份档案，不能并行。
                if (_pendingOperation is { IsCompleted: false })
                    return _pendingOperation;
                cancellationToken.ThrowIfCancellationRequested();
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingCompletion = completion;
                operation = completion.Task;
                _pendingOperation = operation;
            }

            NotifyChanged();
            _ = RunOperationAsync(() => LoadCoreAsync(cancellationToken), completion, cancellationToken);
            return operation;
        }

        /// <summary>保存实现：构造档案 → 校验 → 写盘 → 成功后更新状态位。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        private async Task SaveCoreAsync(CancellationToken cancellationToken)
        {
            try
            {
                ThrowIfDisposed();

                // 在写盘前抓取一致的快照，避免异步写盘期间余额变化导致「数据与状态位不符」。
                var profile = new SampleProfile
                {
                    Coins = Coins,
                    TotalEarned = _totalEarned
                };
                profile.Validate();
                await _saves.SaveAsync(SaveSlot, profile, SchemaVersion, cancellationToken);

                // await 期间可能已被释放，写盘成功也不能再访问实例状态。
                ThrowIfDisposed();
                _hasValidSaveState = true;
                _hasUnsavedChanges = false;
                StatusKey = "status.saved";
            }
            catch
            {
                // 释放后不再改状态：对象可能已被界面丢弃，写状态没有意义。
                if (!_disposed)
                    StatusKey = "status.save_failed";
                throw;
            }
        }

        /// <summary>读档实现：无档视为新档成功，坏档则失败且不覆盖现有存档。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        private async Task LoadCoreAsync(CancellationToken cancellationToken)
        {
            try
            {
                ThrowIfDisposed();
                SampleProfile? profile;
                try
                {
                    profile = await _saves.LoadAsync<SampleProfile>(SaveSlot, SchemaVersion, cancellationToken);
                }
                catch (FileNotFoundException)
                {
                    // 首次启动没有存档：这不是错误，标记存档状态有效并保持默认的新档文案。
                    ThrowIfDisposed();
                    _hasValidSaveState = true;
                    StatusKey = "status.new_game";
                    return;
                }

                ThrowIfDisposed();
                if (profile == null)
                    throw new InvalidDataException("The sample profile is empty.");
                profile.Validate();

                // 校验通过后才动经济状态：坏档不会把玩家余额改成 0 或负数。
                _economy.SetBalance(Currency, profile.Coins);
                _totalEarned = profile.TotalEarned;
                _hasValidSaveState = true;
                _hasUnsavedChanges = false;
                StatusKey = "status.loaded";
            }
            catch
            {
                if (!_disposed)
                    StatusKey = "status.load_failed";
                throw;
            }
        }

        /// <summary>运行一个操作并把结果写回完成源，最后清理在途槽位。</summary>
        /// <param name="operation">实际操作。</param>
        /// <param name="completion">结果写回目标。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        private async Task RunOperationAsync(
            Func<Task> operation,
            TaskCompletionSource<bool> completion,
            CancellationToken cancellationToken)
        {
            try
            {
                await operation();
                completion.SetResult(true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 只有令牌确实被取消才归为取消；其他 OperationCanceledException 仍按失败处理。
                completion.SetCanceled();
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
            finally
            {
                lock (_operationGate)
                {
                    // 身份比较：若期间已有新操作顶替，不能把新操作的在途状态清掉。
                    if (ReferenceEquals(_pendingCompletion, completion))
                    {
                        _pendingCompletion = null;
                        _pendingOperation = null;
                    }
                }
                NotifyChanged();
            }
        }

        /// <summary>等待当前在途操作结束，供关闭流程冲刷写盘。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>等待完成的任务。</returns>
        internal async Task WaitForPendingOperationAsync(CancellationToken cancellationToken = default)
        {
            Task? operation;
            lock (_operationGate)
            {
                ThrowIfDisposed();

                // 在锁内只取引用，不在锁内 await：等待期间操作需要拿锁清理自身状态。
                operation = _pendingOperation;
            }
            if (operation != null)
                await operation;
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
        }

        /// <summary>在简体中文与英文之间切换，并更新状态文案。</summary>
        public void ToggleLocale()
        {
            ThrowIfDisposed();

            // 只有两种语言，直接取反即可；真实项目应遍历可用语言列表。
            var nextLocale = string.Equals(_localization.CurrentLocale, "zh-Hans", StringComparison.OrdinalIgnoreCase)
                ? "en"
                : "zh-Hans";
            _localization.SetLocale(nextLocale);
            StatusKey = "status.locale_changed";
            NotifyChanged();
        }

        /// <summary>每帧轮询输入：Esc 切换语言。</summary>
        /// <param name="deltaTime">帧时长；此处不使用。</param>
        public override void OnUpdate(float deltaTime)
        {
            // 已释放或在途存档时跳过：避免在写盘期间改动语言导致状态文案与存档不一致。
            if (_disposed || IsBusy)
                return;
            using var marker = PerformanceMarkers.GameplayUpdate.Auto();
            if (_input.WasPressedThisFrame("Cancel"))
                ToggleLocale();
        }

        /// <summary>释放会话：停止 Tick、清空在途引用并解除事件订阅。</summary>
        public void Dispose()
        {
            lock (_operationGate)
            {
                if (_disposed)
                    return;
                _disposed = true;

                // 只断开引用，不取消在途任务：任务自身会在 await 后检查 _disposed 并失败退出。
                _pendingCompletion = null;
                _pendingOperation = null;
            }
            _ticks.Unregister(this);

            // 置空事件：防止已销毁的界面仍被回调。
            Changed = null;
        }

        /// <summary>触发变更通知。</summary>
        private void NotifyChanged() => Changed?.Invoke();

        /// <summary>已释放时抛出异常。</summary>
        /// <exception cref="ObjectDisposedException">会话已释放。</exception>
        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SampleGameSession));
        }
    }
}

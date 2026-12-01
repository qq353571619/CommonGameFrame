#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Net
{
    /// <summary>A cancellation-aware payload queue with optional message and byte watermarks.</summary>
    /// <remarks>
    /// <para>
    /// 传输层的「收件箱」：IO 线程往里面放帧，业务线程从里面取帧。
    /// 同时提供数量与字节数两道水位线（watermark），用来实现背压或丢弃策略。
    /// </para>
    /// <para>
    /// 线程模型：除构造函数与 <see cref="Reset"/> 外，所有成员都可被任意线程并发调用。
    /// 内部状态全部由 <c>_gate</c> 保护；等待者唤醒使用 <see cref="TaskCompletionSource{TResult}"/>
    /// 配合 <see cref="TaskCreationOptions.RunContinuationsAsynchronously"/>，
    /// 避免在持锁状态下同步执行等待方的续体（这是典型的死锁来源）。
    /// </para>
    /// <para>
    /// 代际（generation）机制：每次 <see cref="Reset"/> 都会自增代际号。
    /// 等待者会记住自己入队时的代际，唤醒后若发现代际已变，就抛异常而不是去消费新连接的数据。
    /// 没有这一层，一次「断开后立即重连」就可能让旧连接上的读取协程
    /// 把新连接的帧取走并当成自己那一次的响应，症状是业务侧的响应莫名其妙错位。
    /// </para>
    /// </remarks>
    internal sealed class PayloadQueue
    {
        /// <summary>保护全部内部状态的同步锁。锁内不做任何 IO、不调用外部回调。</summary>
        private readonly object _gate = new();

        /// <summary>待取走的帧。FIFO，保证网络消息按到达顺序被消费。</summary>
        private readonly Queue<byte[]> _payloads = new();

        /// <summary>因队列为空而挂起的接收者。</summary>
        private readonly List<TaskCompletionSource<bool>> _receiveWaiters = new();

        /// <summary>因队列已满而挂起的发送方（由读取线程在写入前调用，用于背压）。</summary>
        private readonly List<TaskCompletionSource<bool>> _spaceWaiters = new();

        /// <summary>帧数量上限。达到后 <see cref="WaitForCapacityAsync"/> 会挂起，入队则取决于是否允许抛异常。</summary>
        private readonly int _maxMessages;

        /// <summary>字节数上限。与数量上限共同构成双水位。</summary>
        private readonly long _maxBytes;

        /// <summary>当前排队帧的总字节数。与 <see cref="_payloads"/> 同步增减，避免每次求和多一次遍历。</summary>
        private long _queuedBytes;

        /// <summary>当前代际号。每次 <see cref="Reset"/> 自增，用于识别「跨连接」的等待者。</summary>
        private long _generation;

        /// <summary>关闭时的代际号。用来判断「唤起我的那次关闭是不是我这一代的关闭」。</summary>
        private long _closedGeneration = -1;

        /// <summary>是否已关闭。初始为 <c>true</c>：未 Reset 过的队列视为「未打开」，任何收发都应立刻失败。</summary>
        private bool _closed = true;

        /// <summary>导致关闭的原因。仅在 <see cref="Close"/> 时写入，<see cref="Reset"/> 后清空。</summary>
        private Exception? _error;

        /// <summary>最近一次关闭的错误快照。Reset 不清空，用于给「旧代际的等待者」重放真实的断线原因。</summary>
        private Exception? _lastCloseError;

        /// <summary>创建一个受水位约束的队列。</summary>
        /// <param name="maxMessages">帧数量上限，默认不限。</param>
        /// <param name="maxBytes">字节数上限，默认不限。</param>
        /// <exception cref="ArgumentOutOfRangeException">任一上限不为正数时抛出。</exception>
        public PayloadQueue(int maxMessages = int.MaxValue, long maxBytes = long.MaxValue)
        {
            // 上限为 0 或负数会让队列永远无法入队，属于配置错误，直接在构造期拦下。
            if (maxMessages <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxMessages));
            if (maxBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxBytes));
            _maxMessages = maxMessages;
            _maxBytes = maxBytes;
        }

        /// <summary>当前排队的帧数量。用于诊断与背压判断。</summary>
        public int Count
        {
            get { lock (_gate) return _payloads.Count; }
        }

        /// <summary>当前排队的帧总字节数。</summary>
        public long Bytes
        {
            get { lock (_gate) return _queuedBytes; }
        }

        /// <summary>导致队列关闭的原因；队列未关闭或已 Reset 时为 <c>null</c>。</summary>
        public Exception? LastError
        {
            get { lock (_gate) return _error; }
        }

        /// <summary>当前代际号。读取方在入队/等待前应先取一次，之后带着它复查。</summary>
        public long Generation
        {
            get { lock (_gate) return _generation; }
        }

        /// <summary>按当前代际入队。</summary>
        /// <param name="payload">要入队的帧。</param>
        /// <exception cref="InvalidOperationException">队列已满或已关闭时抛出。</exception>
        /// <remarks>
        /// 使用「当前」代际意味着调用方没有跨 await，适合在同一同步片段内完成入队的场景。
        /// 若入队前有 await，必须用带回代际的重载，否则可能把数据写进重置后的新队列。
        /// </remarks>
        public void Enqueue(byte[] payload)
            => Enqueue(payload, Generation);

        /// <summary>按指定代际入队，队列满时抛异常。</summary>
        /// <param name="payload">要入队的帧。</param>
        /// <param name="generation">调用方认为自己所属的代际号。</param>
        /// <exception cref="InvalidOperationException">队列已满或已关闭时抛出。</exception>
        /// <exception cref="IOException">代际已变化（期间发生过 Reset）时抛出。</exception>
        public void Enqueue(byte[] payload, long generation)
            => TryEnqueue(payload, generation, throwOnFull: true);

        /// <summary>按指定代际尝试入队，队列满时静默返回 <c>false</c>。</summary>
        /// <param name="payload">要入队的帧。</param>
        /// <param name="generation">调用方认为自己所属的代际号。</param>
        /// <returns>入队成功返回 <c>true</c>；因容量不足被拒绝返回 <c>false</c>。</returns>
        /// <remarks>
        /// 这是 UDP 路径使用的语义：数据报本身就允许丢失，队列满时丢弃比阻塞等待更合理。
        /// 注意「已关闭」与「代际变化」仍然抛异常——那不是容量问题，而是连接已经失效，必须让读取循环退出。
        /// </remarks>
        public bool TryEnqueue(byte[] payload, long generation)
            => TryEnqueue(payload, generation, throwOnFull: false);

        /// <summary>入队的唯一实现。</summary>
        /// <param name="payload">要入队的帧。</param>
        /// <param name="generation">调用方所属代际。</param>
        /// <param name="throwOnFull">容量不足时是抛异常还是返回 <c>false</c>。</param>
        /// <returns>是否成功入队。</returns>
        private bool TryEnqueue(byte[] payload, long generation, bool throwOnFull)
        {
            if (payload == null)
                throw new ArgumentNullException(nameof(payload));

            lock (_gate)
            {
                // 先查代际、再查关闭状态：代际变化说明「这条数据属于上一次连接」，
                // 此时给出的错误应该是对端的断线原因，而不是笼统的「已关闭」。
                ThrowIfGenerationChangedLocked(generation);
                ThrowIfClosed();

                // 双水位判断。写成「payload.Length > _maxBytes - _queuedBytes」而不是
                // 「_queuedBytes + payload.Length > _maxBytes」，是为了在极大值下避免 long 相加溢出。
                if (_payloads.Count >= _maxMessages || payload.Length > _maxBytes - _queuedBytes)
                {
                    if (throwOnFull)
                        throw new InvalidOperationException("The payload queue has no capacity for this frame.");
                    return false;
                }
                _payloads.Enqueue(payload);
                _queuedBytes += payload.Length;

                // 只唤醒一个等待者：进来的是一条帧，只需交给一个消费者。
                // 全部唤醒会造成「惊群」，多个等待者抢同一帧后又重新挂起，白白浪费调度。
                SignalOne(_receiveWaiters);
                return true;
            }
        }

        /// <summary>异步取出一帧。队列为空时挂起，直到有新帧、队列关闭或取消。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>取出的帧，所有权转移给调用方。</returns>
        /// <exception cref="OperationCanceledException">取消令牌被触发时抛出。</exception>
        /// <exception cref="IOException">队列关闭或发生过 Reset 时抛出。</exception>
        /// <remarks>
        /// 用 while 循环而不是「挂起一次就返回」：被唤醒并不保证一定有数据——
        /// 可能被取消抢先完成，也可能有别的消费者先一步取走。
        /// 每次循环都在锁内重新判断，这是条件变量的标准用法。
        /// </remarks>
        public async Task<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
        {
            // -1 表示「尚未绑定代际」：第一次进锁时 <see cref="ThrowIfGenerationChangedLocked"/> 会跳过校验，
            // 之后把当前代际记下来，从第二次循环开始才真正参与代际比较。
            var generation = -1L;
            while (true)
            {
                // 在锁外检查取消：ThrowIfCancellationRequested 可能执行用户注册的回调，不应持锁调用。
                cancellationToken.ThrowIfCancellationRequested();
                TaskCompletionSource<bool> waiter;
                lock (_gate)
                {
                    ThrowIfGenerationChangedLocked(generation);
                    if (_payloads.Count > 0)
                        return DequeueLocked();
                    ThrowIfClosed();

                    // 绑定代际后再挂起：这样即便随后队列被 Reset，醒来时也能识别出自己属于旧代际。
                    generation = _generation;
                    waiter = NewWaiter();
                    _receiveWaiters.Add(waiter);
                }

                await WaitForSignalAsync(waiter, _receiveWaiters, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>等待队列出现足够容量。供读取线程在「读完长度前缀、准备读消息体」之前调用。</summary>
        /// <param name="payloadBytes">即将入队的帧字节数。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <param name="expectedGeneration">调用方期望的代际号；传 -1 表示不校验首次代际。</param>
        /// <returns>容量可用时完成的任务。</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="payloadBytes"/> 为负数时抛出。</exception>
        /// <exception cref="InvalidDataException">单帧就超过了队列总量上限，永远不可能放下时抛出。</exception>
        /// <remarks>
        /// 这是背压的核心：读取线程在「已经知道这一帧多大、但还没把消息体读进内存」的时刻等待，
        /// 于是 TCP 接收窗口不再扩大，对端发送速率自然降下来，本地内存也不会被灌爆。
        /// 若改成「读完再丢」，就退化成了丢弃策略，且内存峰值与单帧大小相关，无法靠水位约束。
        /// </remarks>
        public async Task WaitForCapacityAsync(
            int payloadBytes,
            CancellationToken cancellationToken = default,
            long expectedGeneration = -1)
        {
            if (payloadBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(payloadBytes));

            var generation = expectedGeneration;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TaskCompletionSource<bool> waiter;
                lock (_gate)
                {
                    ThrowIfGenerationChangedLocked(generation);
                    ThrowIfClosed();

                    // 单帧就超过总量上限，等多久都不会有容量，直接判定为配置/对端错误。
                    if (payloadBytes > _maxBytes)
                        throw new InvalidDataException($"A {payloadBytes}-byte frame exceeds the {_maxBytes}-byte receive queue.");
                    if (_payloads.Count < _maxMessages && payloadBytes <= _maxBytes - _queuedBytes)
                        return;
                    generation = _generation;
                    waiter = NewWaiter();
                    _spaceWaiters.Add(waiter);
                }

                await WaitForSignalAsync(waiter, _spaceWaiters, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>关闭队列，并以指定原因唤醒全部等待者。</summary>
        /// <param name="error">关闭原因；为 <c>null</c> 时用一个通用的「传输已断开」<see cref="IOException"/> 兜底。</param>
        /// <remarks>
        /// 幂等：重复关闭直接返回，保留第一次的原因。
        /// 之所以要把错误写入每一个等待者而不是只置一个标志位，是因为等待者可能分散在多个 Task 里，
        /// 它们需要各自的异常对象才能正确进入 Faulted 状态；否则会永远挂在那里。
        /// </remarks>
        public void Close(Exception? error = null)
        {
            lock (_gate)
            {
                if (_closed)
                    return;
                _closed = true;
                _error = error;
                _closedGeneration = _generation;

                // 这里必须造一个非 null 的错误：用户主动断开时传入的是 null，
                // 但等待者仍然需要一个异常来解释「为什么取不到数据了」。
                _lastCloseError = error ?? new IOException("Network transport is disconnected.");
                SignalAll(_receiveWaiters, _lastCloseError);
                SignalAll(_spaceWaiters, _lastCloseError);
            }
        }

        /// <summary>重置队列，用于同一条传输上的下一次连接。</summary>
        /// <exception cref="InvalidOperationException">队列尚未关闭时抛出。</exception>
        /// <remarks>
        /// 只允许「已关闭 → 重置」这一个方向，目的是强制调用方先显式关闭一次。
        /// 若允许直接 Reset，旧连接上仍挂起的等待者会静默地继续等待，
        /// 直到新连接的第一帧到来后拿到「不属于自己」的数据。
        /// 自增代际让这些旧等待者在下次检查时立刻失败。
        /// </remarks>
        public void Reset()
        {
            lock (_gate)
            {
                if (!_closed)
                    throw new InvalidOperationException("Only a closed payload queue can be reset.");
                _closed = false;
                _generation++;
                _error = null;
                _payloads.Clear();
                _queuedBytes = 0;

                // 旧代的等待者已经在 Close 时全部唤醒并收到异常，这里清空列表只是释放引用，
                // 防止它们把闭包（进而把整个 Session）一起吊住造成内存泄漏。
                _receiveWaiters.Clear();
                _spaceWaiters.Clear();
            }
        }

        /// <summary>在持锁状态下出队一帧，并唤醒一个等待容量的写入方。</summary>
        /// <returns>取出的帧。</returns>
        private byte[] DequeueLocked()
        {
            var payload = _payloads.Dequeue();
            _queuedBytes -= payload.Length;

            // 每释放一帧就唤醒一个容量等待者，让它立刻继续读取下一帧。
            // 只唤醒一个而不是全部，同样是为了避免惊群。
            SignalOne(_spaceWaiters);
            return payload;
        }

        /// <summary>在持锁状态下检查队列是否已关闭，若已关闭则抛出关闭原因。</summary>
        private void ThrowIfClosed()
        {
            if (!_closed)
                return;

            // 用 ExceptionDispatchInfo 重新抛出原异常，而不是 new 一个新异常：
            // 这样调用方看到的堆栈仍然指向真正的故障点（例如 Socket 层），而不是这里。
            if (_error != null)
                ExceptionDispatchInfo.Capture(_error).Throw();
            throw new IOException("Network transport is disconnected.");
        }

        /// <summary>在持锁状态下检查代际是否已变化。</summary>
        /// <param name="generation">等待者记住的代际号；负值表示尚未绑定，跳过校验。</param>
        /// <exception cref="IOException">代际已变化时抛出。</exception>
        private void ThrowIfGenerationChangedLocked(long generation)
        {
            if (generation < 0 || generation == _generation)
                return;

            // 如果变化的原因是「这一代被关闭了」，就把真实的断线原因重放给等待者，
            // 让它看到的是 SocketException 而不是抽象的「队列被重置」。
            if (_closedGeneration == generation && _lastCloseError != null)
                ExceptionDispatchInfo.Capture(_lastCloseError).Throw();
            throw new IOException("The payload queue was reset while an operation was waiting.");
        }

        /// <summary>创建一个等待器。</summary>
        /// <returns>新等待器。</returns>
        /// <remarks>
        /// <see cref="TaskCreationOptions.RunContinuationsAsynchronously"/> 是必需的：
        /// 否则 <c>TrySetResult</c> 会在持锁（或持有 IO 线程）的情况下同步执行等待方的续体，
        /// 续体里若再访问队列就会立刻自锁。
        /// </remarks>
        private static TaskCompletionSource<bool> NewWaiter()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>等待被唤醒，并保证无论如何都把自己从等待列表里摘掉。</summary>
        /// <param name="waiter">本次使用的等待器。</param>
        /// <param name="waiters">等待器所属列表。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        private async Task WaitForSignalAsync(
            TaskCompletionSource<bool> waiter,
            List<TaskCompletionSource<bool>> waiters,
            CancellationToken cancellationToken)
        {
            try
            {
                // using 保证注册被解除。否则取消源会长期持有这个闭包，
                // 对长生命周期的 Session 级令牌来说就是稳定的内存泄漏。
                using (cancellationToken.Register(() => waiter.TrySetCanceled(cancellationToken)))
                    await waiter.Task.ConfigureAwait(false);
            }
            finally
            {
                // finally 里移除：正常唤醒时 SignalOne 已把它移走，这里是空操作；
                // 取消路径则必须靠这里清理，否则列表会随着每次超时不断变长。
                lock (_gate)
                    waiters.Remove(waiter);
            }
        }

        /// <summary>唤醒一个等待者。</summary>
        /// <param name="waiters">等待器列表。</param>
        /// <remarks>
        /// 从尾部往前找（后进先出）：最后挂起的等待者其数据大概率还在 CPU 缓存里，唤醒它代价更低。
        /// 已经被取消而完成的等待器无法被置为结果，此时继续尝试下一个。
        /// </remarks>
        private static void SignalOne(List<TaskCompletionSource<bool>> waiters)
        {
            for (var index = waiters.Count - 1; index >= 0; index--)
            {
                var waiter = waiters[index];
                waiters.RemoveAt(index);
                if (waiter.TrySetResult(true))
                    return;
            }
        }

        /// <summary>以同一个异常唤醒全部等待者。</summary>
        /// <param name="waiters">等待器列表。</param>
        /// <param name="error">要转交给每个等待者的异常。</param>
        private static void SignalAll(List<TaskCompletionSource<bool>> waiters, Exception error)
        {
            // 用 Try 系列：已取消的等待者会返回 false，但这不影响其余等待者。
            foreach (var waiter in waiters)
                waiter.TrySetException(error);
            waiters.Clear();
        }
    }
}

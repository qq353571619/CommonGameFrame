#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using UnityEngine;

namespace Frame.UI
{
    /// <summary>
    /// 异步命令：把「一个可能失败、可能耗时、不可重入的操作」包装成标准的 <see cref="ICommand"/>。
    /// </summary>
    /// <remarks>
    /// 选 <see cref="ICommand"/>（来自 <c>System.Windows.Input</c>）而不是自定义接口，是为了让按钮绑定代码
    /// 不依赖本框架 —— 任何支持 ICommand 的 UI 层或第三方控件都能直接用。
    ///
    /// 这个类解决三个具体问题：
    /// <list type="number">
    /// <item>重复触发：按钮被连点两次会执行两次业务逻辑。用 <see cref="_isRunning"/> 做原子占用，
    /// 执行期间的再次点击直接被丢弃，而不是排队。</item>
    /// <item>异步异常吞噬：<c>Execute</c> 是 <c>void</c>，异步方法抛出的异常无处可去。这里统一捕获并落日志。</item>
    /// <item>执行期间按钮态：开始与结束时各广播一次 <see cref="CanExecuteChanged"/>，让按钮自动变灰再恢复。</item>
    /// </list>
    ///
    /// 线程约束：所有成员都应在 UI 主线程调用。原子操作只保证「重复触发判定」正确，
    /// 并不代表命令体可以跨线程执行。
    /// </remarks>
    public sealed class UICommand : ICommand
    {
        /// <summary>命令体。</summary>
        private readonly Func<Task> _execute;

        /// <summary>可用性判定，可为 null（表示恒可用）。</summary>
        private readonly Func<bool>? _canExecute;

        /// <summary>是否正在执行。0 表示空闲，1 表示执行中。用 int 是为了支持 <see cref="Interlocked"/>。</summary>
        private int _isRunning;

        /// <summary>
        /// 创建命令。
        /// </summary>
        /// <param name="execute">命令体，不可为 null。</param>
        /// <param name="canExecute">可用性判定；为 null 表示恒可用。</param>
        /// <exception cref="ArgumentNullException"><paramref name="execute"/> 为 null。</exception>
        /// <remarks>
        /// 只校验 <paramref name="execute"/>：没有命令体的命令毫无意义；
        /// 而 <paramref name="canExecute"/> 缺省是合理场景（大部分命令只在执行期间不可用）。
        /// </remarks>
        public UICommand(Func<Task> execute, Func<bool>? canExecute = null)
        {
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _canExecute = canExecute;
        }

        /// <summary>可用性变化通知。执行开始与结束时各触发一次。</summary>
        public event EventHandler? CanExecuteChanged;

        /// <summary>
        /// 查询命令此刻是否可执行。
        /// </summary>
        /// <param name="parameter">命令参数，本实现忽略。</param>
        /// <returns>空闲且业务判定为可用时返回 true。</returns>
        /// <remarks>
        /// 忽略 <paramref name="parameter"/> 是有意的：本框架里同类按钮的命令体语义一致，
        /// 参数化只会让调用点多一份可能写错的入参，而真正需要区分的场景更适合用多个命令实例。
        /// 先判执行态再判业务态：执行中无需浪费一次业务查询。
        /// </remarks>
        public bool CanExecute(object? parameter)
            => Volatile.Read(ref _isRunning) == 0 && (_canExecute?.Invoke() ?? true);

        /// <summary>
        /// 同步触发。实际工作被转成异步执行，异常只落日志。
        /// </summary>
        /// <param name="parameter">命令参数，忽略。</param>
        public void Execute(object? parameter) => _ = ExecuteAsync();

        /// <summary>
        /// 异步触发命令，并返回表示完成的（不会抛异常失败的）任务。
        /// </summary>
        /// <returns>命令执行结束的任务。执行过程中的异常已被捕获并记录。</returns>
        /// <remarks>
        /// 用 <see cref="Interlocked.CompareExchange(ref int, int, int)"/> 而不是「先读后写」：
        /// 双击通常产生两个几乎同时的调用，非原子判断会让两个都通过。
        ///
        /// 这里刻意把 <c>canExecute</c> 再判一次（<see cref="CanExecute"/> 中已判过一次）：
        /// UI 层的按钮态可能滞后一帧，用户仍有机会点到一个「已经不该可用」的按钮，
        /// 因此执行入口必须自行兜底，不能依赖调用方守规矩。
        ///
        /// 异常不外抛：<c>void Execute</c> 是主要调用路径，异常抛出去只能变成未观察的异常。
        /// 需要知道成败的调用方应改用 <see cref="ExecuteAsync"/> 并自行判定任务状态（此处异常已被吞掉，
        /// 因此若需要严格语义，应在命令体内部自行处理错误）。
        /// </remarks>
        public async Task ExecuteAsync()
        {
            if (Interlocked.CompareExchange(ref _isRunning, 1, 0) != 0)
                return;

            try
            {
                if (!(_canExecute?.Invoke() ?? true))
                    return;

                // 进入执行态后立刻广播，让按钮变灰；放在 await 之前，避免异步开始前的空窗期还能被点。
                RaiseCanExecuteChanged();
                await _execute();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
            finally
            {
                // 先复位再广播：广播的处理器里可能会回调 CanExecute，此时状态必须已经是「空闲」。
                Volatile.Write(ref _isRunning, 0);
                RaiseCanExecuteChanged();
            }
        }

        /// <summary>
        /// 逐个通知 <see cref="CanExecuteChanged"/> 的订阅者，并隔离单个订阅者的异常。
        /// </summary>
        /// <remarks>
        /// 手动遍历 <c>GetInvocationList</c> 而不是直接 <c>CanExecuteChanged?.Invoke</c>：
        /// 直接 Invoke 时，只要有一个订阅者抛异常，后面的订阅者就再也收不到通知，
        /// 表现为「某些按钮永远不刷新」—— 而这种问题极难定位到是某个订阅者的锅。
        /// </remarks>
        private void RaiseCanExecuteChanged()
        {
            var handlers = CanExecuteChanged;
            if (handlers == null)
                return;
            foreach (EventHandler handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(this, EventArgs.Empty);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
        }
    }
}

#nullable enable

namespace Frame.Gameplay
{
    /// <summary>
    /// 顶层游戏流程状态。覆盖从启动到关闭的完整生命周期。
    /// </summary>
    /// <remarks>
    /// 状态之间的合法跳转由 <see cref="GameFlowService"/> 的调用方约定，枚举本身不做限制；
    /// 设计上只保证「暂停/恢复」具备可逆性，其余跳转允许业务自由编排（如 Loading 直接回 MainMenu）。
    /// </remarks>
    public enum GameFlowState
    {
        /// <summary>启动阶段：框架与基础服务尚未完全就绪。</summary>
        Boot,

        /// <summary>加载阶段：正在读档、预载资源或连接服务器。</summary>
        Loading,

        /// <summary>主菜单：可浏览入口，尚未进入对局。</summary>
        MainMenu,

        /// <summary>对局中：玩法逻辑正常推进。</summary>
        Gameplay,

        /// <summary>暂停：游戏时钟停止，但界面仍可交互。</summary>
        Paused,

        /// <summary>结算：对局结束，展示结果。</summary>
        Results,

        /// <summary>关闭中：准备退出或重启。</summary>
        Shutdown
    }

    /// <summary>
    /// 对局模式。影响联网拓扑与输入分配策略。
    /// </summary>
    public enum GameMode
    {
        /// <summary>单人。</summary>
        SinglePlayer,

        /// <summary>本地双人/多人同屏。</summary>
        LocalCoop,

        /// <summary>联机作为主机。</summary>
        OnlineHost,

        /// <summary>联机作为客户端。</summary>
        OnlineClient
    }

    /// <summary>流程状态变更事件。订阅方可据此切换场景、音乐或输入映射。</summary>
    public readonly struct GameFlowChanged
    {
        /// <summary>构造事件。</summary>
        /// <param name="previous">变更前状态。</param>
        /// <param name="current">变更后状态。</param>
        public GameFlowChanged(GameFlowState previous, GameFlowState current)
        {
            Previous = previous;
            Current = current;
        }

        /// <summary>变更前状态。</summary>
        public GameFlowState Previous { get; }

        /// <summary>变更后状态。</summary>
        public GameFlowState Current { get; }
    }

    /// <summary>
    /// 对局上下文。承载与「当前这一局」绑定、但不属于流程状态本身的参数。
    /// </summary>
    /// <remarks>
    /// 可变类而非结构体：调用方需要先创建、再在会话开始时逐字段填充，结构体拷贝会丢失写入。
    /// 生命周期与 <see cref="GameFlowService"/> 相同，跨对局复用同一实例，因此开始新会话时必须覆盖全部字段。
    /// </remarks>
    public sealed class GameFlowContext
    {
        /// <summary>当前对局模式。</summary>
        public GameMode Mode { get; set; } = GameMode.SinglePlayer;

        /// <summary>当前玩家标识。默认值便于本地快速启动。</summary>
        public string PlayerId { get; set; } = "local-player";

        /// <summary>当前会话标识；空字符串表示尚未建立会话。</summary>
        public string SessionId { get; set; } = string.Empty;
    }

    /// <summary>
    /// 游戏流程服务。维护当前状态、对局上下文，并提供进入、暂停、恢复与会话启动四个动作。
    /// </summary>
    public interface IGameFlowService
    {
        /// <summary>当前流程状态。</summary>
        GameFlowState State { get; }

        /// <summary>对局上下文。只读引用，内容可变。</summary>
        GameFlowContext Context { get; }

        /// <summary>进入指定状态；传入 <see cref="GameFlowState.Paused"/> 等价于调用 <see cref="Pause"/>。</summary>
        /// <param name="state">目标状态。</param>
        void Enter(GameFlowState state);

        /// <summary>暂停当前流程，并记住暂停前的状态。</summary>
        void Pause();

        /// <summary>从暂停恢复到暂停前的状态；非暂停态调用无效果。</summary>
        void Resume();

        /// <summary>填充上下文并进入对局状态。</summary>
        /// <param name="mode">对局模式。</param>
        /// <param name="playerId">玩家标识，不能为空白。</param>
        /// <param name="sessionId">会话标识；null 会按空字符串处理。</param>
        void StartSession(GameMode mode, string playerId, string sessionId);
    }
}

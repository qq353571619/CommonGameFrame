#nullable enable

namespace Frame.Gameplay
{
    public enum GameFlowState
    {
        Boot,
        Loading,
        MainMenu,
        Gameplay,
        Paused,
        Results,
        Shutdown
    }

    public enum GameMode
    {
        SinglePlayer,
        LocalCoop,
        OnlineHost,
        OnlineClient
    }

    public readonly struct GameFlowChanged
    {
        public GameFlowChanged(GameFlowState previous, GameFlowState current)
        {
            Previous = previous;
            Current = current;
        }
        public GameFlowState Previous { get; }
        public GameFlowState Current { get; }
    }

    public sealed class GameFlowContext
    {
        public GameMode Mode { get; set; } = GameMode.SinglePlayer;
        public string PlayerId { get; set; } = "local-player";
        public string SessionId { get; set; } = string.Empty;
    }

    public interface IGameFlowService
    {
        GameFlowState State { get; }
        GameFlowContext Context { get; }
        void Enter(GameFlowState state);
        void Pause();
        void Resume();
        void StartSession(GameMode mode, string playerId, string sessionId);
    }
}

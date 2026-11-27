using System;
using Curitor.Core.Abstractions;

namespace Curitor.Multiplayer
{
    public enum LobbyState : byte
    {
        /// <summary>Created, only the host inside.</summary>
        Open,
        /// <summary>Two or more players, waiting for the host to start the ready check.</summary>
        Filling,
        /// <summary>Host asked everyone to confirm.</summary>
        ReadyCheck,
        /// <summary>Everyone is ready; the countdown runs.</summary>
        Starting,
        InMatch,
        Closing
    }

    public enum LobbyCommandKind : byte { Join, Leave, Kick, SetReady, BeginReadyCheck, CancelReadyCheck, Close }

    /// <summary>Lobby limits as data. The countdown is counted in simulation ticks.</summary>
    public readonly struct LobbyConfig
    {
        public int MaxPlayers { get; }
        public int MinPlayers { get; }
        public int StartCountdownTicks { get; }

        public LobbyConfig(int maxPlayers, int minPlayers, int startCountdownTicks)
        {
            if (maxPlayers < 1 || maxPlayers > PlayerId.MaxPlayers) throw new ArgumentOutOfRangeException(nameof(maxPlayers), "Max players must be between 1 and " + PlayerId.MaxPlayers + ".");
            if (minPlayers < 1 || minPlayers > maxPlayers) throw new ArgumentOutOfRangeException(nameof(minPlayers), "Min players must be between 1 and max players.");
            if (startCountdownTicks < 0) throw new ArgumentOutOfRangeException(nameof(startCountdownTicks));
            MaxPlayers = maxPlayers;
            MinPlayers = minPlayers;
            StartCountdownTicks = startCountdownTicks;
        }
    }

    /// <summary>A request to change the lobby. The actor is stamped by the server from the transport, never taken from the message.</summary>
    public readonly struct LobbyCommand
    {
        public LobbyCommandKind Kind { get; }
        public PlayerId Actor { get; }
        public PlayerId Target { get; }
        public bool Flag { get; }

        private LobbyCommand(LobbyCommandKind kind, PlayerId actor, PlayerId target, bool flag)
        {
            Kind = kind;
            Actor = actor;
            Target = target;
            Flag = flag;
        }

        public static LobbyCommand Join(PlayerId player) => new LobbyCommand(LobbyCommandKind.Join, player, player, false);
        public static LobbyCommand Leave(PlayerId player) => new LobbyCommand(LobbyCommandKind.Leave, player, player, false);
        public static LobbyCommand Kick(PlayerId host, PlayerId target) => new LobbyCommand(LobbyCommandKind.Kick, host, target, false);
        public static LobbyCommand SetReady(PlayerId player, bool ready) => new LobbyCommand(LobbyCommandKind.SetReady, player, player, ready);
        public static LobbyCommand BeginReadyCheck(PlayerId host) => new LobbyCommand(LobbyCommandKind.BeginReadyCheck, host, host, false);
        public static LobbyCommand CancelReadyCheck(PlayerId host) => new LobbyCommand(LobbyCommandKind.CancelReadyCheck, host, host, false);
        public static LobbyCommand Close(PlayerId host) => new LobbyCommand(LobbyCommandKind.Close, host, host, false);
    }

    /// <summary>
    /// Lobby state machine (Validate, then Apply). Host, member slots by <see cref="PlayerId"/>, ready flags, kick, ready check and start countdown.
    /// The first player to join is the host; if the host leaves or is gone, the lowest remaining slot takes over.
    /// </summary>
    public sealed class Lobby
    {
        private readonly LobbyConfig _config;
        private readonly bool[] _member = new bool[PlayerId.MaxPlayers];
        private readonly bool[] _ready = new bool[PlayerId.MaxPlayers];

        public LobbyState State { get; private set; } = LobbyState.Open;
        public PlayerId Host { get; private set; }
        public int PlayerCount { get; private set; }

        /// <summary>Tick at which the match starts while <see cref="LobbyState.Starting"/>, otherwise -1.</summary>
        public long StartTick { get; private set; } = -1;

        public Lobby(LobbyConfig config) { _config = config; }

        public LobbyConfig Config => _config;

        public bool IsMember(PlayerId player) => player.IsValid && _member[player.Slot];

        public bool IsReady(PlayerId player) => IsMember(player) && _ready[player.Slot];

        public Result Validate(LobbyCommand cmd)
        {
            if (State == LobbyState.Closing) return Fail("mp.lobby.state", "The lobby is closing. Create or join another lobby.");
            switch (cmd.Kind)
            {
                case LobbyCommandKind.Join:
                    if (cmd.Actor.IsNone) return Fail("mp.lobby.player", "A join needs a valid player slot from the transport.");
                    if (State != LobbyState.Open && State != LobbyState.Filling) return Fail("mp.lobby.state", "Joining is only possible before the ready check. Wait for the next lobby.");
                    if (IsMember(cmd.Actor)) return Fail("mp.lobby.already_joined", cmd.Actor + " is already in the lobby.");
                    if (PlayerCount >= _config.MaxPlayers) return Fail("mp.lobby.full", "The lobby holds " + _config.MaxPlayers + " players and is full.");
                    return Result.Success();

                case LobbyCommandKind.Leave:
                    if (!IsMember(cmd.Actor)) return Fail("mp.lobby.not_member", cmd.Actor + " is not in the lobby.");
                    return Result.Success();

                case LobbyCommandKind.Kick:
                    if (!IsMember(cmd.Actor)) return Fail("mp.lobby.not_member", cmd.Actor + " is not in the lobby.");
                    if (cmd.Actor != Host) return Fail("mp.lobby.not_host", "Only the host can kick players.");
                    if (cmd.Target == cmd.Actor) return Fail("mp.lobby.kick_self", "The host cannot kick themselves; use Leave or Close.");
                    if (!IsMember(cmd.Target)) return Fail("mp.lobby.not_member", cmd.Target + " is not in the lobby.");
                    if (State == LobbyState.InMatch) return Fail("mp.lobby.state", "Players cannot be kicked from the lobby during a match.");
                    return Result.Success();

                case LobbyCommandKind.SetReady:
                    if (!IsMember(cmd.Actor)) return Fail("mp.lobby.not_member", cmd.Actor + " is not in the lobby.");
                    if (State != LobbyState.ReadyCheck && State != LobbyState.Starting) return Fail("mp.lobby.state", "Ready flags can only be set during a ready check.");
                    return Result.Success();

                case LobbyCommandKind.BeginReadyCheck:
                    if (!IsMember(cmd.Actor) || cmd.Actor != Host) return Fail("mp.lobby.not_host", "Only the host can start the ready check.");
                    if (State != LobbyState.Open && State != LobbyState.Filling) return Fail("mp.lobby.state", "A ready check can only start from Open or Filling.");
                    if (PlayerCount < _config.MinPlayers) return Fail("mp.lobby.not_enough_players", "At least " + _config.MinPlayers + " players are needed, " + PlayerCount + " joined.");
                    return Result.Success();

                case LobbyCommandKind.CancelReadyCheck:
                    if (!IsMember(cmd.Actor) || cmd.Actor != Host) return Fail("mp.lobby.not_host", "Only the host can cancel the ready check.");
                    if (State != LobbyState.ReadyCheck && State != LobbyState.Starting) return Fail("mp.lobby.state", "There is no ready check to cancel.");
                    return Result.Success();

                case LobbyCommandKind.Close:
                    if (!IsMember(cmd.Actor) || cmd.Actor != Host) return Fail("mp.lobby.not_host", "Only the host can close the lobby.");
                    return Result.Success();

                default:
                    return Fail("mp.lobby.command", "Unknown lobby command.");
            }
        }

        /// <summary>Applies a command that passed <see cref="Validate"/>. <paramref name="tick"/> is the current simulation tick, used for the start countdown.</summary>
        public void Apply(LobbyCommand cmd, long tick)
        {
            switch (cmd.Kind)
            {
                case LobbyCommandKind.Join:
                    _member[cmd.Actor.Slot] = true;
                    _ready[cmd.Actor.Slot] = false;
                    PlayerCount++;
                    if (Host.IsNone) Host = cmd.Actor;
                    State = PlayerCount >= 2 ? LobbyState.Filling : LobbyState.Open;
                    break;

                case LobbyCommandKind.Leave:
                    Remove(cmd.Actor);
                    break;

                case LobbyCommandKind.Kick:
                    Remove(cmd.Target);
                    break;

                case LobbyCommandKind.SetReady:
                    _ready[cmd.Actor.Slot] = cmd.Flag;
                    if (State == LobbyState.ReadyCheck && AllReady())
                    {
                        State = LobbyState.Starting;
                        StartTick = tick + _config.StartCountdownTicks;
                    }
                    else if (State == LobbyState.Starting && !cmd.Flag)
                    {
                        State = LobbyState.ReadyCheck;
                        StartTick = -1;
                    }
                    break;

                case LobbyCommandKind.BeginReadyCheck:
                    ClearReady();
                    State = LobbyState.ReadyCheck;
                    break;

                case LobbyCommandKind.CancelReadyCheck:
                    ClearReady();
                    State = LobbyState.Filling;
                    StartTick = -1;
                    break;

                case LobbyCommandKind.Close:
                    State = LobbyState.Closing;
                    StartTick = -1;
                    break;
            }
        }

        public Result Execute(LobbyCommand cmd, long tick)
        {
            Result r = Validate(cmd);
            if (r.IsSuccess) Apply(cmd, tick);
            return r;
        }

        /// <summary>Advances the countdown. Returns true on the tick the match starts.</summary>
        public bool Tick(long now)
        {
            if (State != LobbyState.Starting || now < StartTick) return false;
            State = LobbyState.InMatch;
            StartTick = -1;
            return true;
        }

        private void Remove(PlayerId player)
        {
            _member[player.Slot] = false;
            _ready[player.Slot] = false;
            PlayerCount--;
            if (PlayerCount == 0)
            {
                Host = PlayerId.None;
                State = LobbyState.Closing;
                StartTick = -1;
                return;
            }
            if (player == Host)
            {
                for (int s = 0; s < PlayerId.MaxPlayers; s++)
                {
                    if (!_member[s]) continue;
                    Host = PlayerId.FromSlot(s);
                    break;
                }
            }
            if (State != LobbyState.InMatch)
            {
                ClearReady();
                StartTick = -1;
                State = PlayerCount >= 2 ? LobbyState.Filling : LobbyState.Open;
            }
        }

        private bool AllReady()
        {
            for (int s = 0; s < PlayerId.MaxPlayers; s++) if (_member[s] && !_ready[s]) return false;
            return PlayerCount >= _config.MinPlayers;
        }

        private void ClearReady()
        {
            for (int s = 0; s < PlayerId.MaxPlayers; s++) _ready[s] = false;
        }

        private static Result Fail(string code, string message) => Result.Failure(code, message);
    }
}

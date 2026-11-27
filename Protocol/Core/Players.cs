using System;

namespace Curitor.Core.Abstractions
{
    /// <summary>
    /// Identifies one player slot of a run (0 to <see cref="MaxPlayers"/> - 1). Stable for the whole session, independent of the transport:
    /// per-player state in a simulation is addressed by this id, never by "the hero" or a static. The default value is <see cref="None"/>,
    /// not slot 0, so uninitialized data never silently refers to the first player.
    /// </summary>
    public readonly struct PlayerId : IEquatable<PlayerId>, IComparable<PlayerId>
    {
        /// <summary>Upper bound of player slots. Fixed so per-player state can live in small fixed arrays.</summary>
        public const int MaxPlayers = 16;

        public static readonly PlayerId None = default;

        private readonly byte _slotPlusOne;

        private PlayerId(int slot) { _slotPlusOne = (byte)(slot + 1); }

        public bool IsNone => _slotPlusOne == 0;
        public bool IsValid => _slotPlusOne != 0;

        /// <summary>Zero based slot, usable as an array index. Throws for <see cref="None"/>.</summary>
        public int Slot => _slotPlusOne == 0 ? throw new InvalidOperationException("PlayerId.None has no slot. Check IsValid first.") : _slotPlusOne - 1;

        public static PlayerId FromSlot(int slot)
        {
            if ((uint)slot >= MaxPlayers) throw new ArgumentOutOfRangeException(nameof(slot), "Player slot " + slot + " is outside 0 to " + (MaxPlayers - 1) + ".");
            return new PlayerId(slot);
        }

        public static bool TryFromSlot(int slot, out PlayerId id)
        {
            if ((uint)slot >= MaxPlayers) { id = None; return false; }
            id = new PlayerId(slot);
            return true;
        }

        public bool Equals(PlayerId other) => _slotPlusOne == other._slotPlusOne;
        public override bool Equals(object obj) => obj is PlayerId other && Equals(other);
        public override int GetHashCode() => _slotPlusOne;
        public int CompareTo(PlayerId other) => _slotPlusOne.CompareTo(other._slotPlusOne);
        public override string ToString() => IsNone ? "Player#none" : "Player#" + (_slotPlusOne - 1);

        public static bool operator ==(PlayerId a, PlayerId b) => a._slotPlusOne == b._slotPlusOne;
        public static bool operator !=(PlayerId a, PlayerId b) => a._slotPlusOne != b._slotPlusOne;
    }

    /// <summary>
    /// Maps the transport-derived <see cref="SenderId"/> of an intent envelope to a <see cref="PlayerId"/>. The pipeline stamps the sender from the
    /// transport and resolves the player here; intents never carry either. Fixed capacity, lookups are allocation free (linear scan over at most
    /// <see cref="PlayerId.MaxPlayers"/> entries). Not thread safe.
    /// </summary>
    public sealed class PlayerMap
    {
        private readonly int[] _sender;   // sender value per slot, 0 = free (SenderId.None is never stored)

        public int Capacity => _sender.Length;
        public int Count { get; private set; }

        public PlayerMap(int capacity = PlayerId.MaxPlayers)
        {
            if (capacity < 1 || capacity > PlayerId.MaxPlayers) throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be between 1 and " + PlayerId.MaxPlayers + ".");
            _sender = new int[capacity];
        }

        /// <summary>Binds the sender to the lowest free slot (join).</summary>
        public Result<PlayerId> Assign(SenderId sender)
        {
            Result check = ValidateSender(sender);
            if (check.IsFailure) return Result<PlayerId>.Failure(check.Error);
            for (int i = 0; i < _sender.Length; i++)
            {
                if (_sender[i] != 0) continue;
                _sender[i] = sender.Value;
                Count++;
                return Result<PlayerId>.Success(PlayerId.FromSlot(i));
            }
            return Result<PlayerId>.Failure("core.player.full", "All " + Capacity + " player slots are taken. Raise the capacity or release a slot first.");
        }

        /// <summary>Binds the sender to a chosen slot (local coop: the input device decides the slot).</summary>
        public Result AssignTo(SenderId sender, PlayerId player)
        {
            Result check = ValidateSender(sender);
            if (check.IsFailure) return check;
            if (player.IsNone || player.Slot >= _sender.Length) return Result.Failure("core.player.slot_invalid", "The player slot " + player + " does not exist in a map of " + Capacity + " slots.");
            if (_sender[player.Slot] != 0) return Result.Failure("core.player.slot_taken", "Player slot " + player.Slot + " is already taken.");
            _sender[player.Slot] = sender.Value;
            Count++;
            return Result.Success();
        }

        /// <summary>Frees the sender's slot (leave). Returns false when the sender had none.</summary>
        public bool Release(SenderId sender)
        {
            if (!TryGetPlayer(sender, out PlayerId player)) return false;
            _sender[player.Slot] = 0;
            Count--;
            return true;
        }

        public bool TryGetPlayer(SenderId sender, out PlayerId player)
        {
            if (!sender.IsNone)
            {
                for (int i = 0; i < _sender.Length; i++)
                {
                    if (_sender[i] == sender.Value) { player = PlayerId.FromSlot(i); return true; }
                }
            }
            player = PlayerId.None;
            return false;
        }

        public bool TryGetSender(PlayerId player, out SenderId sender)
        {
            if (player.IsValid && player.Slot < _sender.Length && _sender[player.Slot] != 0)
            {
                sender = new SenderId(_sender[player.Slot]);
                return true;
            }
            sender = SenderId.None;
            return false;
        }

        private Result ValidateSender(SenderId sender)
        {
            if (sender.IsNone) return Result.Failure("core.player.sender_none", "A sender must be stamped by the transport before it can join; SenderId.None is not a player.");
            for (int i = 0; i < _sender.Length; i++)
            {
                if (_sender[i] == sender.Value) return Result.Failure("core.player.sender_known", "Sender " + sender + " already has player slot " + i + ".");
            }
            return Result.Success();
        }
    }
}

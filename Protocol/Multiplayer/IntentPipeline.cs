using System;
using System.Collections.Generic;
using Curitor.Core.Abstractions;

namespace Curitor.Multiplayer
{
    /// <summary>Wire id of an intent type. 0 is reserved as "none".</summary>
    public readonly struct IntentTypeId : IEquatable<IntentTypeId>
    {
        public ushort Value { get; }

        public IntentTypeId(ushort value) { Value = value; }

        public bool IsNone => Value == 0;

        public bool Equals(IntentTypeId other) => Value == other.Value;
        public override bool Equals(object obj) => obj is IntentTypeId other && Equals(other);
        public override int GetHashCode() => Value;
        public override string ToString() => "Intent#" + Value;
        public static bool operator ==(IntentTypeId a, IntentTypeId b) => a.Value == b.Value;
        public static bool operator !=(IntentTypeId a, IntentTypeId b) => a.Value != b.Value;
    }

    /// <summary>Registration of one intent type: its schema version and the largest payload accepted for it.</summary>
    public readonly struct IntentTypeInfo
    {
        public IntentTypeId Id { get; }
        public string Name { get; }
        public ushort SchemaVersion { get; }
        public int MaxPayloadBytes { get; }

        public IntentTypeInfo(IntentTypeId id, string name, ushort schemaVersion, int maxPayloadBytes)
        {
            Id = id;
            Name = name ?? string.Empty;
            SchemaVersion = schemaVersion;
            MaxPayloadBytes = maxPayloadBytes;
        }
    }

    /// <summary>Which intent types exist on the wire. Both sides build the same registry from the product's content, so a type id means the same everywhere.</summary>
    public sealed class IntentTypeRegistry
    {
        private readonly Dictionary<ushort, IntentTypeInfo> _types = new Dictionary<ushort, IntentTypeInfo>();

        public int Count => _types.Count;

        public Result Register(IntentTypeInfo info)
        {
            if (info.Id.IsNone) return Result.Failure("mp.intent.id", "Intent type id 0 is reserved. Use an id between 1 and 65535.");
            if (info.MaxPayloadBytes < 1) return Result.Failure("mp.intent.limit", "Intent '" + info.Name + "' needs a payload limit of at least 1 byte. Every intent type must declare a size limit.");
            if (_types.ContainsKey(info.Id.Value)) return Result.Failure("mp.intent.duplicate", "Intent type id " + info.Id.Value + " is already registered as '" + _types[info.Id.Value].Name + "'. Give '" + info.Name + "' another id.");
            _types.Add(info.Id.Value, info);
            return Result.Success();
        }

        public bool TryGet(IntentTypeId id, out IntentTypeInfo info) => _types.TryGetValue(id.Value, out info);

        /// <summary>Checks type, schema version and payload size. Allocation-free.</summary>
        public Result Validate(IntentTypeId id, ushort schemaVersion, int payloadLength)
        {
            if (!_types.TryGetValue(id.Value, out IntentTypeInfo info)) return Result.Failure(NetErrors.IntentUnknown);
            if (schemaVersion != info.SchemaVersion) return Result.Failure(NetErrors.IntentSchema);
            if (payloadLength < 0 || payloadLength > info.MaxPayloadBytes) return Result.Failure(NetErrors.IntentTooLarge);
            return Result.Success();
        }
    }

    /// <summary>Out-of-order window and maximal jump, both data.</summary>
    public readonly struct SequenceConfig
    {
        /// <summary>How many sequence numbers behind the newest one are still accepted (1 to 64).</summary>
        public int Window { get; }

        /// <summary>Largest allowed jump ahead of the newest accepted number.</summary>
        public int MaxAhead { get; }

        public SequenceConfig(int window, int maxAhead)
        {
            if (window < 1 || window > 64) throw new ArgumentOutOfRangeException(nameof(window), "The window must be between 1 and 64.");
            if (maxAhead < 1) throw new ArgumentOutOfRangeException(nameof(maxAhead), "MaxAhead must be at least 1.");
            Window = window;
            MaxAhead = maxAhead;
        }

        public static SequenceConfig Default => new SequenceConfig(32, 256);
    }

    /// <summary>Per-player sequence check: rejects duplicates and replays, accepts late packets once inside the window. Wrap-around safe, allocation-free.</summary>
    public sealed class SequenceTracker
    {
        private readonly SequenceConfig _config;
        private readonly uint[] _newest = new uint[PlayerId.MaxPlayers];
        private readonly ulong[] _seen = new ulong[PlayerId.MaxPlayers];   // bit k: sequence (newest - k) was accepted
        private readonly bool[] _started = new bool[PlayerId.MaxPlayers];

        public SequenceTracker(SequenceConfig config) { _config = config; }

        public Result Check(PlayerId player, uint sequence)
        {
            if (player.IsNone) return Result.Failure(NetErrors.SeqPlayer);
            int slot = player.Slot;
            if (!_started[slot])
            {
                _started[slot] = true;
                _newest[slot] = sequence;
                _seen[slot] = 1UL;
                return Result.Success();
            }

            int diff = unchecked((int)(sequence - _newest[slot]));
            if (diff > 0)
            {
                if (diff > _config.MaxAhead) return Result.Failure(NetErrors.SeqTooFarAhead);
                _seen[slot] = diff >= 64 ? 1UL : (_seen[slot] << diff) | 1UL;
                _newest[slot] = sequence;
                return Result.Success();
            }

            uint back = unchecked(_newest[slot] - sequence);
            if (back >= (uint)_config.Window) return Result.Failure(NetErrors.SeqTooOld);
            ulong bit = 1UL << (int)back;
            if ((_seen[slot] & bit) != 0) return Result.Failure(NetErrors.SeqDuplicate);
            _seen[slot] |= bit;
            return Result.Success();
        }

        /// <summary>Forgets a player, e.g. when the slot is reused after a disconnect.</summary>
        public void Reset(PlayerId player)
        {
            if (player.IsNone) return;
            _started[player.Slot] = false;
            _seen[player.Slot] = 0;
            _newest[player.Slot] = 0;
        }
    }

    /// <summary>Token bucket of one intent type: the burst size and how many ticks refill one token.</summary>
    public readonly struct RateLimit
    {
        public int Capacity { get; }
        public int RefillTicks { get; }

        public RateLimit(int capacity, int refillTicks)
        {
            if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity), "The bucket needs a capacity of at least 1.");
            if (refillTicks < 1) throw new ArgumentOutOfRangeException(nameof(refillTicks), "Refill needs at least 1 tick per token.");
            Capacity = capacity;
            RefillTicks = refillTicks;
        }
    }

    /// <summary>Token bucket per player and intent type, driven by the simulation clock so it is deterministic and testable.</summary>
    public sealed class RateLimiter
    {
        private readonly IClock _clock;
        private readonly Dictionary<ushort, int> _typeIndex = new Dictionary<ushort, int>();
        private readonly List<RateLimit> _limits = new List<RateLimit>();
        private int[] _tokens = new int[0];
        private long[] _lastTick = new long[0];
        private readonly int[] _violations = new int[PlayerId.MaxPlayers];

        public RateLimiter(IClock clock) { _clock = clock ?? throw new ArgumentNullException(nameof(clock)); }

        public Result Configure(IntentTypeId type, RateLimit limit)
        {
            if (type.IsNone) return Result.Failure("mp.rate.id", "Intent type id 0 is reserved.");
            if (_typeIndex.ContainsKey(type.Value)) return Result.Failure("mp.rate.duplicate", "A rate limit for " + type + " is already configured.");
            _typeIndex.Add(type.Value, _limits.Count);
            _limits.Add(limit);
            Array.Resize(ref _tokens, _limits.Count * PlayerId.MaxPlayers);
            Array.Resize(ref _lastTick, _limits.Count * PlayerId.MaxPlayers);
            int baseIndex = (_limits.Count - 1) * PlayerId.MaxPlayers;
            for (int s = 0; s < PlayerId.MaxPlayers; s++) { _tokens[baseIndex + s] = limit.Capacity; _lastTick[baseIndex + s] = _clock.Tick; }
            return Result.Success();
        }

        public Result TryConsume(PlayerId player, IntentTypeId type)
        {
            if (player.IsNone) return Result.Failure(NetErrors.RatePlayer);
            if (!_typeIndex.TryGetValue(type.Value, out int t)) return Result.Failure(NetErrors.RateUnconfigured);
            RateLimit limit = _limits[t];
            int i = t * PlayerId.MaxPlayers + player.Slot;
            long now = _clock.Tick;
            long tokens = _tokens[i];
            if (tokens >= limit.Capacity)
            {
                _lastTick[i] = now;
            }
            else
            {
                long add = (now - _lastTick[i]) / limit.RefillTicks;
                if (add > 0)
                {
                    tokens = Math.Min(limit.Capacity, tokens + add);
                    _lastTick[i] = tokens >= limit.Capacity ? now : _lastTick[i] + add * limit.RefillTicks;
                }
            }

            if (tokens > 0)
            {
                _tokens[i] = (int)(tokens - 1);
                return Result.Success();
            }
            _tokens[i] = 0;
            _violations[player.Slot]++;
            return Result.Failure(NetErrors.RateLimited);
        }

        /// <summary>Rejected intents of this player since the last <see cref="ResetPlayer"/>. Callers disconnect past a threshold of their choosing.</summary>
        public int ViolationCount(PlayerId player) => player.IsNone ? 0 : _violations[player.Slot];

        public void ResetPlayer(PlayerId player)
        {
            if (player.IsNone) return;
            _violations[player.Slot] = 0;
            for (int t = 0; t < _limits.Count; t++)
            {
                int i = t * PlayerId.MaxPlayers + player.Slot;
                _tokens[i] = _limits[t].Capacity;
                _lastTick[i] = _clock.Tick;
            }
        }
    }

    /// <summary>Fixed header in front of every intent payload. The sender is never part of it: the transport stamps it.</summary>
    public readonly struct EnvelopeHeader
    {
        public IntentTypeId Type { get; }
        public ushort SchemaVersion { get; }
        public uint Sequence { get; }
        public long TargetTick { get; }
        public int PayloadLength { get; }

        public EnvelopeHeader(IntentTypeId type, ushort schemaVersion, uint sequence, long targetTick, int payloadLength)
        {
            Type = type;
            SchemaVersion = schemaVersion;
            Sequence = sequence;
            TargetTick = targetTick;
            PayloadLength = payloadLength;
        }
    }

    public static class EnvelopeCodec
    {
        public static void Write(PacketWriter writer, in EnvelopeHeader header, ReadOnlySpan<byte> payload)
        {
            writer.WriteUInt16(header.Type.Value);
            writer.WriteUInt16(header.SchemaVersion);
            writer.WriteUInt32(header.Sequence);
            writer.WriteVarInt(header.TargetTick);
            writer.WriteVarUInt((uint)payload.Length);
            writer.WriteBytes(payload);
        }

        /// <summary>Reads header and payload view. A declared payload longer than the rest of the packet fails; nothing is read outside the packet.</summary>
        public static Result TryRead(PacketReader reader, out EnvelopeHeader header, out ReadOnlySpan<byte> payload)
        {
            ushort type = reader.ReadUInt16();
            ushort schema = reader.ReadUInt16();
            uint sequence = reader.ReadUInt32();
            long tick = reader.ReadVarInt();
            ulong length = reader.ReadVarUInt();
            if (reader.Failed || length > (ulong)reader.Remaining)
            {
                header = default;
                payload = ReadOnlySpan<byte>.Empty;
                return Result.Failure(NetErrors.EnvelopeMalformed);
            }
            payload = reader.ReadSpan((int)length);
            header = new EnvelopeHeader(new IntentTypeId(type), schema, sequence, tick, (int)length);
            return Result.Success();
        }
    }

    /// <summary>Admission check of the server pipeline: registered type, size, rate limit, then sequence. The first failing check wins.</summary>
    public sealed class IntentGate
    {
        private readonly IntentTypeRegistry _registry;
        private readonly SequenceTracker _sequences;
        private readonly RateLimiter _limiter;

        public IntentGate(IntentTypeRegistry registry, SequenceTracker sequences, RateLimiter limiter)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _sequences = sequences ?? throw new ArgumentNullException(nameof(sequences));
            _limiter = limiter ?? throw new ArgumentNullException(nameof(limiter));
        }

        public Result Admit(PlayerId player, in EnvelopeHeader header)
        {
            Result r = _registry.Validate(header.Type, header.SchemaVersion, header.PayloadLength);
            if (r.IsFailure) return r;
            r = _limiter.TryConsume(player, header.Type);
            if (r.IsFailure) return r;
            return _sequences.Check(player, header.Sequence);
        }
    }
}

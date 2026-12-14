using System;
using Curitor.Core.Abstractions;

namespace Curitor.Multiplayer
{
    /// <summary>
    /// A set of entity records sorted by id: an id plus a fixed number of quantized integer fields. The caller decides what the fields mean
    /// (for example x, y, hp, kind). Fixed capacity, so filling and copying never allocate.
    /// </summary>
    public sealed class SnapshotBuffer
    {
        private readonly uint[] _ids;
        private readonly int[] _values;

        public int Capacity { get; }
        public int FieldCount { get; }
        public int Count { get; private set; }

        /// <summary>Simulation tick the content belongs to. Deltas name the baseline by this tick.</summary>
        public uint Tick { get; set; }

        public SnapshotBuffer(int capacity, int fieldCount)
        {
            if (capacity < 1 || capacity > 1 << 20) throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be between 1 and 1048576.");
            if (fieldCount < 1 || fieldCount > 8) throw new ArgumentOutOfRangeException(nameof(fieldCount), "A record has 1 to 8 fields.");
            Capacity = capacity;
            FieldCount = fieldCount;
            _ids = new uint[capacity];
            _values = new int[capacity * fieldCount];
        }

        public void Clear() { Count = 0; }

        /// <summary>Appends a record. Ids must ascend strictly; returns false when full, out of order or the field count is wrong.</summary>
        public bool Add(uint id, ReadOnlySpan<int> fields)
        {
            if (Count >= Capacity || fields.Length != FieldCount) return false;
            if (Count > 0 && id <= _ids[Count - 1]) return false;
            if (id == uint.MaxValue) return false;
            _ids[Count] = id;
            fields.CopyTo(new Span<int>(_values, Count * FieldCount, FieldCount));
            Count++;
            return true;
        }

        public uint IdAt(int index) => _ids[index];

        public int Field(int index, int field) => _values[index * FieldCount + field];

        public bool TryFind(uint id, out int index)
        {
            int lo = 0, hi = Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                uint v = _ids[mid];
                if (v == id) { index = mid; return true; }
                if (v < id) lo = mid + 1; else hi = mid - 1;
            }
            index = -1;
            return false;
        }

        public void CopyFrom(SnapshotBuffer other)
        {
            if (other.FieldCount != FieldCount || other.Count > Capacity) throw new ArgumentException("The source does not fit: field count " + other.FieldCount + " vs " + FieldCount + ", count " + other.Count + " vs capacity " + Capacity + ".");
            Array.Copy(other._ids, _ids, other.Count);
            Array.Copy(other._values, _values, other.Count * FieldCount);
            Count = other.Count;
            Tick = other.Tick;
        }

        /// <summary>Same records and values; the tick is not compared.</summary>
        public bool ContentEquals(SnapshotBuffer other)
        {
            if (other == null || other.Count != Count || other.FieldCount != FieldCount) return false;
            for (int i = 0; i < Count; i++) if (_ids[i] != other._ids[i]) return false;
            int n = Count * FieldCount;
            for (int i = 0; i < n; i++) if (_values[i] != other._values[i]) return false;
            return true;
        }

        internal uint[] Ids => _ids;
        internal int[] Values => _values;
        internal void SetCount(int count) { Count = count; }
    }

    /// <summary>
    /// Per-player relevance by distance. The fields <c>xField</c> and <c>yField</c> of the snapshot are positions in snapshot units;
    /// entities farther than the radius are not sent to that player. A pinned entity (the player's own) is always sent and ranks first.
    /// </summary>
    public sealed class InterestFilter
    {
        private readonly long[] _x = new long[PlayerId.MaxPlayers];
        private readonly long[] _y = new long[PlayerId.MaxPlayers];
        private readonly uint[] _pinned = new uint[PlayerId.MaxPlayers];
        private readonly bool[] _hasPinned = new bool[PlayerId.MaxPlayers];
        private readonly bool[] _set = new bool[PlayerId.MaxPlayers];

        public int XField { get; }
        public int YField { get; }
        public long RadiusUnits { get; }

        public InterestFilter(int xField, int yField, long radiusUnits)
        {
            if (xField < 0 || yField < 0 || xField > 7 || yField > 7) throw new ArgumentOutOfRangeException(nameof(xField), "Field indices must be 0 to 7.");
            if (radiusUnits < 0) throw new ArgumentOutOfRangeException(nameof(radiusUnits));
            XField = xField;
            YField = yField;
            RadiusUnits = radiusUnits;
        }

        public void SetViewer(PlayerId player, int x, int y)
        {
            if (player.IsNone) throw new ArgumentException("A viewer needs a valid PlayerId.", nameof(player));
            _x[player.Slot] = x;
            _y[player.Slot] = y;
            _set[player.Slot] = true;
        }

        public void SetViewer(PlayerId player, int x, int y, uint pinnedEntityId)
        {
            SetViewer(player, x, y);
            _pinned[player.Slot] = pinnedEntityId;
            _hasPinned[player.Slot] = true;
        }

        public bool HasViewer(PlayerId player) => player.IsValid && _set[player.Slot];

        internal long Distance2(PlayerId player, SnapshotBuffer buffer, int index)
        {
            int slot = player.Slot;
            if (_hasPinned[slot] && buffer.IdAt(index) == _pinned[slot]) return 0;
            long dx = buffer.Field(index, XField) - _x[slot];
            long dy = buffer.Field(index, YField) - _y[slot];
            return dx * dx + dy * dy;
        }
    }

    public struct EncodeStats
    {
        /// <summary>Bytes written.</summary>
        public int Bytes;

        /// <summary>New or changed records in the packet.</summary>
        public int Included;

        /// <summary>Removals in the packet.</summary>
        public int Removed;

        /// <summary>Changed records that did not fit and wait for a later packet.</summary>
        public int Dropped;

        public bool Truncated;
    }

    internal static class SnapshotWire
    {
        public const byte Magic = 0xC7;
        public const byte KindFull = 0;
        public const byte KindDelta = 1;

        /// <summary>Upper bound of the fixed part: magic, kind, field count, tick, baseline tick, two counts.</summary>
        public const int HeaderMaxBytes = 3 + 5 + 5 + 3 + 3;
    }

    /// <summary>
    /// Encodes the world state for one viewer: a full snapshot (no baseline) or a delta against the baseline the viewer acknowledged.
    /// Interest filtering and the hard size limit decide what is sent; what does not fit goes out by priority (closest first) in later packets.
    /// <c>clientView</c> receives what the receiver holds after decoding the packet; keep it as the next baseline once the packet is acknowledged.
    /// Scratch memory is allocated once in the constructor; encoding allocates nothing.
    /// </summary>
    public sealed class SnapshotEncoder
    {
        private readonly int _capacity;
        private readonly int _fieldCount;
        private readonly SnapshotBuffer _empty;
        private readonly bool[] _inSet;
        private readonly long[] _dist;
        private readonly int[] _baseIdx;
        private readonly int[] _mask;
        private readonly int[] _cost;
        private readonly bool[] _send;
        private readonly long[] _keys;
        private readonly int[] _order;
        private readonly bool[] _remCand;
        private readonly bool[] _remSel;

        public SnapshotEncoder(int maxEntities, int fieldCount)
        {
            _capacity = maxEntities;
            _fieldCount = fieldCount;
            _empty = new SnapshotBuffer(1, fieldCount);
            _inSet = new bool[maxEntities];
            _dist = new long[maxEntities];
            _baseIdx = new int[maxEntities];
            _mask = new int[maxEntities];
            _cost = new int[maxEntities];
            _send = new bool[maxEntities];
            _keys = new long[maxEntities];
            _order = new int[maxEntities];
            _remCand = new bool[maxEntities];
            _remSel = new bool[maxEntities];
        }

        public Result Encode(SnapshotBuffer current, SnapshotBuffer baseline, PlayerId viewer, InterestFilter interest, int maxPacketBytes, PacketWriter writer, SnapshotBuffer clientView, out EncodeStats stats)
        {
            stats = default;
            bool delta = baseline != null;
            SnapshotBuffer from = delta ? baseline : _empty;
            if (current.FieldCount != _fieldCount || from.FieldCount != _fieldCount || clientView.FieldCount != _fieldCount
                || ReferenceEquals(clientView, baseline) || ReferenceEquals(clientView, current)) return Result.Failure(NetErrors.SnapshotArgument);
            if (current.Count > _capacity || from.Count > _capacity || clientView.Capacity < Math.Max(current.Count, from.Count)) return Result.Failure(NetErrors.SnapshotCapacity);

            int limit = Math.Min(maxPacketBytes, writer.Capacity);
            int budget = limit - SnapshotWire.HeaderMaxBytes;
            if (budget < 0) return Result.Failure(NetErrors.SnapshotLimit);

            int n = current.Count;
            int bn = from.Count;
            bool filtering = interest != null && interest.HasViewer(viewer);

            // pass 1: relevance and distance
            for (int i = 0; i < n; i++)
            {
                long d = filtering ? interest.Distance2(viewer, current, i) : 0;
                _dist[i] = d;
                _inSet[i] = !filtering || d <= interest.RadiusUnits * interest.RadiusUnits;
                _send[i] = false;
            }

            // pass 2: match current against baseline (both ascending), find removal candidates
            int bp = 0;
            for (int j = 0; j < bn; j++) { _remCand[j] = false; _remSel[j] = false; }
            for (int i = 0; i < n; i++)
            {
                uint id = current.IdAt(i);
                while (bp < bn && from.IdAt(bp) < id) { _remCand[bp] = true; bp++; }
                if (bp < bn && from.IdAt(bp) == id)
                {
                    _baseIdx[i] = bp;
                    if (!_inSet[i]) _remCand[bp] = true;
                    bp++;
                }
                else
                {
                    _baseIdx[i] = -1;
                }
            }
            while (bp < bn) { _remCand[bp] = true; bp++; }

            // removals first: they are tiny and keep the receiver from showing ghosts
            int removedCount = 0;
            for (int j = 0; j < bn; j++)
            {
                if (!_remCand[j]) continue;
                int cost = PacketWriter.VarUIntSize(from.IdAt(j));
                if (cost > budget) break;
                budget -= cost;
                _remSel[j] = true;
                removedCount++;
            }

            // pass 3: changed or new records, ranked by distance
            int candidates = 0;
            int fieldCount = _fieldCount;
            int fullMask = (1 << fieldCount) - 1;
            for (int i = 0; i < n; i++)
            {
                if (!_inSet[i]) continue;
                int b = _baseIdx[i];
                int mask = 0;
                int cost = PacketWriter.VarUIntSize(current.IdAt(i)) + 1;
                if (b < 0)
                {
                    mask = fullMask;
                    for (int k = 0; k < fieldCount; k++) cost += PacketWriter.VarUIntSize(PacketWriter.ZigZag(current.Field(i, k)));
                }
                else
                {
                    for (int k = 0; k < fieldCount; k++)
                    {
                        long diff = (long)current.Field(i, k) - from.Field(b, k);
                        if (diff == 0) continue;
                        mask |= 1 << k;
                        cost += PacketWriter.VarUIntSize(PacketWriter.ZigZag(diff));
                    }
                    if (mask == 0) continue;
                }
                _mask[i] = mask;
                _cost[i] = cost;
                // records the receiver does not hold yet (no baseline entry) rank before updates of known ones, then closest first:
                // otherwise a tail of the id range that never fits next to the always-changing head would never be delivered
                _keys[candidates] = ((b < 0 ? 0L : 1L) << 62) | (Math.Min(_dist[i], (1L << 41) - 1) << 20) | (long)i;
                _order[candidates] = i;
                candidates++;
            }
            Array.Sort(_keys, _order, 0, candidates);

            int included = 0;
            for (int c = 0; c < candidates; c++)
            {
                int i = _order[c];
                if (_cost[i] > budget) break;   // strict priority: nothing farther may overtake a nearer record that did not fit
                budget -= _cost[i];
                _send[i] = true;
                included++;
            }

            // write
            writer.WriteByte(SnapshotWire.Magic);
            writer.WriteByte(delta ? SnapshotWire.KindDelta : SnapshotWire.KindFull);
            writer.WriteByte((byte)fieldCount);
            writer.WriteVarUInt(current.Tick);
            if (delta) writer.WriteVarUInt(baseline.Tick);
            writer.WriteVarUInt((uint)removedCount);
            uint nextId = 0;
            for (int j = 0; j < bn; j++)
            {
                if (!_remSel[j]) continue;
                uint id = from.IdAt(j);
                writer.WriteVarUInt(id - nextId);
                nextId = id + 1;
            }
            writer.WriteVarUInt((uint)included);
            nextId = 0;
            for (int i = 0; i < n; i++)
            {
                if (!_send[i]) continue;
                uint id = current.IdAt(i);
                writer.WriteVarUInt(id - nextId);
                nextId = id + 1;
                int mask = _mask[i];
                writer.WriteByte((byte)mask);
                int b = _baseIdx[i];
                for (int k = 0; k < fieldCount; k++)
                {
                    if ((mask & (1 << k)) == 0) continue;
                    long diff = b < 0 ? current.Field(i, k) : (long)current.Field(i, k) - from.Field(b, k);
                    writer.WriteVarInt(diff);
                }
            }
            if (writer.Overflow || writer.Length > limit) return Result.Failure(NetErrors.SnapshotLimit);

            // what the receiver holds afterwards
            clientView.Clear();
            clientView.Tick = current.Tick;
            int ci = 0, bi = 0;
            Span<int> record = stackalloc int[fieldCount];
            while (ci < n || bi < bn)
            {
                long cid = ci < n ? current.IdAt(ci) : long.MaxValue;
                long bid = bi < bn ? from.IdAt(bi) : long.MaxValue;
                if (bid < cid)
                {
                    if (!_remSel[bi] && !AddRecord(clientView, from, bi, record)) return Result.Failure(NetErrors.SnapshotCapacity);
                    bi++;
                }
                else if (cid < bid)
                {
                    if (_send[ci] && !AddRecord(clientView, current, ci, record)) return Result.Failure(NetErrors.SnapshotCapacity);
                    ci++;
                }
                else
                {
                    bool ok;
                    if (!_inSet[ci]) ok = _remSel[bi] || AddRecord(clientView, from, bi, record);
                    else if (_send[ci]) ok = AddRecord(clientView, current, ci, record);
                    else ok = AddRecord(clientView, from, bi, record);   // unchanged, or changed but not sent yet
                    if (!ok) return Result.Failure(NetErrors.SnapshotCapacity);
                    ci++;
                    bi++;
                }
            }

            stats.Bytes = writer.Length;
            stats.Included = included;
            stats.Removed = removedCount;
            stats.Dropped = candidates - included;
            stats.Truncated = stats.Dropped > 0 || removedCount < CountTrue(_remCand, bn);
            return Result.Success();
        }

        private static int CountTrue(bool[] flags, int count)
        {
            int c = 0;
            for (int i = 0; i < count; i++) if (flags[i]) c++;
            return c;
        }

        private bool AddRecord(SnapshotBuffer target, SnapshotBuffer source, int index, Span<int> scratch)
        {
            for (int k = 0; k < scratch.Length; k++) scratch[k] = source.Field(index, k);
            return target.Add(source.IdAt(index), scratch);
        }
    }

    /// <summary>Decodes snapshot packets. Corrupt, truncated or oversized input returns a failed result; it never throws and never writes past the buffers.</summary>
    public sealed class SnapshotDecoder
    {
        private readonly int _capacity;
        private readonly int _fieldCount;
        private readonly SnapshotBuffer _empty;
        private readonly SnapshotBuffer _merged;
        private readonly bool[] _removed;
        private readonly uint[] _addedIds;
        private readonly int[] _addedValues;

        public SnapshotDecoder(int maxEntities, int fieldCount)
        {
            _capacity = maxEntities;
            _fieldCount = fieldCount;
            _empty = new SnapshotBuffer(1, fieldCount);
            _merged = new SnapshotBuffer(maxEntities, fieldCount);
            _removed = new bool[maxEntities];
            _addedIds = new uint[maxEntities];
            _addedValues = new int[maxEntities * fieldCount];
        }

        /// <summary>
        /// Rebuilds the state into <paramref name="output"/>. A delta needs the baseline the sender used (matched by tick); a full snapshot ignores it.
        /// The output must be a different object than the baseline; copy it back with <see cref="SnapshotBuffer.CopyFrom"/> when it becomes the next baseline.
        /// </summary>
        public Result Decode(PacketReader reader, SnapshotBuffer baseline, SnapshotBuffer output)
        {
            if (output.FieldCount != _fieldCount || output.Capacity < _capacity || ReferenceEquals(output, baseline)) return Result.Failure(NetErrors.SnapshotArgument);
            if (reader.ReadByte() != SnapshotWire.Magic) return Result.Failure(NetErrors.SnapshotMalformed);
            byte kind = reader.ReadByte();
            int fieldCount = reader.ReadByte();
            ulong tick = reader.ReadVarUInt();
            if (reader.Failed || kind > SnapshotWire.KindDelta || tick > uint.MaxValue) return Result.Failure(NetErrors.SnapshotMalformed);
            if (fieldCount != _fieldCount) return Result.Failure(NetErrors.SnapshotSchema);

            SnapshotBuffer from = _empty;
            if (kind == SnapshotWire.KindDelta)
            {
                ulong baselineTick = reader.ReadVarUInt();
                if (reader.Failed) return Result.Failure(NetErrors.SnapshotMalformed);
                if (baseline == null || baseline.Tick != baselineTick || baseline.FieldCount != _fieldCount || baseline.Count > _capacity) return Result.Failure(NetErrors.SnapshotBaseline);
                from = baseline;
            }
            int bn = from.Count;

            ulong removedCount = reader.ReadVarUInt();
            if (reader.Failed || removedCount > (ulong)bn) return Result.Failure(NetErrors.SnapshotMalformed);
            for (int j = 0; j < bn; j++) _removed[j] = false;
            int bp = 0;
            ulong nextId = 0;
            for (ulong r = 0; r < removedCount; r++)
            {
                ulong id = nextId + reader.ReadVarUInt();
                if (reader.Failed || id >= uint.MaxValue) return Result.Failure(NetErrors.SnapshotMalformed);
                nextId = id + 1;
                while (bp < bn && from.IdAt(bp) < id) bp++;
                if (bp >= bn || from.IdAt(bp) != id) return Result.Failure(NetErrors.SnapshotRemoval);
                _removed[bp] = true;
                bp++;
            }

            ulong changedCount = reader.ReadVarUInt();
            if (reader.Failed || changedCount > (ulong)_capacity) return Result.Failure(NetErrors.SnapshotTooMany);
            output.CopyFrom(from);
            int fields = _fieldCount;
            int fullMask = (1 << fields) - 1;
            int op = 0, added = 0;
            nextId = 0;
            for (ulong c = 0; c < changedCount; c++)
            {
                ulong id = nextId + reader.ReadVarUInt();
                int mask = reader.ReadByte();
                if (reader.Failed || id >= uint.MaxValue || (mask & ~fullMask) != 0) return Result.Failure(NetErrors.SnapshotMalformed);
                nextId = id + 1;
                while (op < bn && output.Ids[op] < id) op++;
                bool exists = op < bn && output.Ids[op] == id;
                if (exists && _removed[op]) return Result.Failure(NetErrors.SnapshotRemoval);
                if (!exists && added >= _capacity) return Result.Failure(NetErrors.SnapshotTooMany);
                if (!exists) Array.Clear(_addedValues, added * fields, fields);   // a new record starts at zero
                for (int k = 0; k < fields; k++)
                {
                    if ((mask & (1 << k)) == 0) continue;
                    long diff = reader.ReadVarInt();
                    if (reader.Failed) return Result.Failure(NetErrors.SnapshotMalformed);
                    long value = (exists ? output.Values[op * fields + k] : _addedValues[added * fields + k]) + diff;
                    if (value < int.MinValue || value > int.MaxValue) return Result.Failure(NetErrors.SnapshotMalformed);
                    if (exists) output.Values[op * fields + k] = (int)value;
                    else _addedValues[added * fields + k] = (int)value;
                }
                if (!exists)
                {
                    _addedIds[added] = (uint)id;
                    added++;
                }
            }
            if (reader.Failed || reader.Remaining != 0) return Result.Failure(NetErrors.SnapshotMalformed);

            // merge baseline records (minus removals) with the new ones
            int total = 0;
            for (int j = 0; j < bn; j++) if (!_removed[j]) total++;
            total += added;
            if (total > _capacity) return Result.Failure(NetErrors.SnapshotTooMany);
            _merged.SetCount(0);
            int mi = 0, ai = 0, oi = 0;
            while (oi < bn || ai < added)
            {
                while (oi < bn && _removed[oi]) oi++;
                if (oi >= bn && ai >= added) break;
                bool takeOld = oi < bn && (ai >= added || output.Ids[oi] < _addedIds[ai]);
                if (takeOld)
                {
                    _merged.Ids[mi] = output.Ids[oi];
                    Array.Copy(output.Values, oi * fields, _merged.Values, mi * fields, fields);
                    oi++;
                }
                else
                {
                    _merged.Ids[mi] = _addedIds[ai];
                    Array.Copy(_addedValues, ai * fields, _merged.Values, mi * fields, fields);
                    ai++;
                }
                mi++;
            }
            _merged.SetCount(mi);
            _merged.Tick = (uint)tick;
            output.CopyFrom(_merged);
            return Result.Success();
        }
    }
}

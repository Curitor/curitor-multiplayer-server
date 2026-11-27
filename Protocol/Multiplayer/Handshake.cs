using System;
using Curitor.Core.Abstractions;

namespace Curitor.Multiplayer
{
    public static class ProductIds
    {
        /// <summary>Stable 32-bit id of a product name (FNV-1a), identical on every platform.</summary>
        public static uint Hash(string productName)
        {
            if (productName == null) throw new ArgumentNullException(nameof(productName));
            uint h = 2166136261u;
            for (int i = 0; i < productName.Length; i++)
            {
                h = (h ^ (byte)productName[i]) * 16777619u;
                h = (h ^ (byte)(productName[i] >> 8)) * 16777619u;
            }
            return h;
        }
    }

    /// <summary>
    /// Hash over the content catalog (ids plus a content version each). Both sides must compute the same value, otherwise StableIds could mean different things.
    /// Entries are mixed to 64 bits and added, so the result does not depend on the order in which entries are enumerated.
    /// </summary>
    public static class CatalogHash
    {
        public static ulong Entry(string stableId, ulong contentHash)
        {
            if (stableId == null) throw new ArgumentNullException(nameof(stableId));
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < stableId.Length; i++)
            {
                h = (h ^ (byte)stableId[i]) * 1099511628211UL;
                h = (h ^ (byte)(stableId[i] >> 8)) * 1099511628211UL;
            }
            h ^= contentHash + 0x9E3779B97F4A7C15UL + (h << 6) + (h >> 2);
            h ^= h >> 30; h *= 0xBF58476D1CE4E5B9UL;
            h ^= h >> 27; h *= 0x94D049BB133111EBUL;
            h ^= h >> 31;
            return h;
        }

        public static ulong Combine(ulong a, ulong b) => unchecked(a + b);
    }

    public readonly struct HandshakeRequest
    {
        public uint ProductId { get; }
        public ushort ProtocolVersion { get; }
        public ulong CatalogHash { get; }

        public HandshakeRequest(uint productId, ushort protocolVersion, ulong catalogHash)
        {
            ProductId = productId;
            ProtocolVersion = protocolVersion;
            CatalogHash = catalogHash;
        }
    }

    public enum HandshakeReject : byte { None, ProductMismatch, ProtocolTooOld, ProtocolTooNew, CatalogMismatch }

    /// <summary>The host's side of the join handshake: same product, a supported protocol version and the same content catalog.</summary>
    public sealed class HandshakeValidator
    {
        private static readonly Error[] Errors =
        {
            default,
            new Error("mp.handshake.product_mismatch", "The client belongs to another product. Join a session of the same product."),
            new Error("mp.handshake.protocol_too_old", "The client's protocol version is older than the host supports. Update the client."),
            new Error("mp.handshake.protocol_too_new", "The client's protocol version is newer than the host. Update the host or use the same build."),
            new Error("mp.handshake.catalog_mismatch", "The content catalog differs from the host's. Both sides need the same version and the same content packs.")
        };

        public uint ProductId { get; }
        public ushort ProtocolVersion { get; }
        public ushort MinProtocolVersion { get; }
        public ulong CatalogHash { get; }

        public HandshakeValidator(uint productId, ushort protocolVersion, ushort minProtocolVersion, ulong catalogHash)
        {
            if (minProtocolVersion > protocolVersion) throw new ArgumentOutOfRangeException(nameof(minProtocolVersion), "The minimum protocol version cannot exceed the current one.");
            ProductId = productId;
            ProtocolVersion = protocolVersion;
            MinProtocolVersion = minProtocolVersion;
            CatalogHash = catalogHash;
        }

        public HandshakeReject Evaluate(in HandshakeRequest request)
        {
            if (request.ProductId != ProductId) return HandshakeReject.ProductMismatch;
            if (request.ProtocolVersion > ProtocolVersion) return HandshakeReject.ProtocolTooNew;
            if (request.ProtocolVersion < MinProtocolVersion) return HandshakeReject.ProtocolTooOld;
            if (request.CatalogHash != CatalogHash) return HandshakeReject.CatalogMismatch;
            return HandshakeReject.None;
        }

        public Result Check(in HandshakeRequest request)
        {
            HandshakeReject reject = Evaluate(request);
            return reject == HandshakeReject.None ? Result.Success() : Result.Failure(Errors[(int)reject]);
        }
    }

    public static class HandshakeCodec
    {
        public static void WriteRequest(PacketWriter writer, in HandshakeRequest request)
        {
            writer.WriteUInt32(request.ProductId);
            writer.WriteUInt16(request.ProtocolVersion);
            writer.WriteUInt64(request.CatalogHash);
        }

        public static Result TryReadRequest(PacketReader reader, out HandshakeRequest request)
        {
            uint product = reader.ReadUInt32();
            ushort protocol = reader.ReadUInt16();
            ulong catalog = reader.ReadUInt64();
            if (reader.Failed)
            {
                request = default;
                return Result.Failure(NetErrors.HandshakeMalformed);
            }
            request = new HandshakeRequest(product, protocol, catalog);
            return Result.Success();
        }
    }
}

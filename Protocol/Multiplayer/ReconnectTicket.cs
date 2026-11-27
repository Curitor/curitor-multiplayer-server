using System;
using Curitor.Core.Abstractions;

namespace Curitor.Multiplayer
{
    /// <summary>
    /// Port for signing and verifying reconnect tickets (for example HMAC-SHA256 with a per-session key). The domain ships no cryptography:
    /// the host or server adapter supplies the implementation.
    /// </summary>
    [ExtensionPoint]
    public interface ITicketSigner
    {
        /// <summary>Bytes of the signature, at most 64.</summary>
        int SignatureLength { get; }

        void Sign(ReadOnlySpan<byte> payload, Span<byte> signature);

        bool Verify(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> signature);
    }

    /// <summary>Lets a dropped player take the same slot back until <see cref="ExpiryTick"/>.</summary>
    public readonly struct ReconnectTicket
    {
        public PlayerId Player { get; }
        public ulong SessionId { get; }
        public long ExpiryTick { get; }

        public ReconnectTicket(PlayerId player, ulong sessionId, long expiryTick)
        {
            Player = player;
            SessionId = sessionId;
            ExpiryTick = expiryTick;
        }
    }

    /// <summary>Wire format: slot (1 byte), session id (8), expiry tick (8), then the signature over those 17 bytes.</summary>
    public static class TicketCodec
    {
        public const int PayloadBytes = 17;
        public const int MaxSignatureBytes = 64;

        public static void Write(PacketWriter writer, in ReconnectTicket ticket, ITicketSigner signer)
        {
            if (ticket.Player.IsNone) throw new ArgumentException("A ticket needs a valid player slot.", nameof(ticket));
            int sigLen = signer.SignatureLength;
            if (sigLen < 1 || sigLen > MaxSignatureBytes) throw new ArgumentException("Signature length must be 1 to " + MaxSignatureBytes + ".", nameof(signer));
            int start = writer.Length;
            writer.WriteByte((byte)ticket.Player.Slot);
            writer.WriteUInt64(ticket.SessionId);
            writer.WriteInt64(ticket.ExpiryTick);
            if (writer.Overflow) return;
            Span<byte> signature = stackalloc byte[sigLen];
            signer.Sign(new ReadOnlySpan<byte>(writer.Buffer, writer.Offset + start, PayloadBytes), signature);
            writer.WriteBytes(signature);
        }

        /// <summary>Checks length, signature and expiry (in this order). Never throws on malformed input.</summary>
        public static Result<ReconnectTicket> TryRead(PacketReader reader, ITicketSigner signer, long nowTick)
        {
            int sigLen = signer.SignatureLength;
            if (reader.Remaining < PayloadBytes + sigLen) return Result<ReconnectTicket>.Failure(NetErrors.TicketMalformed);
            ReadOnlySpan<byte> payload = reader.ReadSpan(PayloadBytes);
            ReadOnlySpan<byte> signature = reader.ReadSpan(sigLen);
            if (reader.Failed) return Result<ReconnectTicket>.Failure(NetErrors.TicketMalformed);
            if (!signer.Verify(payload, signature)) return Result<ReconnectTicket>.Failure(NetErrors.TicketSignature);

            if (!PlayerId.TryFromSlot(payload[0], out PlayerId player)) return Result<ReconnectTicket>.Failure(NetErrors.TicketMalformed);
            ulong session = 0;
            for (int i = 0; i < 8; i++) session |= (ulong)payload[1 + i] << (8 * i);
            ulong expiry = 0;
            for (int i = 0; i < 8; i++) expiry |= (ulong)payload[9 + i] << (8 * i);
            long expiryTick = unchecked((long)expiry);
            if (nowTick > expiryTick) return Result<ReconnectTicket>.Failure(NetErrors.TicketExpired);
            return Result<ReconnectTicket>.Success(new ReconnectTicket(player, session, expiryTick));
        }
    }
}

using System;
using System.Collections.Generic;
using System.Text;
using Curitor.Core.Abstractions;
using Curitor.Data;

namespace Curitor.Multiplayer
{
    public enum ServerAvailability { Checking, Available, Unavailable }

    /// <summary>Read-only preflight on the game transport. Never sends Hello or occupies a player slot.</summary>
    public sealed class ServerAvailabilityProbe
    {
        public const byte RequestKind = 8;
        public const byte ReplyKind = 9;
        /// <summary>Pack list of the server (ADR-0026), sent just before a catalog-mismatch reply: nonce, count, then per pack id, version, kind and fingerprint. Old clients skip it (not 6 bytes).</summary>
        public const byte PackListKind = 10;
        public const int MaxPacks = 16;
        public const int MaxIdChars = 64;
        public const int MaxVersionChars = 16;
        private readonly IReadOnlyList<ContentPackInfo> _localPacks;
        private readonly ITransport _transport;
        private readonly ConnectionId _server;
        private readonly uint _nonce;
        private readonly byte[] _request = new byte[32];
        private readonly byte[] _rx = new byte[4096];
        private readonly PacketReader _reader = new PacketReader();
        private readonly int _length;
        private readonly double _deadline;
        private bool _sent;
        private List<ContentPackInfo> _serverPacks;

        public ServerAvailability State { get; private set; } = ServerAvailability.Checking;
        public string Message { get; private set; } = "Checking server…";

        /// <summary>The content packs the server named in its catalog-mismatch answer; empty when it sent none (an older server, or the mismatch is not about packs).</summary>
        public IReadOnlyList<ContentPackInfo> ServerPacks => (IReadOnlyList<ContentPackInfo>)_serverPacks ?? Array.Empty<ContentPackInfo>();

        public ServerAvailabilityProbe(ITransport transport, ConnectionId server, HandshakeRequest request, uint nonce, double now, double timeoutSeconds = 4, IReadOnlyList<ContentPackInfo> localPacks = null)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _server = server;
            _nonce = nonce;
            _localPacks = localPacks;
            _deadline = now + timeoutSeconds;
            var writer = new PacketWriter();
            writer.Reset(_request, 0, _request.Length);
            writer.WriteByte(RequestKind);
            writer.WriteUInt32(nonce);
            HandshakeCodec.WriteRequest(writer, request);
            _length = writer.Length;
        }

        public void Update(double now)
        {
            if (State != ServerAvailability.Checking) return;
            if (now >= _deadline) { Fail("No compatible server response. Check the address and start the matching game server."); return; }
            if (!_sent && _transport.IsConnected(_server))
            {
                Result sent = _transport.Send(_server, TransportChannel.Reliable, new ArraySegment<byte>(_request, 0, _length));
                if (sent.IsFailure) { Fail("The server check could not be sent. Check the connection."); return; }
                _sent = true;
            }
            while (_transport.TryReceive(_rx, out TransportMessage packet))
            {
                if (packet.From.Equals(_server) && packet.Length > 6 && _rx[0] == PackListKind) { ReadPackList(packet.Length); continue; }
                if (!packet.From.Equals(_server) || packet.Length != 6 || _rx[0] != ReplyKind) continue;
                _reader.Reset(_rx, 1, packet.Length - 1);
                uint nonce = _reader.ReadUInt32();
                byte rejection = _reader.ReadByte();
                if (_reader.Failed || nonce != _nonce) continue;
                if (rejection != 0)
                {
                    Fail(rejection == ServerWire.RejectReconnecting ? "A player is reconnecting. Try again in a few seconds."
                        : rejection == ServerWire.RejectFull ? "The server is full. Try again when a slot is free."
                        : CatalogMessage(rejection));
                    return;
                }
                State = ServerAvailability.Available;
                Message = "Server responded. Ready to join.";
                return;
            }
        }

        private string CatalogMessage(byte rejection)
        {
            const string generic = "The server uses another product, protocol or content version. Use a matching server build.";
            if (rejection != (byte)HandshakeReject.CatalogMismatch || _serverPacks == null) return generic;
            List<string> problems = ContentPackRules.JoinProblems(_serverPacks, _localPacks ?? Array.Empty<ContentPackInfo>());
            return problems.Count == 0 ? generic : "Your content packs differ from the server's: " + string.Join(" ", problems);
        }

        private void ReadPackList(int length)
        {
            _reader.Reset(_rx, 1, length - 1);
            uint nonce = _reader.ReadUInt32();
            int count = _reader.ReadByte();
            if (_reader.Failed || nonce != _nonce || count > MaxPacks) return;
            var list = new List<ContentPackInfo>(count);
            for (int i = 0; i < count; i++)
            {
                string id = ReadText(_reader, MaxIdChars);
                string version = ReadText(_reader, MaxVersionChars);
                byte kind = _reader.ReadByte();
                ulong fingerprint = _reader.ReadUInt64();
                if (_reader.Failed) return;
                list.Add(new ContentPackInfo(id, version, kind == (byte)ContentPackKind.Simulation ? ContentPackKind.Simulation : ContentPackKind.Cosmetic, fingerprint));
            }
            if (_reader.Remaining != 0) return;
            _serverPacks = list;
        }

        /// <summary>Length-prefixed UTF-8 (one length byte). Used by the server to write the pack list and here to read it.</summary>
        internal static void WriteText(PacketWriter writer, string text, int maxChars)
        {
            string t = text ?? string.Empty;
            if (t.Length > maxChars) t = t.Substring(0, maxChars);
            byte[] bytes = Encoding.UTF8.GetBytes(t);
            writer.WriteByte((byte)bytes.Length);
            writer.WriteBytes(bytes);
        }

        internal static int TextSize(string text, int maxChars)
        {
            string t = text ?? string.Empty;
            if (t.Length > maxChars) t = t.Substring(0, maxChars);
            return 1 + Encoding.UTF8.GetByteCount(t);
        }

        private static string ReadText(PacketReader reader, int maxChars)
        {
            int length = reader.ReadByte();
            ReadOnlySpan<byte> bytes = reader.ReadSpan(length);
            return reader.Failed || length > maxChars * 3 ? string.Empty : Encoding.UTF8.GetString(bytes);
        }

        private void Fail(string message) { State = ServerAvailability.Unavailable; Message = message; }
    }
}

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace Curitor.Multiplayer
{
    /// <summary>
    /// <see cref="IDatagramSocket"/> over a real non-blocking UDP socket (IPv4). Pass port 0 to let the system pick a free port (read it from
    /// <see cref="Port"/>); never hard-code ports in tests. On netstandard 2.1 <c>Socket.ReceiveFrom</c> allocates the sender endpoint per datagram; a
    /// server on .NET 8 can swap in its own <see cref="IDatagramSocket"/> that uses the allocation free <c>SocketAddress</c> overloads.
    /// </summary>
    public sealed class SystemUdpSocket : IDatagramSocket, IDisposable
    {
        private readonly Socket _socket;
        private EndPoint _remote = new IPEndPoint(IPAddress.Any, 0);
        private readonly Dictionary<DatagramAddress, IPEndPoint> _endpoints = new Dictionary<DatagramAddress, IPEndPoint>();

        public SystemUdpSocket(int port = 0, IPAddress bindAddress = null)
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
            try { _socket.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); }   // SIO_UDP_CONNRESET: an ICMP "port unreachable" must not break receiving (Windows)
            catch (Exception) { /* other platforms do not have it */ }
            _socket.Bind(new IPEndPoint(bindAddress ?? IPAddress.Any, port));
            Port = ((IPEndPoint)_socket.LocalEndPoint).Port;
        }

        public int Port { get; }

        /// <summary>The address of 127.0.0.1 and a port, as another transport on this machine addresses this socket.</summary>
        public static DatagramAddress Loopback(int port) => ToAddress(new IPEndPoint(IPAddress.Loopback, port));

        public static DatagramAddress ToAddress(IPEndPoint endPoint)
        {
            byte[] b = endPoint.Address.GetAddressBytes();
            ulong high = 0;
            ulong low = 0;
            for (int i = 0; i < b.Length; i++)
            {
                if (i < b.Length - 8) high = high << 8 | b[i];
                else low = low << 8 | b[i];
            }
            return new DatagramAddress(high, low, (ushort)endPoint.Port);
        }

        public bool TryReceive(byte[] buffer, out int length, out DatagramAddress from)
        {
            length = 0;
            from = default;
            for (int attempts = 0; attempts < 8; attempts++)
            {
                try
                {
                    if (!_socket.Poll(0, SelectMode.SelectRead)) return false;
                    length = _socket.ReceiveFrom(buffer, 0, buffer.Length, SocketFlags.None, ref _remote);
                    from = ToAddress((IPEndPoint)_remote);
                    return true;
                }
                catch (SocketException) { /* oversize or reset datagram: skip it */ }
                catch (ObjectDisposedException) { return false; }
            }
            return false;
        }

        public void Send(DatagramAddress to, byte[] buffer, int length)
        {
            if (!_endpoints.TryGetValue(to, out IPEndPoint endPoint))
            {
                var ip = new byte[4];
                uint v = (uint)to.Low;
                ip[0] = (byte)(v >> 24); ip[1] = (byte)(v >> 16); ip[2] = (byte)(v >> 8); ip[3] = (byte)v;
                endPoint = new IPEndPoint(new IPAddress(ip), to.Port);
                _endpoints.Add(to, endPoint);
            }
            try { _socket.SendTo(buffer, 0, length, SocketFlags.None, endPoint); }
            catch (SocketException) { /* UDP: a failed send is a lost packet */ }
            catch (ObjectDisposedException) { }
        }

        public void Dispose() => _socket.Dispose();
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Curitor.SessionService;

/// <summary>One blocking receive thread around <see cref="RelayRouter"/>. No payload is inspected, copied or retained.</summary>
public sealed class UdpRelay : IDatagramSender, IDisposable
{
    private readonly RelayRouter _router;
    private readonly Socket _socket;
    private readonly Thread _thread;
    private volatile bool _stopped;

    public int Port { get; }

    public UdpRelay(RelayRouter router, string bindAddress, int port)
    {
        _router = router;
        var ip = IPAddress.Parse(bindAddress);
        _socket = new Socket(ip.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(new IPEndPoint(ip, port));
        Port = ((IPEndPoint)_socket.LocalEndPoint).Port;
        if (OperatingSystem.IsWindows())
        {
            // Do not report ICMP "port unreachable" of a vanished peer as a receive error.
            try { _socket.IOControl(-1744830452, new byte[] { 0 }, null); } catch (SocketException) { }
        }
        _thread = new Thread(Loop) { IsBackground = true, Name = "relay" };
    }

    public void Start() => _thread.Start();

    public void Send(byte[] buffer, int length, SocketAddress to)
    {
        try { _socket.SendTo(new ReadOnlySpan<byte>(buffer, 0, length), SocketFlags.None, to); }
        catch (SocketException) { }
    }

    private void Loop()
    {
        var buffer = new byte[65535];
        var from = new SocketAddress(_socket.AddressFamily);
        while (!_stopped)
        {
            int length;
            try
            {
                length = _socket.ReceiveFrom(buffer, SocketFlags.None, from);
            }
            catch (SocketException) when (!_stopped) { continue; }
            catch (Exception) { return; }
            _router.Handle(buffer, length, from, Stopwatch.GetTimestamp(), Stopwatch.Frequency, this);
        }
    }

    public void Dispose()
    {
        _stopped = true;
        _socket.Close();
        if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(1000);
    }
}

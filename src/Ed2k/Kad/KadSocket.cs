using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace Mula.Ed2k.Kad;

/// <summary>Transporte UDP de Kad: envía paquetes en claro y entrega por un canal los que llegan.</summary>
public sealed class KadSocket : IDisposable
{
    private readonly UdpClient udp;
    private readonly CancellationTokenSource life = new();
    private readonly Channel<(IPEndPoint From, KadPacket Packet, uint SenderKey)> inbox = Channel.CreateUnbounded<(IPEndPoint, KadPacket, uint)>();
    private readonly Task receiver;

    public int LocalPort => ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    public int Ignored { get; private set; }
    public long Sent { get; private set; }
    public long Received { get; private set; }
    public long Decrypted { get; private set; }
    /// <summary>ID Kad propio: con él se descifran los paquetes ofuscados que nos mandan (p. ej. HELLO_RES).</summary>
    public UInt128? DecryptId { get; set; }

    public KadSocket(int port = 0, IPAddress? bind = null)
    {
        udp = new UdpClient(new IPEndPoint(bind ?? IPAddress.Any, port));
        if (OperatingSystem.IsWindows())
        {
            // Sin esto, un ICMP «puerto inaccesible» de un nodo muerto rompe ReceiveAsync con WSAECONNRESET.
            const int SIO_UDP_CONNRESET = -1744830452;
            udp.Client.IOControl(SIO_UDP_CONNRESET, [0, 0, 0, 0], null);
        }
        receiver = Task.Run(ReceiveLoopAsync);
    }

    public ChannelReader<(IPEndPoint From, KadPacket Packet, uint SenderKey)> Inbox => inbox.Reader;

    public async Task SendAsync(IPEndPoint to, byte opcode, byte[]? payload = null, CancellationToken token = default)
    {
        try
        {
            await udp.SendAsync(new KadPacket(opcode, payload ?? []).Encode(), to, token);
            Sent++;
        }
        catch (SocketException) { } // red inalcanzable o similar: el que espera la respuesta verá el tiempo agotado
    }

    private async Task ReceiveLoopAsync()
    {
        while (!life.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try { result = await udp.ReceiveAsync(life.Token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }
            var packet = KadPacket.TryDecode(result.Buffer);
            uint senderKey = 0;
            if (packet is null && DecryptId is { } me && KadCrypt.TryDecrypt(result.Buffer, me) is { } plain)
            {
                packet = KadPacket.TryDecode(plain.Packet);
                senderKey = plain.SenderVerifyKey;
                if (packet is not null) Decrypted++;
            }
            if (packet is null) { Ignored++; continue; }
            Received++;
            inbox.Writer.TryWrite((KadWire.V4(result.RemoteEndPoint), packet, senderKey));
        }
        inbox.Writer.TryComplete();
    }

    public void Dispose()
    {
        life.Cancel();
        udp.Dispose();
        try { receiver.Wait(TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
        life.Dispose();
    }
}

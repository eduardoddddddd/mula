using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Mula.Ed2k.Tcp;

public sealed record Ed2kPacket(byte Protocol, byte Opcode, byte[] Payload)
{
    public bool IsEmule => Protocol == Ed2kOp.EmuleProt;
}

/// <summary>
/// Conexión TCP con otro cliente: cabecera <c>protocolo(1) tamaño(4) opcode(1)</c> y, si se pide, ofuscación RC4
/// (EncryptedStreamSocket.cpp): clave = MD5(hash del otro (16) + 34/203 + parte aleatoria (4)), descartando 1024 bytes.
/// </summary>
public sealed class Ed2kConnection : IAsyncDisposable
{
    public const uint MagicSync = 0x835E6FC4;
    private const byte MagicRequester = 34, MagicServer = 203;
    public const int MaxPacket = 2 * 1024 * 1024;

    private readonly TcpClient tcp;
    private readonly NetworkStream stream;
    private Rc4? send, receive;
    private readonly SemaphoreSlim sendGate = new(1, 1); // RC4 y el flujo exigen enviar de uno en uno
    private byte? pushback; // primer byte ya leído al aceptar una conexión sin ofuscar

    public IPEndPoint Remote { get; }
    public bool Obfuscated => send is not null;
    public long BytesIn { get; private set; }
    public long BytesOut { get; private set; }
    /// <summary>Si se pone, cada paquete recibido espera su turno (límite de bajada).</summary>
    public RateLimiter? ReceiveLimiter { get; set; }

    private Ed2kConnection(TcpClient tcp, IPEndPoint remote)
    {
        this.tcp = tcp;
        stream = tcp.GetStream();
        Remote = remote;
    }

    public static async Task<Ed2kConnection> ConnectAsync(IPEndPoint remote, byte[]? obfuscateForUserHash, TimeSpan timeout, CancellationToken token = default)
    {
        var tcp = new TcpClient { NoDelay = true };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        string phase = "conectar por TCP";
        try
        {
            await tcp.ConnectAsync(remote, limit.Token);
            var connection = new Ed2kConnection(tcp, remote);
            phase = "negociar la ofuscación";
            if (obfuscateForUserHash is { Length: 16 }) await connection.NegotiateAsync(obfuscateForUserHash, limit.Token);
            return connection;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            tcp.Dispose();
            throw new TimeoutException($"Sin respuesta al {phase} ({timeout.TotalSeconds:0} s).");
        }
        catch (EndOfStreamException)
        {
            tcp.Dispose();
            throw new IOException($"El otro cerró la conexión al {phase}.");
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Conexión entrante. Si el primer byte no es una cabecera eD2k, el otro pide ofuscación: los 4 bytes siguientes son la parte
    /// aleatoria y la clave sale de NUESTRO hash de usuario (parte servidora de EncryptedStreamSocket).
    /// </summary>
    public static async Task<Ed2kConnection> AcceptAsync(TcpClient tcp, byte[] myUserHash, TimeSpan timeout, CancellationToken token = default)
    {
        var remote = (IPEndPoint)tcp.Client.RemoteEndPoint!;
        var connection = new Ed2kConnection(tcp, new IPEndPoint(remote.Address.MapToIPv4(), remote.Port));
        tcp.NoDelay = true;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try
        {
            var first = await connection.ReadRawAsync(1, limit.Token);
            if (first[0] is Ed2kOp.EdonkeyProt or Ed2kOp.EmuleProt or Ed2kOp.PackedProt)
            {
                connection.pushback = first[0];
                return connection;
            }
            var randomPart = await connection.ReadRawAsync(4, limit.Token);
            connection.receive = new Rc4(Key(myUserHash, MagicRequester, randomPart), discard1024: true);
            connection.send = new Rc4(Key(myUserHash, MagicServer, randomPart), discard1024: true);
            var head = await connection.ReadRawAsync(7, limit.Token); // magia, métodos, preferido, relleno
            if (BinaryPrimitives.ReadUInt32LittleEndian(head) != MagicSync)
                throw new IOException("Ofuscación entrante con una clave que no es la nuestra.");
            if (head[6] > 0) await connection.ReadRawAsync(head[6], limit.Token);
            int padding = RandomNumberGenerator.GetInt32(16);
            var answer = new byte[6 + padding];
            BinaryPrimitives.WriteUInt32LittleEndian(answer, MagicSync);
            answer[4] = 0; // método elegido: ofuscación
            answer[5] = (byte)padding;
            RandomNumberGenerator.Fill(answer.AsSpan(6));
            connection.send.Apply(answer);
            await connection.stream.WriteAsync(answer, limit.Token);
            return connection;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            tcp.Dispose();
            throw new TimeoutException("Conexión entrante sin saludo.");
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private async Task NegotiateAsync(byte[] userHash, CancellationToken token)
    {
        Span<byte> randomPart = stackalloc byte[4];
        RandomNumberGenerator.Fill(randomPart);
        send = new Rc4(Key(userHash, MagicRequester, randomPart), discard1024: true);
        receive = new Rc4(Key(userHash, MagicServer, randomPart), discard1024: true);

        int padding = RandomNumberGenerator.GetInt32(16);
        var hello = new byte[5 + 7 + padding];
        hello[0] = Marker();
        randomPart.CopyTo(hello.AsSpan(1));
        BinaryPrimitives.WriteUInt32LittleEndian(hello.AsSpan(5), MagicSync);
        hello[9] = 0;  // métodos soportados: 0 = ofuscación
        hello[10] = 0; // preferido
        hello[11] = (byte)padding;
        RandomNumberGenerator.Fill(hello.AsSpan(12));
        send.Apply(hello.AsSpan(5)); // los 5 primeros bytes van en claro
        await stream.WriteAsync(hello, token);

        var answer = await ReadRawAsync(6, token);
        if (BinaryPrimitives.ReadUInt32LittleEndian(answer) != MagicSync)
            throw new IOException("La ofuscación no cuadra: el otro cliente no usa el hash de usuario que esperábamos.");
        if (answer[5] > 0) await ReadRawAsync(answer[5], token);
    }

    private static byte[] Key(byte[] userHash, byte magic, ReadOnlySpan<byte> randomPart)
    {
        Span<byte> data = stackalloc byte[21];
        userHash.CopyTo(data);
        data[16] = magic;
        randomPart.CopyTo(data[17..]);
        return MD5.HashData(data);
    }

    private static byte Marker()
    {
        Span<byte> b = stackalloc byte[1];
        do RandomNumberGenerator.Fill(b);
        while (b[0] is Ed2kOp.EdonkeyProt or Ed2kOp.EmuleProt or Ed2kOp.PackedProt);
        return b[0];
    }

    private async Task<byte[]> ReadRawAsync(int count, CancellationToken token)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer, token);
        receive?.Apply(buffer);
        BytesIn += count;
        return buffer;
    }

    public async Task SendAsync(byte protocol, byte opcode, byte[] payload, CancellationToken token = default)
    {
        var data = new byte[6 + payload.Length];
        data[0] = protocol;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(1), (uint)payload.Length + 1);
        data[5] = opcode;
        payload.CopyTo(data, 6);
        await sendGate.WaitAsync(token);
        try
        {
            send?.Apply(data);
            await stream.WriteAsync(data, token);
            BytesOut += data.Length;
        }
        finally { sendGate.Release(); }
    }

    public async Task<Ed2kPacket> ReceiveAsync(CancellationToken token = default)
    {
        byte[] head;
        if (pushback is { } b)
        {
            pushback = null;
            head = [b, .. await ReadRawAsync(5, token)];
        }
        else head = await ReadRawAsync(6, token);
        byte protocol = head[0];
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(1));
        if (protocol is not (Ed2kOp.EdonkeyProt or Ed2kOp.EmuleProt or Ed2kOp.PackedProt))
            throw new InvalidDataException($"Cabecera de protocolo desconocida: 0x{protocol:X2}.");
        if (size is 0 or > MaxPacket) throw new InvalidDataException($"Tamaño de paquete fuera de rango: {size}.");
        var payload = await ReadRawAsync((int)size - 1, token);
        if (ReceiveLimiter is { } limiter) await limiter.TakeAsync(payload.Length + 6, token);
        if (protocol == Ed2kOp.PackedProt)
        {
            // Paquete comprimido: zlib sobre la carga; el resultado es un paquete eMule normal.
            using var z = new ZLibStream(new MemoryStream(payload), CompressionMode.Decompress);
            using var output = new MemoryStream();
            await z.CopyToAsync(output, token);
            return new Ed2kPacket(Ed2kOp.EmuleProt, head[5], output.ToArray());
        }
        return new Ed2kPacket(protocol, head[5], payload);
    }

    public ValueTask DisposeAsync()
    {
        tcp.Dispose();
        return ValueTask.CompletedTask;
    }
}

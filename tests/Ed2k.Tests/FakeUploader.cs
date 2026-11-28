using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Mula.Ed2k;
using Mula.Ed2k.Kad;
using Mula.Ed2k.Tcp;

/// <summary>
/// Un «aMule» mínimo que sube un archivo en memoria. Acepta varias conexiones, con o sin ofuscación (parte servidora).
/// Hace lo que hace aMule: ignora peticiones de bloque repetidas, manda un QUEUERANKING antes de aceptar y trocea en 10 KiB.
/// Opciones para las pruebas: compresión zlib, una parte corrupta (una sola vez), partes que no tiene y lentitud.
/// </summary>
sealed class FakeUploader : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly byte[] data;
    private readonly Ed2kHashSet hashes;
    private readonly CancellationTokenSource life = new();
    private readonly Task loop;
    private int corruptLeft = 1;

    public byte[] UserHash { get; } = Mula.Ed2k.Tcp.UserHash.New();
    public bool RequireObfuscation { get; init; }
    public bool Compress { get; init; }
    public int? CorruptPart { get; init; }
    public bool[]? Available { get; init; }
    public TimeSpan DelayPerPacket { get; init; }
    public bool SawObfuscation { get; private set; }
    public Ed2kHello? LastHello { get; private set; }
    public int SetReqFileIdCount;
    public long BytesSent;
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public Ed2kFileLink Link => new("prueba.bin", data.Length, hashes.FileHash);
    public Ed2kSource Source(bool obfuscate = false) =>
        new(new IPEndPoint(IPAddress.Loopback, Port), obfuscate ? UserHash : null, (byte)(obfuscate ? 0x07 : 0));

    public FakeUploader(byte[] data)
    {
        this.data = data;
        hashes = Ed2kHash.Compute(data);
        listener.Start();
        loop = Task.Run(AcceptAsync);
    }

    private async Task AcceptAsync()
    {
        var clients = new List<Task>();
        try
        {
            while (true)
            {
                var c = await listener.AcceptTcpClientAsync(life.Token);
                clients.Add(Task.Run(async () => { using (c) { try { await ServeAsync(c); } catch (Exception) { } } }));
            }
        }
        catch (Exception) { }
        await Task.WhenAll(clients);
    }

    private async Task ServeAsync(TcpClient client)
    {
        var s = client.GetStream();
        Rc4? send = null, recv = null;
        var sentBlocks = new HashSet<long>();

        var first = new byte[1];
        await s.ReadExactlyAsync(first, life.Token);
        byte[]? pending = null;
        if (first[0] is not (Ed2kOp.EdonkeyProt or Ed2kOp.EmuleProt))
        {
            SawObfuscation = true;
            var rkp = new byte[4];
            await s.ReadExactlyAsync(rkp, life.Token);
            recv = new Rc4(Key(34, rkp), true);
            send = new Rc4(Key(203, rkp), true);
            var head = await Read(7);
            if (BinaryPrimitives.ReadUInt32LittleEndian(head) != Ed2kConnection.MagicSync) throw new IOException("magia mal");
            if (head[6] > 0) await Read(head[6]);
            var answer = new byte[6];
            BinaryPrimitives.WriteUInt32LittleEndian(answer, Ed2kConnection.MagicSync);
            send.Apply(answer);
            await s.WriteAsync(answer, life.Token);
        }
        else if (RequireObfuscation) return;
        else pending = first;

        byte[] fileHash = hashes.FileHash;
        while (true)
        {
            byte[] h = pending is not null ? [pending[0], .. await Read(5)] : await Read(6);
            pending = null;
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(1));
            byte op = h[5];
            var payload = await Read(size - 1);
            switch (op)
            {
                case Ed2kOp.Hello:
                    LastHello = Ed2kHello.Parse(payload, isHello: true);
                    await Send(Ed2kOp.EdonkeyProt, Ed2kOp.HelloAnswer, Ed2kHello.Mine(UserHash, "falso").Encode(isHello: false));
                    break;
                case Ed2kOp.RequestFileName:
                    var name = System.Text.Encoding.UTF8.GetBytes("prueba.bin");
                    await Send(Ed2kOp.EdonkeyProt, Ed2kOp.ReqFileNameAnswer, [.. fileHash, (byte)name.Length, 0, .. name]);
                    break;
                case Ed2kOp.SetReqFileId:
                    Interlocked.Increment(ref SetReqFileIdCount);
                    if (Available is null) await Send(Ed2kOp.EdonkeyProt, Ed2kOp.FileStatus, [.. fileHash, 0, 0]);
                    else
                    {
                        var bits = new byte[(Available.Length + 7) / 8];
                        for (int i = 0; i < Available.Length; i++) if (Available[i]) bits[i / 8] |= (byte)(1 << (i % 8));
                        await Send(Ed2kOp.EdonkeyProt, Ed2kOp.FileStatus, [.. fileHash, (byte)Available.Length, 0, .. bits]);
                    }
                    break;
                case Ed2kOp.HashSetRequest:
                    await Send(Ed2kOp.EdonkeyProt, Ed2kOp.HashSetAnswer, KadWire.Build(w =>
                    {
                        w.Write(fileHash);
                        w.Write((ushort)hashes.PartHashes.Count);
                        foreach (var p in hashes.PartHashes) w.Write(p);
                    }));
                    break;
                case Ed2kOp.StartUploadReq:
                    await Send(Ed2kOp.EmuleProt, Ed2kOp.QueueRanking, [3, 0, .. new byte[10]]);
                    await Send(Ed2kOp.EdonkeyProt, Ed2kOp.AcceptUploadReq, []);
                    break;
                case Ed2kOp.RequestParts:
                    for (int i = 0; i < 3; i++)
                    {
                        uint start = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(16 + 4 * i));
                        uint end = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(28 + 4 * i));
                        if (end <= start || !sentBlocks.Add(start)) continue; // aMule ignora los repetidos
                        await SendBlock(start, end);
                    }
                    break;
                case Ed2kOp.CancelTransfer:
                    return;
            }
        }

        async Task SendBlock(uint start, uint end)
        {
            var block = data.AsSpan((int)start, (int)(end - start)).ToArray();
            int part = (int)(start / Ed2kHash.PartSize);
            if (CorruptPart == part && Interlocked.CompareExchange(ref corruptLeft, 0, 1) == 1) block[0] ^= 0xFF;
            Interlocked.Add(ref BytesSent, block.Length);
            if (Compress)
            {
                var packed = new MemoryStream();
                using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true)) z.Write(block);
                var all = packed.ToArray();
                for (int at = 0; at < all.Length; at += 10240)
                {
                    int n = Math.Min(10240, all.Length - at);
                    await Send(Ed2kOp.EmuleProt, Ed2kOp.CompressedPart, KadWire.Build(w =>
                    {
                        w.Write(fileHash); w.Write(start); w.Write((uint)all.Length); w.Write(all, at, n);
                    }));
                }
                return;
            }
            for (uint at = start; at < end; at += 10240)
            {
                uint stop = Math.Min(at + 10240, end);
                await Send(Ed2kOp.EdonkeyProt, Ed2kOp.SendingPart, KadWire.Build(w =>
                {
                    w.Write(fileHash); w.Write(at); w.Write(stop); w.Write(block, (int)(at - start), (int)(stop - at));
                }));
            }
        }

        async Task<byte[]> Read(int n)
        {
            var b = new byte[n];
            await s.ReadExactlyAsync(b, life.Token);
            recv?.Apply(b);
            return b;
        }

        async Task Send(byte prot, byte op, byte[] body)
        {
            if (DelayPerPacket > TimeSpan.Zero) await Task.Delay(DelayPerPacket, life.Token);
            var b = new byte[6 + body.Length];
            b[0] = prot;
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(1), (uint)body.Length + 1);
            b[5] = op;
            body.CopyTo(b, 6);
            send?.Apply(b);
            await s.WriteAsync(b, life.Token);
        }
    }

    private byte[] Key(byte magic, byte[] rkp) => MD5.HashData([.. UserHash, magic, .. rkp]);

    public async ValueTask DisposeAsync()
    {
        life.Cancel();
        listener.Stop();
        try { await loop.WaitAsync(TimeSpan.FromSeconds(3)); } catch (Exception) { }
    }
}

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;

namespace Mula.Ed2k.Tcp;

/// <summary>Una fuente: dónde está, su hash de usuario (para ofuscar) y sus opciones de cifrado (bit 0 soporta, 1 pide, 2 exige).</summary>
public sealed record Ed2kSource(IPEndPoint EndPoint, byte[]? UserHash = null, byte CryptOptions = 0)
{
    public bool CanObfuscate => UserHash is { Length: 16 } && (CryptOptions & 0x01) != 0;
    public bool RequiresObfuscation => (CryptOptions & 0x04) != 0;
}

public sealed record Ed2kPartResult(int Index, long Bytes, bool Verified);

public sealed record Ed2kDownloadReport(
    string Peer, bool Obfuscated, string? RemoteName, int PartsAvailable, uint? QueueRank,
    IReadOnlyList<Ed2kPartResult> Parts, bool FileVerified, long Bytes, TimeSpan Elapsed, string? Stopped)
{
    public double Speed => Elapsed.TotalSeconds > 0 ? Bytes / Elapsed.TotalSeconds : 0;
}

/// <summary>
/// Descarga de una sola fuente (fase 4): HELLO → REQUESTFILENAME + SETREQFILEID → FILESTATUS → HASHSETREQUEST →
/// STARTUPLOADREQ → ACCEPTUPLOADREQ → REQUESTPARTS (3 bloques de 180 KiB en vuelo) → SENDINGPART, verificando cada parte con MD4.
/// </summary>
public sealed class Ed2kDownloader(byte[] userHash, string nick = "mula")
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan ReplyTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public Action<string>? Log { get; init; }

    private sealed class Block(long start, long end)
    {
        public long Start = start, End = end, Received;
        public bool Done => Received >= End - Start;
    }

    /// <param name="maxParts">Cuántas partes bajar como mucho (null = todas). Útil para probar sin bajar el archivo entero.</param>
    /// <param name="queueWait">Cuánto esperar en la cola de subida del otro antes de rendirse.</param>
    public async Task<Ed2kDownloadReport> DownloadAsync(Ed2kSource source, Ed2kFileLink link, string outputPath, int? maxParts, TimeSpan queueWait, CancellationToken token = default)
    {
        var watch = Stopwatch.StartNew();
        bool large = link.Size > uint.MaxValue;
        int partCount = (int)(link.Size / Ed2kHash.PartSize + 1);
        uint? rank = null;
        if (source.RequiresObfuscation && !source.CanObfuscate)
            throw new InvalidOperationException("La fuente exige ofuscación y no tenemos su hash de usuario.");

        await using var conn = await Ed2kConnection.ConnectAsync(source.EndPoint, source.CanObfuscate ? source.UserHash : null, ConnectTimeout, token);
        Log?.Invoke($"Conectado a {source.EndPoint}{(conn.Obfuscated ? " (ofuscado)" : "")}");

        // 1. Saludo.
        await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.Hello, Ed2kHello.Mine(userHash, nick).Encode(isHello: true), token);
        var helloPacket = await WaitForAsync(conn, p => !p.IsEmule && p.Opcode == Ed2kOp.HelloAnswer, ReplyTimeout, token);
        var peer = Ed2kHello.Parse(helloPacket.Payload, isHello: false);
        string peerText = $"{peer.Software}{(peer.Mod is { } m ? $" [{m}]" : "")} «{peer.Nick}»";
        Log?.Invoke($"Saludo: {peerText}");

        // 2. Archivo: nombre y estado de partes.
        await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.RequestFileName, link.Hash, token);
        await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.SetReqFileId, link.Hash, token);
        string? remoteName = null;
        bool[]? available = null;
        while (remoteName is null || available is null)
        {
            var p = await WaitForAsync(conn, p => !p.IsEmule && p.Opcode is Ed2kOp.ReqFileNameAnswer or Ed2kOp.FileStatus or Ed2kOp.FileReqAnsNoFile, ReplyTimeout, token);
            if (p.Opcode == Ed2kOp.FileReqAnsNoFile) return Stop("la fuente no tiene el archivo");
            if (!p.Payload.AsSpan(0, 16).SequenceEqual(link.Hash)) continue;
            if (p.Opcode == Ed2kOp.ReqFileNameAnswer) remoteName = Kad.KadWire.Parse(p.Payload, r => { r.ReadBytes(16); return System.Text.Encoding.UTF8.GetString(r.ReadBytes(r.ReadUInt16())); });
            else available = ParseStatus(p.Payload, partCount);
        }
        int have = available.Count(x => x);
        Log?.Invoke($"Archivo remoto: «{remoteName}» · {have}/{partCount} partes disponibles");

        // 3. Hashset (solo si hay más de una parte).
        IReadOnlyList<byte[]> partHashes = [link.Hash];
        if (link.Size >= Ed2kHash.PartSize)
        {
            await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.HashSetRequest, link.Hash, token);
            var hs = await WaitForAsync(conn, p => !p.IsEmule && p.Opcode == Ed2kOp.HashSetAnswer, ReplyTimeout, token);
            partHashes = Kad.KadWire.Parse(hs.Payload, r =>
            {
                r.ReadBytes(16);
                int n = r.ReadUInt16();
                return Enumerable.Range(0, n).Select(_ => r.ReadBytes(16)).ToList();
            });
            if (partHashes.Count != partCount || !Ed2kHash.FromParts(partHashes).AsSpan().SequenceEqual(link.Hash))
                return Stop("el hashset recibido no corresponde al hash del archivo");
            Log?.Invoke($"Hashset correcto: {partHashes.Count} hashes de parte");
        }

        // 4. Cola de subida.
        await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.StartUploadReq, link.Hash, token);
        var queueDeadline = Stopwatch.StartNew();
        while (true)
        {
            var left = queueWait - queueDeadline.Elapsed;
            if (left <= TimeSpan.Zero) return Stop($"seguimos en la cola (puesto {rank?.ToString() ?? "?"})");
            // Un solo plazo hasta el final de la espera: cortar una lectura a medias desincronizaría el flujo (y el RC4).
            var p = await WaitForAsync(conn, p => (!p.IsEmule && p.Opcode is Ed2kOp.AcceptUploadReq or Ed2kOp.QueueRank) || (p.IsEmule && p.Opcode == Ed2kOp.QueueRanking),
                left, token, allowTimeout: true);
            if (p is null) continue;
            if (p.Opcode == Ed2kOp.AcceptUploadReq && !p.IsEmule) break;
            rank = p.IsEmule ? BinaryPrimitives.ReadUInt16LittleEndian(p.Payload) : BinaryPrimitives.ReadUInt32LittleEndian(p.Payload);
            Log?.Invoke($"En la cola de subida, puesto {rank}");
        }
        Log?.Invoke("Subida aceptada: pidiendo bloques");

        // 5. Bloques.
        var wanted = Enumerable.Range(0, partCount).Where(i => available[i] && PartLength(i, link.Size) > 0).Take(maxParts ?? int.MaxValue).ToList();
        var pending = new Queue<Block>(wanted.SelectMany(i => BlocksOf(i, link.Size)));
        var inFlight = new List<Block>();
        var partDone = new Dictionary<int, long>();
        var results = new List<Ed2kPartResult>();
        long bytes = 0;
        await using var file = new FileStream(outputPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1 << 16, useAsync: true);
        if (file.Length != link.Size) file.SetLength(link.Size);
        string? stopped = null;

        while (pending.Count > 0 || inFlight.Count > 0)
        {
            if (inFlight.Count == 0)
            {
                while (inFlight.Count < 3 && pending.Count > 0) inFlight.Add(pending.Dequeue());
                await RequestAsync(conn, link.Hash, inFlight, large, token);
            }
            var p = await WaitForAsync(conn, p => p.IsEmule ? p.Opcode is Ed2kOp.SendingPartI64 or Ed2kOp.CompressedPart or Ed2kOp.CompressedPartI64
                                                            : p.Opcode is Ed2kOp.SendingPart or Ed2kOp.OutOfPartReqs or Ed2kOp.CancelTransfer, ReplyTimeout, token);
            if (!p.IsEmule && p.Opcode is Ed2kOp.OutOfPartReqs or Ed2kOp.CancelTransfer) { stopped = "la fuente cortó la subida"; break; }
            if (p.Opcode is Ed2kOp.CompressedPart or Ed2kOp.CompressedPartI64) { stopped = "la fuente mandó datos comprimidos (no anunciados)"; break; }

            var (start, end, data) = ParseData(p);
            if (!p.Payload.AsSpan(0, 16).SequenceEqual(link.Hash)) continue;
            var block = inFlight.FirstOrDefault(b => start >= b.Start && end <= b.End);
            if (block is null || end <= start) continue;
            file.Position = start;
            await file.WriteAsync(data, token);
            block.Received += end - start;
            bytes += end - start;

            if (!block.Done) continue;
            inFlight.Remove(block);
            int part = (int)(block.Start / Ed2kHash.PartSize);
            partDone[part] = partDone.GetValueOrDefault(part) + (block.End - block.Start);
            if (partDone[part] == PartLength(part, link.Size))
            {
                await file.FlushAsync(token);
                bool ok = await VerifyPartAsync(file, part, link.Size, partHashes[part], token);
                results.Add(new Ed2kPartResult(part, partDone[part], ok));
                Log?.Invoke($"Parte {part + 1}/{partCount}: {(ok ? "MD4 correcto" : "MD4 INCORRECTO")} · {bytes / 1048576.0:0.0} MB en {watch.Elapsed.TotalSeconds:0} s");
                if (!ok) { stopped = $"la parte {part + 1} no cuadra con su hash"; break; }
            }
        }

        // Liberar el hueco de subida del otro.
        try { await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.CancelTransfer, [], CancellationToken.None); } catch (IOException) { }

        bool fileVerified = false;
        if (stopped is null && results.Count == partCount - (PartLength(partCount - 1, link.Size) == 0 ? 1 : 0))
        {
            await file.FlushAsync(token);
            file.Position = 0;
            fileVerified = (await Ed2kHash.ComputeAsync(file, token: token)).FileHash.AsSpan().SequenceEqual(link.Hash);
        }
        return new Ed2kDownloadReport(peerText, conn.Obfuscated, remoteName, have, rank, results, fileVerified, bytes, watch.Elapsed, stopped);

        Ed2kDownloadReport Stop(string why) =>
            new(peerText, conn.Obfuscated, remoteName, available?.Count(x => x) ?? 0, rank, [], false, 0, watch.Elapsed, why);
    }

    private static long PartLength(int part, long size) => Math.Min(Ed2kHash.PartSize, size - part * Ed2kHash.PartSize);

    private static IEnumerable<Block> BlocksOf(int part, long size)
    {
        long start = part * Ed2kHash.PartSize, end = start + PartLength(part, size);
        for (long s = start; s < end; s += Ed2kOp.BlockSize) yield return new Block(s, Math.Min(s + Ed2kOp.BlockSize, end));
    }

    /// <summary>OP_FILESTATUS: hash, número de partes (0 = archivo completo) y un bit por parte.</summary>
    public static bool[] ParseStatus(byte[] payload, int partCount)
    {
        int count = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(16));
        if (count == 0) return Enumerable.Repeat(true, partCount).ToArray();
        if (count != partCount) throw new InvalidDataException($"FILESTATUS con {count} partes; esperaba {partCount}.");
        var bits = payload[18..];
        return Enumerable.Range(0, count).Select(i => (bits[i / 8] & (1 << (i % 8))) != 0).ToArray();
    }

    private static async Task RequestAsync(Ed2kConnection conn, byte[] hash, List<Block> blocks, bool large, CancellationToken token)
    {
        // Siempre tres pares inicio/fin (fin exclusivo); los huecos van a cero.
        var payload = Kad.KadWire.Build(w =>
        {
            w.Write(hash);
            for (int i = 0; i < 3; i++) { long v = i < blocks.Count ? blocks[i].Start : 0; if (large) w.Write((ulong)v); else w.Write((uint)v); }
            for (int i = 0; i < 3; i++) { long v = i < blocks.Count ? blocks[i].End : 0; if (large) w.Write((ulong)v); else w.Write((uint)v); }
        });
        if (large) await conn.SendAsync(Ed2kOp.EmuleProt, Ed2kOp.RequestPartsI64, payload, token);
        else await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.RequestParts, payload, token);
    }

    private static (long Start, long End, ReadOnlyMemory<byte> Data) ParseData(Ed2kPacket p)
    {
        bool wide = p.IsEmule && p.Opcode == Ed2kOp.SendingPartI64;
        long start = wide ? (long)BinaryPrimitives.ReadUInt64LittleEndian(p.Payload.AsSpan(16)) : BinaryPrimitives.ReadUInt32LittleEndian(p.Payload.AsSpan(16));
        long end = wide ? (long)BinaryPrimitives.ReadUInt64LittleEndian(p.Payload.AsSpan(24)) : BinaryPrimitives.ReadUInt32LittleEndian(p.Payload.AsSpan(20));
        int offset = wide ? 32 : 24;
        if (p.Payload.Length - offset != end - start) throw new InvalidDataException("SENDINGPART con un tamaño que no cuadra.");
        return (start, end, p.Payload.AsMemory(offset));
    }

    private static async Task<bool> VerifyPartAsync(FileStream file, int part, long size, byte[] expected, CancellationToken token)
    {
        var buffer = new byte[PartLength(part, size)];
        file.Position = part * Ed2kHash.PartSize;
        await file.ReadExactlyAsync(buffer, token);
        return Md4.Hash(buffer).AsSpan().SequenceEqual(expected);
    }

    /// <summary>Lee paquetes hasta que llega uno que cumple la condición; los demás (EMULEINFO, comentarios…) se ignoran.</summary>
    private static async Task<Ed2kPacket> WaitForAsync(Ed2kConnection conn, Func<Ed2kPacket, bool> match, TimeSpan timeout, CancellationToken token) =>
        (await WaitForAsync(conn, match, timeout, token, allowTimeout: false))!;

    private static async Task<Ed2kPacket?> WaitForAsync(Ed2kConnection conn, Func<Ed2kPacket, bool> match, TimeSpan timeout, CancellationToken token, bool allowTimeout)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var p = await conn.ReceiveAsync(limit.Token);
                if (match(p)) return p;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (allowTimeout) return null;
            throw new TimeoutException("La fuente dejó de contestar.");
        }
    }
}

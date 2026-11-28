using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using Mula.Ed2k.Download;

namespace Mula.Ed2k.Tcp;

/// <summary>Una fuente: dónde está, su hash de usuario (para ofuscar) y sus opciones de cifrado (bit 0 soporta, 1 pide, 2 exige).</summary>
public sealed record Ed2kSource(IPEndPoint EndPoint, byte[]? UserHash = null, byte CryptOptions = 0)
{
    public bool CanObfuscate => UserHash is { Length: 16 } && (CryptOptions & 0x01) != 0;
    public bool RequiresObfuscation => (CryptOptions & 0x04) != 0;
    public string Key => EndPoint.ToString();
}

public enum SourceOutcome { FileComplete, NothingNeeded, Queued, NoFile, Failed, Corrupt }

public sealed record SourceResult(SourceOutcome Outcome, string Detail, string? Peer = null, uint? QueueRank = null, long Bytes = 0, int PartsVerified = 0, int PartsCorrupt = 0, bool Obfuscated = false);

/// <summary>
/// Sesión con una fuente (fase 4 y 5): HELLO → REQUESTFILENAME + SETREQFILEID → FILESTATUS → HASHSETREQUEST (si falta) →
/// STARTUPLOADREQ → cola o ACCEPTUPLOADREQ → bloques. Los bloques salen del <see cref="PartFile"/> compartido con las demás
/// fuentes; siempre hay hasta tres pedidos (REQUESTPARTS se repite con los tres pendientes: aMule ignora los duplicados).
/// Entiende bloques normales y comprimidos con zlib.
/// </summary>
public sealed class Ed2kSourceSession(byte[] userHash, PartFile file, Ed2kSource source, string nick = "mula")
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan ReplyTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public Action<string>? Log { get; init; }
    /// <summary>Se llama con cada trozo de datos recibido (para medir velocidad).</summary>
    public Action<int>? OnData { get; init; }
    public Action<PartCompletion>? OnPart { get; init; }
    /// <summary>Saludo del otro (su hash de usuario, para créditos y para reconocerle si nos llama).</summary>
    public Action<Ed2kHello>? OnHello { get; init; }
    /// <summary>Partes que tiene (FILESTATUS), para poder seguir si nos da hueco por otra conexión.</summary>
    public Action<bool[]>? OnStatus { get; init; }
    /// <summary>Nuestro puerto TCP: con él, quien nos tenga en cola puede llamarnos para darnos hueco.</summary>
    public ushort MyTcpPort { get; init; }
    public RateLimiter? Limiter { get; init; }
    /// <summary>Pedirle sus fuentes (OP_REQUESTSOURCES) si lo soporta. La respuesta llega por <see cref="OnSources"/>.</summary>
    public bool AskForSources { get; init; }
    public Action<IReadOnlyList<Ed2kSource>>? OnSources { get; init; }
    /// <summary>Para el inspector: si la conexión va ofuscada, si llegan bloques comprimidos y qué bloque se está pidiendo.</summary>
    public Action<bool>? OnTransport { get; init; }
    public Action? OnCompressed { get; init; }
    public Action<long?>? OnBlock { get; init; }
    /// <summary>Nombre con el que la fuente comparte el archivo (OP_REQFILENAMEANSWER), para detectar falsos.</summary>
    public Action<string>? OnName { get; init; }

    private sealed class Pending(BlockRange range)
    {
        public readonly BlockRange Range = range;
        public long Received;
        public MemoryStream? Packed;
        public uint PackedSize;
    }

    public async Task<SourceResult> RunAsync(TimeSpan queueWait, CancellationToken token = default)
    {
        var link = file.Link;
        if (source.RequiresObfuscation && !source.CanObfuscate) return new(SourceOutcome.Failed, "exige ofuscación y no tenemos su hash de usuario");

        await using var conn = await Ed2kConnection.ConnectAsync(source.EndPoint, source.CanObfuscate ? source.UserHash : null, ConnectTimeout, token);
        conn.ReceiveLimiter = Limiter;
        OnTransport?.Invoke(conn.Obfuscated);

        await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.Hello, Ed2kHello.Mine(userHash, nick, MyTcpPort).Encode(isHello: true), token);
        var peer = Ed2kHello.Parse((await WaitForAsync(conn, p => !p.IsEmule && p.Opcode == Ed2kOp.HelloAnswer, ReplyTimeout, token))!.Payload, isHello: false);
        OnHello?.Invoke(peer);
        string who = Who(peer);
        Log?.Invoke($"{source.Key}: {who}{(conn.Obfuscated ? ", ofuscado" : "")}");
        SourceResult Result(SourceOutcome o, string detail, uint? rank = null, long bytes = 0, int ok = 0, int bad = 0) => new(o, detail, who, rank, bytes, ok, bad, conn.Obfuscated);

        // Nombre y estado de partes. Con una sola parte de datos aMule no manda SETREQFILEID (DownloadClient.cpp): si
        // contesta con el nombre, comparte el archivo y lo tiene entero.
        bool onePart = DataParts(link.Size) <= 1;
        await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.RequestFileName, link.Hash, token);
        if (!onePart) await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.SetReqFileId, link.Hash, token);
        bool gotName = false;
        bool[]? available = null;
        while (!gotName || available is null)
        {
            var p = (await WaitForAsync(conn, p => !p.IsEmule && p.Opcode is Ed2kOp.ReqFileNameAnswer or Ed2kOp.FileStatus or Ed2kOp.FileReqAnsNoFile, ReplyTimeout, token))!;
            if (p.Opcode == Ed2kOp.FileReqAnsNoFile) return Result(SourceOutcome.NoFile, "no tiene el archivo");
            if (!p.Payload.AsSpan(0, 16).SequenceEqual(link.Hash)) continue;
            if (p.Opcode == Ed2kOp.ReqFileNameAnswer)
            {
                gotName = true;
                if (OnName is { } onName && p.Payload.Length >= 18)
                {
                    int length = BinaryPrimitives.ReadUInt16LittleEndian(p.Payload.AsSpan(16));
                    if (18 + length <= p.Payload.Length) onName(System.Text.Encoding.UTF8.GetString(p.Payload, 18, length));
                }
                if (onePart) available = Enumerable.Repeat(true, file.PartCount).ToArray();
            }
            else available = ParseStatus(p.Payload, file.PartCount);
        }
        OnStatus?.Invoke(available);
        // Intercambio de fuentes: después de SETREQFILEID, como aMule (si no, no sabe de qué archivo le hablamos).
        if (AskForSources && peer.SourceExchangeVersion >= 1)
            await conn.SendAsync(Ed2kOp.EmuleProt, Ed2kOp.RequestSources, link.Hash, token);
        if (!Enumerable.Range(0, file.PartCount).Any(i => available[i] && !file.IsPartDone(i)))
            return Result(SourceOutcome.NothingNeeded, $"tiene {available.Count(x => x)}/{file.PartCount} partes y ninguna nos falta");

        if (file.NeedsHashSet)
        {
            await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.HashSetRequest, link.Hash, token);
            var hs = (await WaitForAsync(conn, p => !p.IsEmule && p.Opcode == Ed2kOp.HashSetAnswer, ReplyTimeout, token))!;
            var hashes = Kad.KadWire.Parse(hs.Payload, r =>
            {
                r.ReadBytes(16);
                int n = r.ReadUInt16();
                return Enumerable.Range(0, n).Select(_ => r.ReadBytes(16)).ToList();
            });
            if (!file.TrySetHashSet(hashes)) return Result(SourceOutcome.Failed, "su hashset no corresponde al hash del archivo");
        }

        // Cola de subida.
        await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.StartUploadReq, link.Hash, token);
        uint? rank = null;
        var waiting = Stopwatch.StartNew();
        while (true)
        {
            var left = queueWait - waiting.Elapsed;
            if (left <= TimeSpan.Zero) return Result(SourceOutcome.Queued, $"en su cola, puesto {rank?.ToString() ?? "?"}", rank);
            // Un único plazo: cortar una lectura a medias desincronizaría el flujo (y el RC4).
            var p = await WaitForAsync(conn, p => (!p.IsEmule && p.Opcode is Ed2kOp.AcceptUploadReq or Ed2kOp.QueueRank) || (p.IsEmule && p.Opcode == Ed2kOp.QueueRanking),
                left, token, allowTimeout: true);
            if (p is null) continue;
            if (!p.IsEmule && p.Opcode == Ed2kOp.AcceptUploadReq) break;
            rank = p.IsEmule ? BinaryPrimitives.ReadUInt16LittleEndian(p.Payload) : BinaryPrimitives.ReadUInt32LittleEndian(p.Payload);
            Log?.Invoke($"{source.Key}: en cola, puesto {rank}");
        }
        Log?.Invoke($"{source.Key}: subida aceptada");
        return await TransferAsync(conn, available, who, rank, peer.SupportsLargeFiles, token);
    }

    /// <summary>
    /// Alguien que nos tenía en cola nos llama (conexión entrante, ya con HELLO) y nos da hueco: se piden bloques directamente
    /// con las partes que nos dijo tener la última vez.
    /// </summary>
    public async Task<SourceResult> RunGrantedAsync(Ed2kConnection conn, Ed2kHello peer, bool[] available, CancellationToken token = default)
    {
        conn.ReceiveLimiter = Limiter;
        OnTransport?.Invoke(conn.Obfuscated);
        OnHello?.Invoke(peer);
        string who = Who(peer);
        if (file.NeedsHashSet) return new(SourceOutcome.Failed, "nos dio hueco, pero aún no tenemos el hashset", who);
        Log?.Invoke($"{source.Key}: {who} nos llama y nos da hueco{(conn.Obfuscated ? " (ofuscado)" : "")}");
        return await TransferAsync(conn, available, who, null, peer.SupportsLargeFiles, token);
    }

    /// <summary>Partes con datos (GetPartCount de aMule): un archivo de exactamente PARTSIZE tiene una, no dos.</summary>
    public static int DataParts(long size) => (int)((size + Ed2kHash.PartSize - 1) / Ed2kHash.PartSize);

    /// <summary>
    /// A quien no anuncia archivos grandes no se le piden offsets de más de 4 GiB (aMule le mandaría CANCELTRANSFER):
    /// esas partes se dan por no disponibles en esta fuente.
    /// </summary>
    public static bool[] Within32Bits(bool[] available, long size)
    {
        var result = (bool[])available.Clone();
        for (int i = 0; i < result.Length; i++)
            if (Math.Min(size, (i + 1) * Ed2kHash.PartSize) > uint.MaxValue) result[i] = false;
        return result;
    }

    private static string Who(Ed2kHello peer) => $"{peer.Software}{(peer.Mod is { } m ? $" [{m}]" : "")}";

    private async Task<SourceResult> TransferAsync(Ed2kConnection conn, bool[] available, string who, uint? rank, bool peerLargeFiles, CancellationToken token)
    {
        var link = file.Link;
        if (!peerLargeFiles && link.Size > uint.MaxValue) available = Within32Bits(available, link.Size);
        SourceResult Result(SourceOutcome o, string detail, uint? r = null, long bytes = 0, int ok = 0, int bad = 0) => new(o, detail, who, r, bytes, ok, bad, conn.Obfuscated);

        // Bloques.
        var inFlight = new List<Pending>();
        long bytes = 0;
        int ok = 0, bad = 0;
        bool cut = false;
        try
        {
            while (true)
            {
                bool added = false;
                while (inFlight.Count < 3 && file.Reserve(available) is { } next) { inFlight.Add(new Pending(next)); added = true; }
                // Modo final: sin nada libre y sin nada en vuelo, ayudar con un bloque que baja otra fuente.
                if (inFlight.Count == 0 && file.ReserveDuplicate(available, []) is { } dup) { inFlight.Add(new Pending(dup)); added = true; }
                if (inFlight.Count == 0)
                    return Result(file.IsComplete ? SourceOutcome.FileComplete : SourceOutcome.NothingNeeded, "no quedan bloques que pedirle", rank, bytes, ok, bad);
                if (added) await RequestAsync(conn, link.Hash, inFlight, token);
                OnBlock?.Invoke(inFlight[0].Range.Start);

                var p = (await WaitForAsync(conn, p => p.IsEmule ? p.Opcode is Ed2kOp.SendingPartI64 or Ed2kOp.CompressedPart or Ed2kOp.CompressedPartI64
                                                                 : p.Opcode is Ed2kOp.SendingPart or Ed2kOp.OutOfPartReqs or Ed2kOp.CancelTransfer, ReplyTimeout, token))!;
                if (!p.IsEmule && p.Opcode is Ed2kOp.OutOfPartReqs or Ed2kOp.CancelTransfer)
                {
                    // OUTOFPARTREQS: se acabó nuestro hueco y volvemos a su cola; no hay que despedirse o perderíamos el puesto.
                    cut = true;
                    return Result(SourceOutcome.Queued, "cortó la subida", rank, bytes, ok, bad);
                }
                if (!p.Payload.AsSpan(0, 16).SequenceEqual(link.Hash)) continue;

                Pending? done = p.Opcode is Ed2kOp.CompressedPart or Ed2kOp.CompressedPartI64 && p.IsEmule
                    ? await OnCompressedAsync(p, inFlight, token)
                    : await OnPlainAsync(p, inFlight, token);
                if (done is null) continue;

                bytes += done.Range.Length;
                inFlight.Remove(done);
                if (await file.CompleteBlockAsync(done.Range, token) is { } part)
                {
                    if (part.Verified) ok++; else bad++;
                    OnPart?.Invoke(part);
                    // aMule no vuelve a mandar en la misma sesión un bloque que ya mandó: hay que colgar y volver a conectar.
                    if (!part.Verified) return Result(SourceOutcome.Corrupt, $"la parte {part.Part + 1} llegó corrupta", rank, bytes, ok, bad);
                }
            }
        }
        finally
        {
            OnBlock?.Invoke(null);
            foreach (var b in inFlight) file.Release(b.Range);
            if (!cut) try { await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.CancelTransfer, [], CancellationToken.None); } catch (IOException) { } catch (ObjectDisposedException) { }
        }
    }

    private async Task<Pending?> OnPlainAsync(Ed2kPacket p, List<Pending> inFlight, CancellationToken token)
    {
        bool wide = p.IsEmule && p.Opcode == Ed2kOp.SendingPartI64;
        long start = wide ? (long)BinaryPrimitives.ReadUInt64LittleEndian(p.Payload.AsSpan(16)) : BinaryPrimitives.ReadUInt32LittleEndian(p.Payload.AsSpan(16));
        long end = wide ? (long)BinaryPrimitives.ReadUInt64LittleEndian(p.Payload.AsSpan(24)) : BinaryPrimitives.ReadUInt32LittleEndian(p.Payload.AsSpan(20));
        int offset = wide ? 32 : 24;
        if (end <= start || p.Payload.Length - offset != end - start) throw new InvalidDataException("SENDINGPART con un tamaño que no cuadra.");
        var block = inFlight.FirstOrDefault(b => start >= b.Range.Start && end <= b.Range.End);
        if (block is null) return null;
        await file.WriteAsync(start, p.Payload.AsMemory(offset), token);
        OnData?.Invoke((int)(end - start));
        block.Received += end - start;
        return block.Received >= block.Range.Length ? block : null;
    }

    /// <summary>OP_COMPRESSEDPART: inicio del bloque, tamaño comprimido total y un trozo del flujo zlib del bloque entero.</summary>
    private async Task<Pending?> OnCompressedAsync(Ed2kPacket p, List<Pending> inFlight, CancellationToken token)
    {
        bool wide = p.Opcode == Ed2kOp.CompressedPartI64;
        long start = wide ? (long)BinaryPrimitives.ReadUInt64LittleEndian(p.Payload.AsSpan(16)) : BinaryPrimitives.ReadUInt32LittleEndian(p.Payload.AsSpan(16));
        int at = wide ? 24 : 20;
        uint packedSize = BinaryPrimitives.ReadUInt32LittleEndian(p.Payload.AsSpan(at));
        var chunk = p.Payload.AsMemory(at + 4);
        var block = inFlight.FirstOrDefault(b => b.Range.Start == start);
        if (block is null) return null;
        if (block.Packed is null) OnCompressed?.Invoke();
        block.Packed ??= new MemoryStream();
        block.PackedSize = packedSize;
        block.Packed.Write(chunk.Span);
        OnData?.Invoke(chunk.Length);
        if (block.Packed.Length < packedSize) return null;
        if (block.Packed.Length > packedSize) throw new InvalidDataException("Bloque comprimido más largo de lo anunciado.");

        block.Packed.Position = 0;
        using var z = new ZLibStream(block.Packed, CompressionMode.Decompress);
        var plain = new byte[block.Range.Length];
        int read = 0;
        while (read < plain.Length && await z.ReadAsync(plain.AsMemory(read), token) is var n and > 0) read += n;
        if (read != plain.Length) throw new InvalidDataException("El bloque comprimido no da el tamaño pedido.");
        await file.WriteAsync(start, plain, token);
        block.Received = block.Range.Length;
        return block;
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

    /// <summary>
    /// REQUESTPARTS: siempre tres pares inicio/fin (fin exclusivo), con los huecos a cero. Como aMule (DownloadClient.cpp), se usa
    /// OP_REQUESTPARTS_I64 solo si algún offset pasa de 32 bits, no por el tamaño del archivo.
    /// </summary>
    public static (byte Protocol, byte Opcode, byte[] Payload) BuildRequest(byte[] hash, IReadOnlyList<BlockRange> blocks)
    {
        bool large = blocks.Any(b => b.Start > uint.MaxValue || b.End > uint.MaxValue);
        var payload = Kad.KadWire.Build(w =>
        {
            w.Write(hash);
            for (int i = 0; i < 3; i++) { long v = i < blocks.Count ? blocks[i].Start : 0; if (large) w.Write((ulong)v); else w.Write((uint)v); }
            for (int i = 0; i < 3; i++) { long v = i < blocks.Count ? blocks[i].End : 0; if (large) w.Write((ulong)v); else w.Write((uint)v); }
        });
        return large ? (Ed2kOp.EmuleProt, Ed2kOp.RequestPartsI64, payload) : (Ed2kOp.EdonkeyProt, Ed2kOp.RequestParts, payload);
    }

    private static async Task RequestAsync(Ed2kConnection conn, byte[] hash, List<Pending> blocks, CancellationToken token)
    {
        var (protocol, opcode, payload) = BuildRequest(hash, blocks.Select(b => b.Range).ToList());
        await conn.SendAsync(protocol, opcode, payload, token);
    }

    /// <summary>Lee paquetes hasta que llega uno que cumple la condición; los demás (EMULEINFO, comentarios…) se ignoran.</summary>
    private async Task<Ed2kPacket?> WaitForAsync(Ed2kConnection conn, Func<Ed2kPacket, bool> match, TimeSpan timeout, CancellationToken token, bool allowTimeout = false)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var p = await conn.ReceiveAsync(limit.Token);
                if (match(p)) return p;
                if (p.IsEmule && p.Opcode == Ed2kOp.AnswerSources && OnSources is { } onSources)
                {
                    try
                    {
                        var (hash, list) = SourceExchange.Parse(p.Payload);
                        if (hash.AsSpan().SequenceEqual(file.Link.Hash)) onSources(list);
                    }
                    catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { }
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (allowTimeout) return null;
            throw new TimeoutException("La fuente dejó de contestar.");
        }
    }
}

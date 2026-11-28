using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using Mula.Ed2k.Kad;
using Mula.Ed2k.Share;
using Mula.Ed2k.Tcp;

namespace Mula.Ed2k.Upload;

public enum UploadState { Waiting, Connecting, Uploading }

/// <summary>Quien nos pide un archivo: en cola o en un hueco de subida. Se le reconoce por el hash de usuario.</summary>
public sealed class UploadClient(byte[] userHash)
{
    public byte[] UserHash { get; } = userHash;
    public string Key { get; } = Convert.ToHexString(userHash);
    public IPAddress? Address { get; internal set; }
    public ushort Port { get; internal set; }
    public bool LowId { get; internal set; }
    public bool SupportsCrypt { get; internal set; }
    /// <summary>Cliente de la familia eMule (aMule incluido): rango de cola con OP_QUEUERANKING; si no, OP_QUEUERANK.</summary>
    public bool IsMule { get; internal set; }
    public int SourceExchangeVersion { get; internal set; }
    /// <summary>Acepta bloques comprimidos con zlib (DataCompVer = 1).</summary>
    public bool AcceptsCompression { get; internal set; }
    internal readonly ConcurrentDictionary<string, DateTime> SourcesAnswered = new();
    public string Peer { get; internal set; } = "";
    public IShareable? File { get; internal set; }
    public UploadState State { get; internal set; }
    public DateTime WaitingSince { get; internal set; } = DateTime.UtcNow;
    public DateTime LastSeen { get; internal set; } = DateTime.UtcNow;
    public DateTime SlotStart { get; internal set; }
    public long SessionBytes { get; internal set; }
    public long TotalBytes { get; internal set; }
    public int FailedGrants { get; internal set; }
    /// <summary>Bytes que la compresión le ha ahorrado a este cliente.</summary>
    public long CompressionSaved { get; internal set; }
    internal readonly ConcurrentQueue<(DateTime At, int Bytes)> Recent = new();
    internal Ed2kConnection? Connection;
    internal bool Queued;
    public bool Reachable => !LowId && Port != 0 && Address is not null;
}

public sealed record UploadSnapshot(string Peer, string File, UploadState State, long SessionBytes, long TotalBytes, TimeSpan Waiting, double Score)
{
    public double Modifier { get; init; } = 1;
    public double Speed { get; init; }
    public long CompressionSaved { get; init; }
    /// <summary>Lo subido en este hueco respecto al límite de sesión (0-1).</summary>
    public double SlotProgress { get; init; }
}

/// <summary>
/// Parte servidora de eD2k (fase 6): acepta conexiones, contesta a HELLO, REQUESTFILENAME, SETREQFILEID, HASHSETREQUEST y
/// STARTUPLOADREQ, lleva la cola de subida (puntuación = espera × créditos) y sirve bloques a quien tiene hueco.
/// Un hueco dura <see cref="SessionLimit"/> bytes o <see cref="SlotTime"/> (lo primero) si hay más gente esperando; luego
/// OUTOFPARTREQS y a la cola, como aMule. Cuando se libera un hueco y el siguiente ya no está conectado, le llamamos nosotros
/// (HELLO + ACCEPTUPLOADREQ). También atiende la prueba de cortafuegos de Kad (OP_KAD_FWTCPCHECK_ACK) y las conexiones
/// en las que un cliente nos da hueco para una descarga nuestra (ACCEPTUPLOADREQ entrante).
/// </summary>
public sealed class Ed2kUploadServer : IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly SharedLibrary library;
    private readonly byte[] userHash;
    private readonly CreditStore credits;
    private readonly ConcurrentDictionary<string, UploadClient> clients = new();
    private readonly ConcurrentQueue<(DateTime At, int Bytes)> recent = new();
    private readonly CancellationTokenSource life = new();
    /// <summary>Todas las transiciones de estado y de cola (State, Queued, File, contadores de Stats.Queued) van bajo este cerrojo.</summary>
    private readonly Lock gate = new();
    private Task? acceptLoop, scheduler;

    public Ed2kUploadServer(SharedLibrary library, byte[] userHash, CreditStore credits, int port = 0, IPAddress? bind = null)
    {
        this.library = library;
        this.userHash = userHash;
        this.credits = credits;
        listener = new TcpListener(bind ?? IPAddress.Any, port);
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public string Nick { get; init; } = "mula";
    public int Slots { get; set; } = 6;
    public RateLimiter Limiter { get; } = new();
    /// <summary>Como SESSIONMAXTRANS de aMule: una parte y un poco.</summary>
    public long SessionLimit { get; init; } = Ed2kHash.PartSize + 20 * 1024;
    public TimeSpan SlotTime { get; init; } = TimeSpan.FromHours(1);
    /// <summary>aMule vuelve a preguntar cada ~29 min; a quien no vuelve en una hora se le olvida.</summary>
    public TimeSpan QueueKeep { get; init; } = TimeSpan.FromHours(1);
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(90);
    public int MaxQueue { get; init; } = 2000;
    public Action<string>? Log { get; init; }
    /// <summary>Un cliente al que pedimos un archivo nos llama para darnos hueco. Devuelve true si se queda la conexión.</summary>
    public Func<Ed2kConnection, Ed2kHello, CancellationToken, Task<bool>>? OnUploadAccepted { get; set; }
    /// <summary>Un nodo Kad confirma que nuestro puerto TCP es accesible.</summary>
    public Action<IPEndPoint>? OnFirewallAck { get; set; }
    /// <summary>Fuentes que conocemos de un archivo (hash del archivo, hash de quien pregunta), para el intercambio de fuentes.</summary>
    public Func<byte[], byte[], IReadOnlyList<Ed2kSource>>? SourcesFor { get; set; }
    /// <summary>Comprimir bloques para quien lo acepte, salvo archivos ya comprimidos.</summary>
    public bool Compress { get; set; } = true;
    public long CompressionSaved;

    public long TotalUploaded;
    public int Connections;

    public double Speed
    {
        get
        {
            var now = DateTime.UtcNow;
            while (recent.TryPeek(out var r) && now - r.At > TimeSpan.FromSeconds(10)) recent.TryDequeue(out _);
            return recent.Sum(r => (double)r.Bytes) / 10;
        }
    }

    public void Start()
    {
        listener.Start();
        acceptLoop = Task.Run(AcceptLoopAsync);
        scheduler = Task.Run(SchedulerAsync);
    }

    public IReadOnlyList<UploadSnapshot> Snapshot()
    {
        var now = DateTime.UtcNow;
        return clients.Values.Where(c => c.Queued || c.State != UploadState.Waiting)
            .Select(c => new UploadSnapshot(c.Peer, c.File?.Link.Name ?? "", c.State, c.SessionBytes, c.TotalBytes, now - c.WaitingSince, Score(c, now))
            {
                Modifier = credits.Modifier(c.UserHash),
                Speed = SpeedOf(c, now),
                CompressionSaved = c.CompressionSaved,
                SlotProgress = c.State == UploadState.Uploading ? Math.Min(1, c.SessionBytes / (double)SessionLimit) : 0,
            })
            .OrderBy(s => s.State == UploadState.Uploading ? 0 : 1).ThenByDescending(s => s.Score).ToList();
    }

    private static double SpeedOf(UploadClient c, DateTime now)
    {
        while (c.Recent.TryPeek(out var r) && now - r.At > TimeSpan.FromSeconds(10)) c.Recent.TryDequeue(out _);
        return c.Recent.Sum(r => (double)r.Bytes) / 10;
    }

    private double Score(UploadClient c, DateTime now) => Math.Max(1, (now - c.WaitingSince).TotalSeconds) * credits.Modifier(c.UserHash);

    // ---------------- conexiones ----------------

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!life.IsCancellationRequested)
            {
                var tcp = await listener.AcceptTcpClientAsync(life.Token);
                _ = Task.Run(async () =>
                {
                    Interlocked.Increment(ref Connections);
                    try
                    {
                        await using var conn = await Ed2kConnection.AcceptAsync(tcp, userHash, TimeSpan.FromSeconds(30), life.Token);
                        await ServeAsync(conn, grant: null, life.Token);
                    }
                    catch (Exception e) when (e is IOException or SocketException or TimeoutException or InvalidDataException or EndOfStreamException or OperationCanceledException or ObjectDisposedException) { }
                    finally
                    {
                        Interlocked.Decrement(ref Connections);
                        tcp.Dispose();
                    }
                });
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    /// <summary>Lado del que prueba el cortafuegos de otro nodo Kad: conectar a su TCP, saludar y confirmar.</summary>
    public async Task<bool> FirewallTestAsync(IPEndPoint target, byte[] theirHash, byte connectOptions, CancellationToken token = default)
    {
        try
        {
            bool crypt = (connectOptions & 0x01) != 0;
            await using var conn = await Ed2kConnection.ConnectAsync(target, crypt ? theirHash : null, TimeSpan.FromSeconds(20), token);
            await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.Hello, Ed2kHello.Mine(userHash, Nick, (ushort)Port).Encode(isHello: true), token);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            while (true)
            {
                var p = await conn.ReceiveAsync(limit.Token);
                if (p.IsEmule || p.Opcode != Ed2kOp.HelloAnswer) continue;
                await conn.SendAsync(Ed2kOp.EmuleProt, Ed2kOp.KadFwTcpCheckAck, [], token);
                return true;
            }
        }
        catch (Exception e) when (e is IOException or SocketException or TimeoutException or InvalidDataException or EndOfStreamException or OperationCanceledException) { return false; }
    }

    /// <summary>
    /// Atiende una conexión. Con <paramref name="grant"/> la abrimos nosotros para dar hueco a alguien de la cola:
    /// mandamos HELLO y, al llegar HELLOANSWER, ACCEPTUPLOADREQ.
    /// </summary>
    private async Task ServeAsync(Ed2kConnection conn, UploadClient? grant, CancellationToken token)
    {
        UploadClient? client = null;
        Ed2kHello? lastHello = null; // el último HELLO de esta conexión (para OnUploadAccepted)
        var sent = new HashSet<(long, long)>(); // aMule tampoco repite un bloque dentro de la sesión
        if (grant is not null)
            await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.Hello, Ed2kHello.Mine(userHash, Nick, (ushort)Port).Encode(isHello: true), token);
        try
        {
            while (true)
            {
                Ed2kPacket p;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    idle.CancelAfter(client?.State == UploadState.Uploading ? IdleTimeout : TimeSpan.FromMinutes(5));
                    try { p = await conn.ReceiveAsync(idle.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { return; }
                }

                if (!p.IsEmule)
                {
                    switch (p.Opcode)
                    {
                        case Ed2kOp.Hello:
                        {
                            var peer = Ed2kHello.Parse(p.Payload, isHello: true);
                            await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.HelloAnswer, Ed2kHello.Mine(userHash, Nick, (ushort)Port).Encode(isHello: false), token);
                            client = Track(peer, conn);
                            break;
                        }
                        case Ed2kOp.HelloAnswer:
                        {
                            var peer = Ed2kHello.Parse(p.Payload, isHello: false);
                            client = Track(peer, conn);
                            bool started = false;
                            if (grant is not null && client == grant)
                                lock (gate) if (client.State == UploadState.Connecting) { StartSlot(client); started = true; }
                            if (started)
                            {
                                await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.AcceptUploadReq, [], token);
                                Log?.Invoke($"Subida: hueco para {client.Peer} ({client.File?.Link.Name}), le llamamos nosotros");
                            }
                            break;
                        }
                        case Ed2kOp.RequestFileName when p.Payload.Length >= 16:
                        {
                            var file = GetServable(p.Payload.AsSpan(0, 16));
                            if (file is null) { await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.FileReqAnsNoFile, p.Payload[..16], token); break; }
                            Interlocked.Increment(ref library.Stats(file.Link).Requests);
                            var name = System.Text.Encoding.UTF8.GetBytes(file.Link.Name);
                            await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.ReqFileNameAnswer, KadWire.Build(w =>
                            {
                                w.Write(file.Link.Hash);
                                w.Write((ushort)name.Length);
                                w.Write(name);
                            }), token);
                            break;
                        }
                        case Ed2kOp.SetReqFileId when p.Payload.Length >= 16:
                        {
                            var file = GetServable(p.Payload.AsSpan(0, 16));
                            if (file is null) { await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.FileReqAnsNoFile, p.Payload[..16], token); break; }
                            // En cola o en hueco, el archivo solo cambia con STARTUPLOADREQ (que ajusta los contadores).
                            if (client is not null) lock (gate) if (client.State == UploadState.Waiting && !client.Queued) client.File = file;
                            await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.FileStatus, FileStatus(file), token);
                            break;
                        }
                        case Ed2kOp.HashSetRequest when p.Payload.Length >= 16:
                        {
                            var file = GetServable(p.Payload.AsSpan(0, 16));
                            if (file?.PartHashes is not { } hashes) { await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.FileReqAnsNoFile, p.Payload[..16], token); break; }
                            IReadOnlyList<byte[]> wire = file.Link.Size < Ed2kHash.PartSize ? [] : hashes;
                            await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.HashSetAnswer, KadWire.Build(w =>
                            {
                                w.Write(file.Link.Hash);
                                w.Write((ushort)wire.Count);
                                foreach (var h in wire) w.Write(h);
                            }), token);
                            break;
                        }
                        case Ed2kOp.StartUploadReq:
                        {
                            if (client is null) break;
                            var file = p.Payload.Length >= 16 ? GetServable(p.Payload.AsSpan(0, 16)) : client.File;
                            if (file is null)
                            {
                                if (p.Payload.Length >= 16) await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.FileReqAnsNoFile, p.Payload[..16], token);
                                break;
                            }
                            await RequestSlotAsync(client, file, conn, token);
                            break;
                        }
                        case Ed2kOp.RequestParts when p.Payload.Length >= 40:
                            if (!await ServePartsAsync(conn, client, p.Payload, wide: false, sent, token)) return;
                            break;
                        case Ed2kOp.CancelTransfer:
                        case Ed2kOp.EndOfDownload:
                            if (client is not null) Leave(client, "terminó");
                            break;
                        case Ed2kOp.AskSharedFiles or Ed2kOp.AskSharedDirs or Ed2kOp.AskSharedFilesDir:
                            await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.AskSharedDeniedAns, [], token);
                            break;
                        case Ed2kOp.AcceptUploadReq when grant is null && client is not null && OnUploadAccepted is { } handler:
                        {
                            // Alguien de quien descargamos nos llama para darnos hueco: la conexión pasa a la descarga.
                            if (lastHello is not null && await handler(conn, lastHello, token)) return;
                            break;
                        }
                    }
                }
                else
                {
                    switch (p.Opcode)
                    {
                        case Ed2kOp.RequestPartsI64 when p.Payload.Length >= 64:
                            if (!await ServePartsAsync(conn, client, p.Payload, wide: true, sent, token)) return;
                            break;
                        case Ed2kOp.PublicIpReq:
                            await conn.SendAsync(Ed2kOp.EmuleProt, Ed2kOp.PublicIpAnswer, conn.Remote.Address.MapToIPv4().GetAddressBytes(), token);
                            break;
                        case Ed2kOp.KadFwTcpCheckAck:
                            OnFirewallAck?.Invoke(conn.Remote);
                            break;
                        case Ed2kOp.RequestSources when p.Payload.Length >= 16 && client is { SourceExchangeVersion: > 0 } && SourcesFor is { } sourcesFor:
                        {
                            // Como aMule: a cada uno, una respuesta por archivo cada 40 min como mucho.
                            var hash = p.Payload[..16];
                            string key = Convert.ToHexString(hash);
                            if (client.SourcesAnswered.TryGetValue(key, out var last) && DateTime.UtcNow - last < SourceExchange.ReaskEvery) break;
                            var list = sourcesFor(hash, client.UserHash);
                            if (list.Count == 0) break;
                            client.SourcesAnswered[key] = DateTime.UtcNow;
                            await conn.SendAsync(Ed2kOp.EmuleProt, Ed2kOp.AnswerSources, SourceExchange.Answer(hash, list, Math.Min(client.SourceExchangeVersion, SourceExchange.Version)), token);
                            Log?.Invoke($"Intercambio de fuentes: {list.Count} fuentes para {client.Peer}");
                            break;
                        }
                    }
                }
            }
        }
        finally
        {
            lock (gate)
            {
                if (client is not null && client.Connection == conn)
                {
                    client.Connection = null;
                    // Si se corta en pleno hueco, el hueco se libera (aMule hace lo mismo); en cola sigue esperando.
                    if (client.State == UploadState.Uploading) LeaveLocked(client, "se cortó");
                }
                if (grant is not null && grant.State == UploadState.Connecting) grant.State = UploadState.Waiting;
            }
        }

        UploadClient Track(Ed2kHello peer, Ed2kConnection c)
        {
            lastHello = peer;
            var known = clients.GetOrAdd(Convert.ToHexString(peer.UserHash), _ => new UploadClient(peer.UserHash));
            known.Address = c.Remote.Address;
            known.Port = peer.Port;
            known.LowId = peer.ClientId != 0 && peer.ClientId < 16_777_216;
            known.SupportsCrypt = peer.SupportsCrypt;
            known.IsMule = peer.IsMule;
            known.SourceExchangeVersion = peer.SourceExchangeVersion;
            known.AcceptsCompression = peer.DataCompVersion == 1;
            known.Peer = $"{peer.Nick ?? "?"} ({peer.Software}{(peer.Mod is { } m ? $" [{m}]" : "")}, {c.Remote.Address})";
            known.LastSeen = DateTime.UtcNow;
            known.Connection = c;
            return known;
        }
    }

    private static readonly HashSet<string> Compressed = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".webm", ".mpg", ".mpeg", ".ts", ".ogm", ".divx", ".flv",
        ".mp3", ".ogg", ".flac", ".m4a", ".aac", ".opus", ".wma",
        ".zip", ".rar", ".7z", ".gz", ".bz2", ".xz", ".zst", ".cab", ".jpg", ".jpeg", ".png", ".gif", ".webp",
        ".epub", ".cbz", ".cbr", ".pdf", ".docx", ".xlsx", ".pptx", ".apk", ".jar", ".msi", ".dmg",
    };

    /// <summary>Como aMule: no se intenta con lo que ya va comprimido (vídeo, audio, archivadores, imágenes).</summary>
    public static bool AlreadyCompressed(string name) => Compressed.Contains(Path.GetExtension(name));

    /// <summary>zlib rápido; null si no ahorra al menos un 10 % (no vale la pena, y aMule hace lo mismo con «no compensa»).</summary>
    private static byte[]? Deflate(byte[] block)
    {
        var output = new MemoryStream(block.Length / 2);
        using (var z = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true)) z.Write(block);
        return output.Length < block.Length * 0.9 ? output.ToArray() : null;
    }

    /// <summary>Una descarga a medias sin ninguna parte verificada no se ofrece: no hay nada que darle a nadie.</summary>
    public static bool Servable(IShareable file) => file.IsComplete || Enumerable.Range(0, file.PartCount).Any(file.HasPart);

    private IShareable? GetServable(ReadOnlySpan<byte> hash) => library.Get(hash) is { } f && Servable(f) ? f : null;

    /// <summary>Como aMule (UploadDiskIOThread.cpp): el formato de 64 bits depende de los offsets, no del tamaño del archivo.</summary>
    public static bool IsLargeRange(long start, long end) => start > uint.MaxValue || end > uint.MaxValue;

    private void AddQueued(IShareable file, int delta) => Interlocked.Add(ref library.Stats(file.Link).Queued, delta);

    private static byte[] FileStatus(IShareable file)
    {
        // Completo: 0 partes («las tiene todas»). A medias: una marca por parte.
        if (file.IsComplete) return [.. file.Link.Hash, 0, 0];
        int count = file.PartCount;
        var bits = new byte[(count + 7) / 8];
        for (int i = 0; i < count; i++) if (file.HasPart(i)) bits[i / 8] |= (byte)(1 << (i % 8));
        return [.. file.Link.Hash, (byte)count, (byte)(count >> 8), .. bits];
    }

    // ---------------- cola ----------------

    private async Task RequestSlotAsync(UploadClient client, IShareable file, Ed2kConnection conn, CancellationToken token)
    {
        bool accept;
        int rank = 0;
        lock (gate)
        {
            if (client.State == UploadState.Uploading) accept = true;
            else
            {
                if (!client.Queued)
                {
                    if (clients.Values.Count(c => c.Queued) >= MaxQueue) return; // cola llena: aMule tampoco contesta
                    client.Queued = true;
                    client.WaitingSince = DateTime.UtcNow;
                    AddQueued(file, +1);
                }
                else if (client.File is { } old && old.Link.HashHex != file.Link.HashHex)
                {
                    AddQueued(old, -1);
                    AddQueued(file, +1);
                }
                client.File = file;
                // Hueco libre y nadie mejor esperando y localizable: entra ya.
                var now = DateTime.UtcNow;
                bool free = clients.Values.Count(c => c.State != UploadState.Waiting) < Slots;
                bool best = !clients.Values.Any(c => c != client && c.Queued && c.State == UploadState.Waiting && (c.Connection is not null || c.Reachable) && Score(c, now) > Score(client, now));
                accept = free && best && client.State == UploadState.Waiting;
                if (accept) StartSlot(client);
                else rank = 1 + clients.Values.Count(c => c != client && c.Queued && c.State == UploadState.Waiting && Score(c, now) > Score(client, now));
            }
        }
        if (accept)
        {
            await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.AcceptUploadReq, [], token);
            Log?.Invoke($"Subida: hueco para {client.Peer} ({file.Link.Name})");
            return;
        }
        if (client.IsMule) await conn.SendAsync(Ed2kOp.EmuleProt, Ed2kOp.QueueRanking, [(byte)rank, (byte)(rank >> 8), .. new byte[10]], token);
        else await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.QueueRank, BitConverter.GetBytes((uint)rank), token);
    }

    /// <summary>Con <see cref="gate"/> tomado.</summary>
    private static void StartSlot(UploadClient client)
    {
        client.State = UploadState.Uploading;
        client.SlotStart = DateTime.UtcNow;
        client.SessionBytes = 0;
        client.FailedGrants = 0;
    }

    /// <summary>Sale del hueco y de la cola (CANCELTRANSFER, corte o fin del archivo). Repetirlo no hace nada.</summary>
    private void Leave(UploadClient client, string why)
    {
        lock (gate) LeaveLocked(client, why);
    }

    private void LeaveLocked(UploadClient client, string why)
    {
        if (client.State == UploadState.Uploading)
            Log?.Invoke($"Subida: {client.Peer} {why} · {client.SessionBytes / 1048576.0:0.0} MB en este hueco");
        if (client.Queued)
        {
            client.Queued = false;
            if (client.File is { } f) AddQueued(f, -1);
        }
        client.State = UploadState.Waiting;
    }

    private async Task<bool> ServePartsAsync(Ed2kConnection conn, UploadClient? client, byte[] payload, bool wide, HashSet<(long, long)> sent, CancellationToken token)
    {
        if (client is not { State: UploadState.Uploading, File: { } file } || !payload.AsSpan(0, 16).SequenceEqual(file.Link.Hash)) return true;
        int size = wide ? 8 : 4;
        for (int i = 0; i < 3; i++)
        {
            long start = wide ? (long)BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(16 + size * i)) : BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(16 + size * i));
            long end = wide ? (long)BinaryPrimitives.ReadUInt64LittleEndian(payload.AsSpan(16 + size * (3 + i))) : BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(16 + size * (3 + i)));
            if (end <= start || end > file.Link.Size || end - start > 3 * Ed2kOp.BlockSize || !sent.Add((start, end))) continue;
            int part = (int)(start / Ed2kHash.PartSize);
            if (part != (int)((end - 1) / Ed2kHash.PartSize) || !file.HasPart(part)) continue;

            var block = new byte[end - start];
            await file.ReadAsync(start, block, token);
            bool large = IsLargeRange(start, end);
            if (Compress && client.AcceptsCompression && !AlreadyCompressed(file.Link.Name) && Deflate(block) is { } packed)
            {
                // OP_COMPRESSEDPART: inicio del bloque, tamaño comprimido total y el flujo zlib en trozos de 10 KiB.
                Interlocked.Add(ref CompressionSaved, block.Length - packed.Length);
                client.CompressionSaved += block.Length - packed.Length;
                for (int at = 0; at < packed.Length; at += 10240)
                {
                    int n = Math.Min(10240, packed.Length - at);
                    await Limiter.TakeAsync(n + 24, token);
                    await conn.SendAsync(Ed2kOp.EmuleProt, large ? Ed2kOp.CompressedPartI64 : Ed2kOp.CompressedPart, KadWire.Build(w =>
                    {
                        w.Write(file.Link.Hash);
                        if (large) w.Write((ulong)start); else w.Write((uint)start);
                        w.Write((uint)packed.Length);
                        w.Write(packed, at, n);
                    }), token);
                    Count(n);
                }
                continue;
            }
            for (long at = start; at < end; at += 10240)
            {
                long stop = Math.Min(at + 10240, end);
                int n = (int)(stop - at);
                large = IsLargeRange(at, stop); // cada trozo por su cuenta, como CreateStandardPackets
                await Limiter.TakeAsync(n + 24, token);
                await conn.SendAsync(large ? Ed2kOp.EmuleProt : Ed2kOp.EdonkeyProt, large ? Ed2kOp.SendingPartI64 : Ed2kOp.SendingPart, KadWire.Build(w =>
                {
                    w.Write(file.Link.Hash);
                    if (large) { w.Write((ulong)at); w.Write((ulong)stop); }
                    else { w.Write((uint)at); w.Write((uint)stop); }
                    w.Write(block, (int)(at - start), n);
                }), token);
                Count(n);
            }
        }

        void Count(int n)
        {
            recent.Enqueue((DateTime.UtcNow, n));
            client.Recent.Enqueue((DateTime.UtcNow, n));
            client.SessionBytes += n;
            client.TotalBytes += n;
            Interlocked.Add(ref TotalUploaded, n);
            Interlocked.Add(ref library.Stats(file.Link).Uploaded, n);
            credits.AddUploaded(client.UserHash, n);
        }

        bool requeue = false;
        lock (gate)
        {
            bool othersWaiting = clients.Values.Any(c => c != client && c.Queued && c.State == UploadState.Waiting);
            if (client.State == UploadState.Uploading && othersWaiting && (client.SessionBytes >= SessionLimit || DateTime.UtcNow - client.SlotStart >= SlotTime))
            {
                // De vuelta a la cola tras agotar su hueco (OUTOFPARTREQS).
                client.State = UploadState.Waiting;
                client.WaitingSince = DateTime.UtcNow;
                requeue = true;
            }
        }
        if (requeue)
        {
            Log?.Invoke($"Subida: {client.Peer} agotó su hueco ({client.SessionBytes / 1048576.0:0.0} MB), vuelve a la cola");
            await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.OutOfPartReqs, [], token);
        }
        return true;
    }

    /// <summary>Cada segundo: olvida a quien no vuelve, y si hay huecos libres llama al mejor de la cola que se pueda localizar.</summary>
    private async Task SchedulerAsync()
    {
        try
        {
            while (!life.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), life.Token);
                var now = DateTime.UtcNow;
                List<UploadClient> live = [], call = [];
                lock (gate)
                {
                    foreach (var c in clients.Values.Where(c => c.State == UploadState.Waiting && c.Connection is null && now - c.LastSeen > QueueKeep).ToList())
                    {
                        LeaveLocked(c, "no volvió");
                        clients.TryRemove(c.Key, out _);
                    }
                    int busy = clients.Values.Count(c => c.State != UploadState.Waiting);
                    if (busy >= Slots) continue;
                    var next = clients.Values.Where(c => c.Queued && c.State == UploadState.Waiting && c.File is not null && (c.Connection is not null || c.Reachable))
                        .OrderByDescending(c => Score(c, now)).Take(Slots - busy).ToList();
                    foreach (var c in next)
                    {
                        // Se marca aquí, con el cerrojo: así no se pasa de Slots aunque lleguen peticiones a la vez.
                        if (c.Connection is not null) { StartSlot(c); live.Add(c); }
                        else { c.State = UploadState.Connecting; call.Add(c); }
                    }
                }
                foreach (var c in live) GrantLive(c);
                foreach (var c in call) GrantByCall(c);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void GrantLive(UploadClient client)
    {
        if (client.Connection is not { } live) { Leave(client, "se cortó"); return; }
        _ = live.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.AcceptUploadReq, [], life.Token).ContinueWith(t => { if (t.IsFaulted) Leave(client, "se cortó"); }, TaskScheduler.Default);
        Log?.Invoke($"Subida: hueco para {client.Peer} ({client.File?.Link.Name})");
    }

    private void GrantByCall(UploadClient client)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await using var conn = await Ed2kConnection.ConnectAsync(new IPEndPoint(client.Address!, client.Port), client.SupportsCrypt ? client.UserHash : null, TimeSpan.FromSeconds(20), life.Token);
                await ServeAsync(conn, client, life.Token);
            }
            catch (Exception e) when (e is IOException or SocketException or TimeoutException or InvalidDataException or EndOfStreamException or OperationCanceledException or ObjectDisposedException)
            {
                // No contesta: tras dos intentos, fuera de la cola.
                lock (gate)
                {
                    if (client.State == UploadState.Connecting) client.State = UploadState.Waiting;
                    if (++client.FailedGrants >= 2) LeaveLocked(client, "no se pudo localizar");
                }
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        life.Cancel();
        listener.Stop();
        foreach (var t in new[] { acceptLoop, scheduler }) if (t is not null) { try { await t.WaitAsync(TimeSpan.FromSeconds(3)); } catch (Exception) { } }
    }
}

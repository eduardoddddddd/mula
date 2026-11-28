using System.Collections.Concurrent;
using System.Diagnostics;
using Mula.Ed2k.Kad;
using Mula.Ed2k.Tcp;

namespace Mula.Ed2k.Download;

public enum SourceState { Waiting, Connecting, Queued, Downloading, NothingNeeded, Dead }

public sealed class SourceInfo(Ed2kSource source)
{
    public Ed2kSource Source { get; internal set; } = source;
    public SourceState State { get; internal set; }
    public DateTime NextTry { get; internal set; } = DateTime.MinValue;
    public int Failures { get; internal set; }
    public int CorruptParts { get; internal set; }
    public uint? QueueRank { get; internal set; }
    public string? Peer { get; internal set; }
    public string? Detail { get; internal set; }
    public long Bytes { get; internal set; }
    /// <summary>Hash de usuario que dio en el saludo (aunque Kad no nos lo diera).</summary>
    public byte[]? PeerHash { get; internal set; }
    /// <summary>Partes que tenía en su último FILESTATUS.</summary>
    public bool[]? LastAvailable { get; internal set; }
    public DateTime LastSourceAsk { get; internal set; } = DateTime.MinValue;
    /// <summary>De dónde salió: «kad», «enlace», «intercambio»…</summary>
    public string Origin { get; internal set; } = "";
    /// <summary>Hay una sesión con ella (saliente o entrante). Solo se cambia con el cerrojo del gestor.</summary>
    internal bool Busy;
    /// <summary>Última vez que nos dio datos o nos tuvo en cola (para guardarla con el estado).</summary>
    public DateTime LastGood { get; internal set; }

    // Para el inspector.
    public bool Obfuscated { get; internal set; }
    public bool Compressed { get; internal set; }
    public uint? PreviousRank { get; internal set; }
    public long? CurrentBlock { get; internal set; }
    internal readonly ConcurrentQueue<(DateTime At, int Bytes)> Recent = new();
    public double Speed
    {
        get
        {
            var now = DateTime.UtcNow;
            while (Recent.TryPeek(out var r) && now - r.At > TimeSpan.FromSeconds(10)) Recent.TryDequeue(out _);
            return Recent.Sum(r => (double)r.Bytes) / 10;
        }
    }
}

public sealed record DownloadStatus(long Done, long Size, int PartsDone, int Parts, double Speed, long Corrupted,
    int Sources, int Downloading, int Queued, int Connecting, int Dead, bool Complete);

/// <summary>
/// Gestor de una descarga (fase 5): reparte bloques del <see cref="PartFile"/> entre varias fuentes a la vez, busca fuentes en Kad
/// cada cierto tiempo y vuelve a preguntar a las que nos tienen en cola (por TCP: aMule nos conoce por el hash de usuario).
/// </summary>
public sealed class Ed2kDownload(PartFile file, byte[] userHash, KadNode? kad = null)
{
    private readonly ConcurrentDictionary<string, SourceInfo> sources = new();
    private readonly ConcurrentQueue<(DateTime At, int Bytes)> recent = new();
    private DateTime lastKadSearch = DateTime.MinValue;
    private Task? kadSearch;

    public PartFile File => file;
    public int MaxConnections { get; init; } = 8;
    /// <summary>Cuánto se espera con la conexión abierta en la cola de otro antes de colgar y volver más tarde.</summary>
    public TimeSpan QueueWait { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>Cada cuánto se vuelve a preguntar a quien nos tiene en cola (aMule olvida a quien tarda más de una hora).</summary>
    public TimeSpan Reask { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan KadInterval { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan ReplyTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public Action<string>? Log { get; init; }
    public ushort MyTcpPort { get; init; }
    /// <summary>
    /// Puerto que anunciamos, consultado en cada sesión (el motor devuelve 0 mientras la prueba de cortafuegos diga que no
    /// somos accesibles). Si no se da, se usa <see cref="MyTcpPort"/>.
    /// </summary>
    public Func<ushort>? AdvertisedTcpPort { get; init; }
    public RateLimiter? Limiter { get; init; }
    /// <summary>Datos recibidos de un cliente (para sus créditos).</summary>
    public Action<byte[], int>? OnPeerData { get; init; }
    /// <summary>Con menos fuentes vivas que esto, se piden fuentes a las que ya tenemos (intercambio de fuentes).</summary>
    public int WantSources { get; init; } = 100;
    public int SourcesFromExchange;

    public IReadOnlyCollection<SourceInfo> Sources => sources.Values.ToList();

    private readonly ConcurrentDictionary<string, string> reportedNames = new();
    private string? magicWarning;

    /// <summary>Nombres con los que lo comparten las fuentes (OP_REQFILENAMEANSWER), una vez por fuente.</summary>
    public IReadOnlyCollection<string> ReportedNames => reportedNames.Values.ToList();

    /// <summary>Aviso anti-fakes: la cabecera no cuadra con la extensión, o la mayoría de las fuentes le dan otro nombre.</summary>
    public string? Warning => magicWarning ?? FakeCheck.NameMismatch(file.Link.Name, reportedNames.Values.ToList());

    /// <summary>Al terminar el bloque 0 se leen sus primeros bytes y se comparan con la firma de la extensión.</summary>
    private void CheckHeader(long blockStart)
    {
        if (blockStart != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var head = new byte[(int)Math.Min(64, file.Link.Size)];
                await file.ReadAsync(0, head);
                if (FakeCheck.MagicMismatch(file.Link.Name, head) is { } why)
                {
                    magicWarning = why;
                    Log?.Invoke($"⚠ Posible falso: {why}");
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        });
    }

    public bool AddSource(Ed2kSource source, string origin = "")
    {
        var info = sources.GetOrAdd(source.Key, _ => new SourceInfo(source) { Origin = origin });
        // Si llega otra vez con hash de usuario (de Kad), nos lo quedamos para poder ofuscar.
        if (info.Source.UserHash is null && source.UserHash is not null) info.Source = source;
        return info.Source == source;
    }

    private long received;
    private DateTime? runningSince;
    private TimeSpan runTime;

    /// <summary>Mayor velocidad vista (media de 10 s).</summary>
    public double PeakSpeed { get; private set; }
    /// <summary>Media desde que arrancó esta descarga en el motor (bytes recibidos / tiempo en marcha).</summary>
    public double AverageSpeed
    {
        get
        {
            var time = runTime + (runningSince is { } since ? DateTime.UtcNow - since : TimeSpan.Zero);
            return time.TotalSeconds < 1 ? 0 : Interlocked.Read(ref received) / time.TotalSeconds;
        }
    }

    public DownloadStatus Status()
    {
        var now = DateTime.UtcNow;
        while (recent.TryPeek(out var r) && now - r.At > TimeSpan.FromSeconds(10)) recent.TryDequeue(out _);
        double speed = recent.Sum(r => (double)r.Bytes) / 10;
        if (speed > PeakSpeed) PeakSpeed = speed;
        var all = sources.Values.ToList();
        return new DownloadStatus(file.BytesDone, file.Link.Size, file.DoneParts, file.PartCount, speed, file.CorruptedBytes,
            all.Count, all.Count(s => s.State == SourceState.Downloading), all.Count(s => s.State == SourceState.Queued),
            all.Count(s => s.State == SourceState.Connecting), all.Count(s => s.State == SourceState.Dead), file.IsComplete);
    }

    /// <summary>Corre hasta completar el archivo (devuelve true) o hasta que se cancele (el estado queda guardado para reanudar).</summary>
    public async Task<bool> RunAsync(CancellationToken token)
    {
        file.Availability = PartAvailability;
        file.OnBlockDone = CheckHeader;
        foreach (var saved in file.SavedSources)
            if (ParseSaved(saved) is { } source) AddSource(source, "guardada");
        var running = new Dictionary<Task<SourceResult>, SourceInfo>();
        // Las sesiones tienen su propio token: al completarse el archivo se cortan sin esperar a la fuente más lenta.
        using var sessions = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (gate)
        {
            accepting = true;
            acceptToken = sessions.Token;
        }
        runningSince = DateTime.UtcNow;
        try
        {
            while (!file.IsComplete)
            {
                token.ThrowIfCancellationRequested();
                MaybeSearchKad(token);

                var now = DateTime.UtcNow;
                foreach (var info in sources.Values.Where(s => s.State is SourceState.Waiting or SourceState.Queued or SourceState.NothingNeeded && s.NextTry <= now)
                             .OrderBy(s => s.State == SourceState.Queued ? s.QueueRank ?? uint.MaxValue : 0).ToList())
                {
                    if (running.Count >= MaxConnections) break;
                    lock (gate)
                    {
                        // Puede habernos llamado ella misma para darnos hueco (TryAcceptGrantAsync).
                        if (info.Busy) continue;
                        info.Busy = true;
                        info.State = SourceState.Connecting;
                    }
                    running[Task.Run(() => RunSourceAsync(info, sessions.Token), sessions.Token)] = info;
                }

                if (running.Count == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), token);
                    continue;
                }
                var finished = await Task.WhenAny(running.Keys.Append(Task.Delay(TimeSpan.FromSeconds(1), token).ContinueWith(_ => new SourceResult(SourceOutcome.Failed, ""), TaskScheduler.Default)));
                if (!running.TryGetValue(finished, out var src)) continue;
                running.Remove(finished);
                Settle(src, finished);
            }
            return true;
        }
        finally
        {
            Task[] inbound;
            lock (gate)
            {
                // A partir de aquí no entra ninguna sesión entrante; las que haya se esperan antes de soltar el PartFile.
                accepting = false;
                inbound = [.. grants];
            }
            sessions.Cancel();
            foreach (var t in running.Keys) { try { await t; } catch (Exception) { } }
            foreach (var t in inbound) { try { await t; } catch (Exception) { } }
            lock (gate)
                foreach (var info in running.Values) { info.Busy = false; if (info.State is SourceState.Connecting or SourceState.Downloading) info.State = SourceState.Waiting; }
            RememberGoodSources(); // también al pausar o reiniciar: las sesiones cortadas no pasan por Settle
            if (runningSince is { } since) { runTime += DateTime.UtcNow - since; runningSince = null; }
            file.Save();
        }
    }

    /// <summary>Fuentes que podemos pasar a otro (intercambio de fuentes): las que nos dan datos o nos tienen en cola, con IP pública o de la LAN.</summary>
    public IReadOnlyList<Ed2kSource> ShareableSources(byte[]? except = null) => sources.Values
        .Where(s => s.State != SourceState.Dead && s.Peer is not null && (s.Bytes > 0 || s.State == SourceState.Queued))
        .Where(s => except is null || !(s.PeerHash ?? s.Source.UserHash ?? []).AsSpan().SequenceEqual(except))
        .Select(s => s.Source with { UserHash = s.PeerHash ?? s.Source.UserHash })
        .ToList();

    private int[]? availability;
    private DateTime availabilityAt;

    /// <summary>Copia de la disponibilidad por parte, para el inspector.</summary>
    /// <remarks>Vacía si ninguna fuente nos ha dicho aún qué partes tiene (no es lo mismo «nadie la tiene» que «no lo sabemos»).</remarks>
    public int[] Availability() => sources.Values.Any(s => s.LastAvailable is not null) ? [.. Enumerable.Range(0, file.PartCount).Select(PartAvailability)] : [];

    /// <summary>Cuántas fuentes vivas tienen cada parte, según su último FILESTATUS (se recalcula cada 2 s).</summary>
    private int PartAvailability(int part)
    {
        var now = DateTime.UtcNow;
        var counts = availability;
        if (counts is null || now - availabilityAt > TimeSpan.FromSeconds(2))
        {
            counts = new int[file.PartCount];
            foreach (var s in sources.Values.Where(s => s.State != SourceState.Dead && s.LastAvailable is { } a && a.Length == counts.Length))
                for (int i = 0; i < counts.Length; i++) if (s.LastAvailable![i]) counts[i]++;
            availability = counts;
            availabilityAt = now;
        }
        return part < counts.Length ? counts[part] : 0;
    }

    private Ed2kSourceSession Session(SourceInfo info)
    {
        bool ask = sources.Values.Count(s => s.State != SourceState.Dead) < WantSources && DateTime.UtcNow - info.LastSourceAsk > SourceExchange.ReaskEvery;
        if (ask) info.LastSourceAsk = DateTime.UtcNow;
        return NewSession(info, ask);
    }

    private Ed2kSourceSession NewSession(SourceInfo info, bool ask) => new(userHash, file, info.Source)
    {
        AskForSources = ask,
        OnSources = list =>
        {
            int added = 0;
            foreach (var s in list.Where(s => !s.EndPoint.Equals(info.Source.EndPoint)))
            {
                bool isNew = !sources.ContainsKey(s.Key);
                AddSource(s, "intercambio");
                if (isNew) added++;
            }
            Interlocked.Add(ref SourcesFromExchange, added);
            if (list.Count > 0) Log?.Invoke($"Intercambio de fuentes: {info.Source.Key} nos pasa {list.Count} ({added} nuevas)");
        },
        ReplyTimeout = ReplyTimeout,
        MyTcpPort = AdvertisedTcpPort?.Invoke() ?? MyTcpPort,
        Limiter = Limiter,
        OnHello = h => info.PeerHash = h.UserHash,
        OnName = name => reportedNames[info.Source.Key] = name,
        OnTransport = obfuscated => info.Obfuscated = obfuscated,
        OnCompressed = () => info.Compressed = true,
        OnBlock = start => info.CurrentBlock = start,
        OnStatus = a => info.LastAvailable = a,
        OnData = n =>
        {
            recent.Enqueue((DateTime.UtcNow, n));
            info.Recent.Enqueue((DateTime.UtcNow, n));
            Interlocked.Add(ref received, n);
            info.Bytes += n;
            info.LastGood = DateTime.UtcNow;
            if (info.State != SourceState.Downloading) info.State = SourceState.Downloading;
            if (info.PeerHash is { } h) OnPeerData?.Invoke(h, n);
        },
        OnPart = p => Log?.Invoke($"Parte {p.Part + 1}/{file.PartCount} {(p.Verified ? "verificada" : "CORRUPTA, se vuelve a pedir")} ({info.Source.Key})"),
    };

    private Task<SourceResult> RunSourceAsync(SourceInfo info, CancellationToken token) => Session(info).RunAsync(QueueWait, token);

    private readonly Lock gate = new();
    private readonly List<Task> grants = [];
    private bool accepting;
    private CancellationToken acceptToken;

    /// <summary>
    /// Una fuente que nos tenía en cola nos llama para darnos hueco (ACCEPTUPLOADREQ en una conexión entrante).
    /// Si es de esta descarga y no hay ya una sesión con ella, se baja por esa conexión. Devuelve false si no es nuestra
    /// o si <see cref="RunAsync"/> no está en marcha. <see cref="RunAsync"/> espera a estas sesiones antes de terminar.
    /// </summary>
    public async Task<bool> TryAcceptGrantAsync(Ed2kConnection conn, Ed2kHello peer, CancellationToken token)
    {
        SourceInfo? info;
        CancellationToken run;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (!accepting || file.IsComplete) return false;
            info = sources.Values.FirstOrDefault(s => !s.Busy && s.State is SourceState.Queued or SourceState.Waiting && s.LastAvailable is not null
                && ((s.PeerHash ?? s.Source.UserHash) is { } h && h.AsSpan().SequenceEqual(peer.UserHash)));
            if (info is null) return false;
            info.Busy = true;
            info.State = SourceState.Downloading;
            run = acceptToken;
            grants.Add(finished.Task);
        }
        try
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(token, run);
            var task = NewSession(info, ask: false).RunGrantedAsync(conn, peer, info.LastAvailable!, both.Token);
            try { await task; } catch (Exception) { }
            Settle(info, task);
            return true;
        }
        finally
        {
            lock (gate) grants.Remove(finished.Task);
            finished.TrySetResult();
        }
    }

    /// <summary>Fuente como texto para el .part.json: «ip:puerto|hash|cifrado».</summary>
    public static string SavedText(Ed2kSource s) => $"{s.EndPoint}|{(s.UserHash is { } h ? Convert.ToHexString(h) : "")}|{s.CryptOptions}";

    public static Ed2kSource? ParseSaved(string text)
    {
        var f = text.Split('|');
        if (f.Length < 3 || !System.Net.IPEndPoint.TryParse(f[0], out var ep) || ep.Port == 0) return null;
        byte[]? hash = f[1].Length == 32 ? Convert.FromHexString(f[1]) : null;
        return new Ed2kSource(ep, hash, byte.TryParse(f[2], out byte c) ? c : (byte)0);
    }

    /// <summary>Las 30 fuentes buenas más recientes (primero las que más nos han dado) van al estado del PartFile.</summary>
    private void RememberGoodSources() =>
        file.SavedSources = sources.Values.Where(s => s.State != SourceState.Dead && s.LastGood > DateTime.MinValue)
            .OrderByDescending(s => s.LastGood > DateTime.UtcNow - TimeSpan.FromHours(6)).ThenByDescending(s => s.Bytes).ThenByDescending(s => s.LastGood)
            .Take(30).Select(s => SavedText(s.Source with { UserHash = s.PeerHash ?? s.Source.UserHash })).ToList();

    private void Settle(SourceInfo info, Task<SourceResult> task)
    {
        lock (gate) info.Busy = false;
        var now = DateTime.UtcNow;
        if (task.IsCompletedSuccessfully && (task.Result.Bytes > 0 || task.Result.Outcome == SourceOutcome.Queued))
        {
            info.LastGood = now;
            RememberGoodSources();
        }
        if (task.IsCanceled) { info.State = SourceState.Waiting; return; }
        if (task.Exception?.GetBaseException() is { } e)
        {
            info.Failures++;
            info.Detail = e.Message;
            // Tres fallos seguidos sin haber dado nunca datos: se da por muerta.
            info.State = info.Failures >= 3 && info.Bytes == 0 ? SourceState.Dead : SourceState.Waiting;
            info.NextTry = now + TimeSpan.FromMinutes(Math.Min(20, 2 * info.Failures));
            Log?.Invoke($"{info.Source.Key}: {e.Message}{(info.State == SourceState.Dead ? " (descartada)" : "")}");
            return;
        }
        var r = task.Result;
        info.Peer = r.Peer ?? info.Peer;
        info.Detail = r.Detail;
        info.Failures = 0;
        switch (r.Outcome)
        {
            case SourceOutcome.Queued:
                info.State = SourceState.Queued;
                if (info.QueueRank is { } before && r.QueueRank is not null) info.PreviousRank = before;
                info.QueueRank = r.QueueRank;
                // Si nos ha dado datos y nos ha devuelto a la cola (fin de su hueco), se vuelve a pedir pronto.
                info.NextTry = now + (r.Bytes > 0 ? TimeSpan.FromSeconds(Math.Min(30, Reask.TotalSeconds)) : Reask);
                break;
            case SourceOutcome.NothingNeeded:
                info.State = SourceState.NothingNeeded;
                info.NextTry = now + TimeSpan.FromMinutes(10);
                break;
            case SourceOutcome.Corrupt:
                // Puede ser un error de transmisión: se reintenta pronto, pero a la tercera parte mala se descarta.
                info.CorruptParts++;
                info.State = info.CorruptParts >= 3 ? SourceState.Dead : SourceState.Waiting;
                info.NextTry = now + TimeSpan.FromSeconds(10);
                break;
            case SourceOutcome.NoFile:
                info.State = SourceState.Dead;
                break;
            case SourceOutcome.FileComplete:
                info.State = SourceState.Waiting;
                break;
            default:
                info.State = SourceState.Waiting;
                info.NextTry = now + TimeSpan.FromMinutes(5);
                break;
        }
        Log?.Invoke($"{info.Source.Key}: {r.Detail}{(r.Bytes > 0 ? $" · {r.Bytes / 1048576.0:0.0} MB" : "")}");
    }

    private void MaybeSearchKad(CancellationToken token)
    {
        if (kad is null || kadSearch is { IsCompleted: false }) return;
        bool starving = !sources.Values.Any(s => s.State != SourceState.Dead);
        if (!starving && DateTime.UtcNow - lastKadSearch < KadInterval) return;
        lastKadSearch = DateTime.UtcNow;
        kadSearch = Task.Run(async () =>
        {
            try
            {
                var (found, report) = await kad.FindSourcesAsync(file.Link.Hash, (ulong)file.Link.Size, TimeSpan.FromSeconds(8), token: token);
                int added = found.Where(s => s.Direct)
                    .Count(s => AddSource(new Ed2kSource(new(s.Address!, s.TcpPort), s.UserHash, s.CryptOptions), "kad"));
                Log?.Invoke($"Kad: {found.Count} fuentes ({found.Count(s => s.Direct)} directas, {added} nuevas) de {report.NodesAnswered} nodos");
            }
            catch (Exception e) when (e is not OperationCanceledException) { Log?.Invoke("Kad: " + e.Message); }
        }, token);
    }
}

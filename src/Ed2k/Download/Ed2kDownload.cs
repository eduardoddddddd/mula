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

    public IReadOnlyCollection<SourceInfo> Sources => sources.Values.ToList();

    public bool AddSource(Ed2kSource source)
    {
        var info = sources.GetOrAdd(source.Key, _ => new SourceInfo(source));
        // Si llega otra vez con hash de usuario (de Kad), nos lo quedamos para poder ofuscar.
        if (info.Source.UserHash is null && source.UserHash is not null) info.Source = source;
        return info.Source == source;
    }

    public DownloadStatus Status()
    {
        var now = DateTime.UtcNow;
        while (recent.TryPeek(out var r) && now - r.At > TimeSpan.FromSeconds(10)) recent.TryDequeue(out _);
        double speed = recent.Sum(r => (double)r.Bytes) / 10;
        var all = sources.Values.ToList();
        return new DownloadStatus(file.BytesDone, file.Link.Size, file.DoneParts, file.PartCount, speed, file.CorruptedBytes,
            all.Count, all.Count(s => s.State == SourceState.Downloading), all.Count(s => s.State == SourceState.Queued),
            all.Count(s => s.State == SourceState.Connecting), all.Count(s => s.State == SourceState.Dead), file.IsComplete);
    }

    /// <summary>Corre hasta completar el archivo (devuelve true) o hasta que se cancele (el estado queda guardado para reanudar).</summary>
    public async Task<bool> RunAsync(CancellationToken token)
    {
        var running = new Dictionary<Task<SourceResult>, SourceInfo>();
        // Las sesiones tienen su propio token: al completarse el archivo se cortan sin esperar a la fuente más lenta.
        using var sessions = CancellationTokenSource.CreateLinkedTokenSource(token);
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
                    if (running.ContainsValue(info)) continue;
                    info.State = SourceState.Connecting;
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
            sessions.Cancel();
            foreach (var t in running.Keys) { try { await t; } catch (Exception) { } }
            file.Save();
        }
    }

    private async Task<SourceResult> RunSourceAsync(SourceInfo info, CancellationToken token)
    {
        var session = new Ed2kSourceSession(userHash, file, info.Source)
        {
            ReplyTimeout = ReplyTimeout,
            OnData = n => { recent.Enqueue((DateTime.UtcNow, n)); info.Bytes += n; if (info.State != SourceState.Downloading) info.State = SourceState.Downloading; },
            OnPart = p => Log?.Invoke($"Parte {p.Part + 1}/{file.PartCount} {(p.Verified ? "verificada" : "CORRUPTA, se vuelve a pedir")} ({info.Source.Key})"),
        };
        return await session.RunAsync(QueueWait, token);
    }

    private void Settle(SourceInfo info, Task<SourceResult> task)
    {
        var now = DateTime.UtcNow;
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
                info.QueueRank = r.QueueRank;
                info.NextTry = now + (r.Bytes > 0 ? TimeSpan.FromSeconds(30) : Reask);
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
                    .Count(s => AddSource(new Ed2kSource(new(s.Address!, s.TcpPort), s.UserHash, s.CryptOptions)));
                Log?.Invoke($"Kad: {found.Count} fuentes ({found.Count(s => s.Direct)} directas, {added} nuevas) de {report.NodesAnswered} nodos");
            }
            catch (Exception e) when (e is not OperationCanceledException) { Log?.Invoke("Kad: " + e.Message); }
        }, token);
    }
}

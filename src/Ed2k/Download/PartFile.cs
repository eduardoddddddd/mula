using System.Text.Json;

namespace Mula.Ed2k.Download;

/// <summary>Un bloque de hasta 180 KiB dentro de una parte (fin exclusivo).</summary>
public sealed record BlockRange(long Start, long End)
{
    public long Length => End - Start;
    public int Part => (int)(Start / Ed2kHash.PartSize);
}

public sealed record PartCompletion(int Part, bool Verified);

/// <summary>
/// Archivo en descarga: los datos en <c>nombre.part</c> y el estado en <c>nombre.part.json</c> (hashset, partes
/// verificadas y bloques sueltos ya escritos), para poder reanudar. Lo comparten todas las fuentes: cada una reserva
/// bloques, los escribe y, al cerrarse una parte, se verifica con MD4 contra el hashset.
/// </summary>
public sealed class PartFile : IAsyncDisposable, Share.IShareable
{
    private sealed record State(string Name, long Size, string Hash, string[]? PartHashes, string DoneParts, long[] DoneBlocks, long Corrupted, string[]? Sources = null);

    private readonly Lock gate = new();
    private readonly SemaphoreSlim io = new(1, 1);
    private readonly FileStream data;
    private readonly bool[] partDone;
    private readonly HashSet<long> doneBlocks = [];   // inicio de bloques escritos en partes aún sin verificar
    private readonly Dictionary<long, int> reserved = [];   // inicio de bloque → cuántas fuentes lo están bajando
    private IReadOnlyList<byte[]>? partHashes;
    private int blocksSinceSave;

    public Ed2kFileLink Link { get; }
    public string DataPath { get; }
    public string StatePath => DataPath + ".json";
    public int PartCount { get; }
    public long CorruptedBytes { get; private set; }
    /// <summary>
    /// Fuentes buenas recientes (hasta 30, como «ip:puerto|hash|cifrado»), guardadas con el estado para retomarlas al
    /// reiniciar sin esperar a Kad. Las mantiene el gestor de descargas.
    /// </summary>
    public IReadOnlyList<string> SavedSources { get; set; } = [];
    /// <summary>
    /// Modo secuencial (vista previa): primero el bloque inicial y el final (cabecera e índice: «moov» de MP4, «Cues» de MKV)
    /// y luego las partes en orden 0, 1, 2… en vez de la más rara.
    /// </summary>
    public bool Sequential { get; set; }
    /// <summary>Se llama con el inicio de cada bloque que se termina de escribir (el 0 sirve para mirar la cabecera).</summary>
    public Action<long>? OnBlockDone { get; set; }
    /// <summary>Cuántas fuentes tienen cada parte (lo pone el gestor de descargas). Sin él, se elige al azar.</summary>
    public Func<int, int>? Availability { get; set; }

    private PartFile(Ed2kFileLink link, string dataPath, FileStream data)
    {
        Link = link;
        DataPath = dataPath;
        this.data = data;
        // Una parte vacía al final (tamaño múltiplo exacto) no tiene datos: cuenta como hecha.
        PartCount = (int)(link.Size / Ed2kHash.PartSize + 1);
        partDone = new bool[PartCount];
        if (PartLength(PartCount - 1) == 0) partDone[PartCount - 1] = true;
        if (link.Size < Ed2kHash.PartSize) partHashes = [link.Hash];
    }

    public static async Task<PartFile> OpenAsync(Ed2kFileLink link, string directory)
    {
        Directory.CreateDirectory(directory);
        // «nombre.part» si está libre o ya es de este archivo; si lo usa otro enlace con el mismo nombre (otro hash),
        // «nombre.HASH8.part», para que no se pisen.
        string plain = Path.Combine(directory, Sanitize(link.Name) + ".part");
        string tagged = Path.Combine(directory, $"{Sanitize(link.Name)}.{link.HashHex[..8]}.part");
        string path = File.Exists(tagged) || File.Exists(tagged + ".json") ? tagged
            : !File.Exists(plain) && !File.Exists(plain + ".json") ? plain
            : await StateHashAsync(plain + ".json") == link.HashHex ? plain : tagged;
        FileStream stream;
        try { stream = Open(path); }
        catch (IOException) when (path == plain)
        {
            path = tagged; // otra descarga de este proceso lo tiene abierto y aún no ha guardado su estado
            stream = Open(path);
        }
        try
        {
            var file = new PartFile(link, path, stream);
            if (File.Exists(file.StatePath))
            {
                var state = JsonSerializer.Deserialize<State>(await File.ReadAllTextAsync(file.StatePath));
                if (state is null || state.Hash != link.HashHex || state.Size != link.Size)
                    throw new InvalidDataException($"{file.StatePath} es de otro archivo.");
                if (state.PartHashes is { } hashes) file.partHashes = hashes.Select(Convert.FromHexString).ToList();
                for (int i = 0; i < Math.Min(state.DoneParts.Length, file.PartCount); i++) file.partDone[i] |= state.DoneParts[i] == '1';
                foreach (var b in state.DoneBlocks) file.doneBlocks.Add(b);
                file.CorruptedBytes = state.Corrupted;
                file.SavedSources = state.Sources ?? [];
            }
            if (stream.Length != link.Size) stream.SetLength(link.Size);
            return file;
        }
        catch
        {
            // Sin esto el .part quedaría bloqueado hasta que el recolector cerrase el FileStream.
            await stream.DisposeAsync();
            throw;
        }

        static FileStream Open(string p) => new(p, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1 << 16, useAsync: true);
    }

    private static async Task<string?> StateHashAsync(string statePath)
    {
        try { return File.Exists(statePath) ? JsonSerializer.Deserialize<State>(await File.ReadAllTextAsync(statePath))?.Hash : null; }
        catch (Exception e) when (e is JsonException or IOException) { return null; }
    }

    public static string Sanitize(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return clean.Length == 0 ? "descarga" : clean;
    }

    public long PartLength(int part) => Math.Max(0, Math.Min(Ed2kHash.PartSize, Link.Size - part * Ed2kHash.PartSize));

    public bool NeedsHashSet { get { lock (gate) return partHashes is null; } }
    public string? LocalPath => DataPath;
    public IReadOnlyList<byte[]>? PartHashes { get { lock (gate) return partHashes; } }
    /// <summary>Solo se sube lo verificado con MD4.</summary>
    public bool HasPart(int part) { lock (gate) return partHashes is not null && part >= 0 && part < PartCount && partDone[part] && PartLength(part) > 0; }

    public async Task ReadAsync(long offset, Memory<byte> buffer, CancellationToken token = default)
    {
        await io.WaitAsync(token);
        try
        {
            data.Position = offset;
            await data.ReadExactlyAsync(buffer, token);
        }
        finally { io.Release(); }
    }
    public bool IsComplete { get { lock (gate) return partDone.All(x => x); } }
    public int DoneParts { get { lock (gate) return partDone.Count(x => x); } }
    public bool IsPartDone(int part) { lock (gate) return partDone[part]; }

    public long BytesDone
    {
        get
        {
            lock (gate)
                return Enumerable.Range(0, PartCount).Where(i => partDone[i]).Sum(PartLength)
                       + doneBlocks.Sum(start => BlockAt(start).Length);
        }
    }

    /// <summary>Acepta el hashset solo si cuadra con el hash del archivo (si no, la fuente miente o está corrupta).</summary>
    public bool TrySetHashSet(IReadOnlyList<byte[]> hashes)
    {
        if (hashes.Count != PartCount || !Ed2kHash.FromParts(hashes).AsSpan().SequenceEqual(Link.Hash)) return false;
        lock (gate) partHashes ??= hashes;
        Save();
        return true;
    }

    private BlockRange BlockAt(long start)
    {
        long partEnd = (start / Ed2kHash.PartSize) * Ed2kHash.PartSize + PartLength((int)(start / Ed2kHash.PartSize));
        return new BlockRange(start, Math.Min(start + Tcp.Ed2kOp.BlockSize, partEnd));
    }

    private IEnumerable<BlockRange> BlocksOf(int part)
    {
        long start = part * Ed2kHash.PartSize, end = start + PartLength(part);
        for (long s = start; s < end; s += Tcp.Ed2kOp.BlockSize) yield return BlockAt(s);
    }

    /// <summary>
    /// Reserva un bloque pendiente de una parte que la fuente tenga. Primero termina partes empezadas (se verifican antes);
    /// si no, la parte más rara entre las fuentes conocidas («rarest first»: si se va la única fuente de una parte, no nos
    /// quedamos al 99 %, y lo que subimos vale más), y entre las igual de raras, una al azar para que no coincidan.
    /// </summary>
    public BlockRange? Reserve(IReadOnlyList<bool> available)
    {
        lock (gate)
        {
            if (partHashes is null) return null;
            bool Free(BlockRange b) => !doneBlocks.Contains(b.Start) && !reserved.ContainsKey(b.Start);
            var candidates = Enumerable.Range(0, PartCount).Where(i => !partDone[i] && i < available.Count && available[i]).ToList();
            if (Sequential && SequentialPick(candidates, Free) is { } ordered)
            {
                reserved[ordered.Start] = 1;
                return ordered;
            }
            var started = candidates.Where(i => BlocksOf(i).Any(b => !Free(b)) && BlocksOf(i).Any(Free));
            int? part = started.Cast<int?>().FirstOrDefault();
            if (part is null)
            {
                var fresh = candidates.Where(i => BlocksOf(i).Any(Free)).ToList();
                if (fresh.Count == 0) return null;
                if (Availability is { } count)
                {
                    int rarest = fresh.Min(count);
                    fresh = fresh.Where(i => count(i) == rarest).ToList();
                }
                part = fresh[Random.Shared.Next(fresh.Count)];
            }
            var block = BlocksOf(part.Value).First(Free);
            reserved[block.Start] = 1;
            return block;
        }
    }

    /// <summary>Con el cerrojo tomado: bloque inicial, bloque final y luego el primer bloque libre en orden.</summary>
    private BlockRange? SequentialPick(List<int> candidates, Func<BlockRange, bool> free)
    {
        if (candidates.Count == 0) return null;
        int last = Enumerable.Range(0, PartCount).Last(i => PartLength(i) > 0);
        var first = BlocksOf(0).First();
        if (candidates.Contains(0) && free(first)) return first;
        var tail = BlocksOf(last).Last();
        if (candidates.Contains(last) && free(tail)) return tail;
        foreach (int part in candidates.Order())
            if (BlocksOf(part).FirstOrDefault(free) is { } block) return block;
        return null;
    }

    /// <summary>Estado de cada parte para el inspector: 0 falta, 1 escrita a medias, 2 con bloques en vuelo, 3 verificada.</summary>
    public byte[] PartMap()
    {
        lock (gate)
        {
            var map = new byte[PartCount];
            for (int i = 0; i < PartCount; i++)
            {
                if (partDone[i]) { map[i] = 3; continue; }
                var blocks = BlocksOf(i).ToList();
                map[i] = blocks.Any(b => reserved.ContainsKey(b.Start)) ? (byte)2 : blocks.Any(b => doneBlocks.Contains(b.Start)) ? (byte)1 : (byte)0;
            }
            return map;
        }
    }

    public int InFlightBlocks { get { lock (gate) return reserved.Count; } }

    /// <summary>Bytes seguidos ya escritos (verificados o no) a partir de <paramref name="offset"/>.</summary>
    public long AvailableFrom(long offset)
    {
        lock (gate)
        {
            long at = offset;
            while (at < Link.Size)
            {
                int part = (int)(at / Ed2kHash.PartSize);
                if (partDone[part]) { at = part * Ed2kHash.PartSize + PartLength(part); continue; }
                var block = BlockAt(part * Ed2kHash.PartSize + (at - part * Ed2kHash.PartSize) / Tcp.Ed2kOp.BlockSize * Tcp.Ed2kOp.BlockSize);
                if (!doneBlocks.Contains(block.Start)) break;
                at = block.End;
            }
            return Math.Max(0, at - offset);
        }
    }

    /// <summary>
    /// Modo final: sin bloques libres, una fuente ociosa puede bajar también uno que ya baja otra (el más reciente primero).
    /// Gana quien lo termine antes; así el último 1 % no depende de la fuente más lenta.
    /// </summary>
    public BlockRange? ReserveDuplicate(IReadOnlyList<bool> available, IReadOnlyCollection<long> mine)
    {
        lock (gate)
        {
            if (partHashes is null) return null;
            var start = reserved.Where(r => r.Value < 2 && !mine.Contains(r.Key) && !doneBlocks.Contains(r.Key))
                .Select(r => r.Key)
                .Where(s => { int p = (int)(s / Ed2kHash.PartSize); return p < available.Count && available[p] && !partDone[p]; })
                .Cast<long?>().FirstOrDefault();
            if (start is null) return null;
            reserved[start.Value]++;
            return BlockAt(start.Value);
        }
    }

    public void Release(BlockRange block)
    {
        lock (gate) Unreserve(block.Start);
    }

    private void Unreserve(long start)
    {
        if (reserved.TryGetValue(start, out int n) && n > 1) reserved[start] = n - 1;
        else reserved.Remove(start);
    }

    /// <summary>Si otra fuente ya terminó el bloque (o la parte está verificada), no se escribe: una copia tardía no debe pisar datos buenos.</summary>
    public bool IsBlockSettled(BlockRange block)
    {
        lock (gate) return doneBlocks.Contains(block.Start) || partDone[block.Part];
    }

    public async Task WriteAsync(long offset, ReadOnlyMemory<byte> bytes, CancellationToken token = default)
    {
        lock (gate)
        {
            int part = (int)(offset / Ed2kHash.PartSize);
            long blockStart = part * Ed2kHash.PartSize + (offset - part * Ed2kHash.PartSize) / Tcp.Ed2kOp.BlockSize * Tcp.Ed2kOp.BlockSize;
            if (partDone[part] || doneBlocks.Contains(blockStart)) return;
        }
        await io.WaitAsync(token);
        try
        {
            data.Position = offset;
            await data.WriteAsync(bytes, token);
        }
        finally { io.Release(); }
    }

    /// <summary>Marca el bloque como escrito; si con él se cierra la parte, la verifica. Una parte mala se borra y se vuelve a pedir.</summary>
    public async Task<PartCompletion?> CompleteBlockAsync(BlockRange block, CancellationToken token = default)
    {
        int part = block.Part;
        byte[] expected;
        lock (gate)
        {
            Unreserve(block.Start);
            if (partDone[part] || !doneBlocks.Add(block.Start)) return null; // otra fuente lo terminó antes (modo final)
            OnBlockDone?.Invoke(block.Start);
            if (!BlocksOf(part).All(b => doneBlocks.Contains(b.Start)) || partDone[part] || partHashes is null)
            {
                if (++blocksSinceSave >= 20) { blocksSinceSave = 0; SaveLocked(); }
                return null;
            }
            expected = partHashes[part];
        }

        var buffer = new byte[PartLength(part)];
        await io.WaitAsync(token);
        try
        {
            await data.FlushAsync(token);
            data.Position = part * Ed2kHash.PartSize;
            await data.ReadExactlyAsync(buffer, token);
        }
        finally { io.Release(); }
        bool ok = Md4.Hash(buffer).AsSpan().SequenceEqual(expected);

        lock (gate)
        {
            foreach (var b in BlocksOf(part)) doneBlocks.Remove(b.Start);
            if (ok) partDone[part] = true;
            else CorruptedBytes += buffer.Length;
            SaveLocked();
        }
        return new PartCompletion(part, ok);
    }

    /// <summary>Con todas las partes verificadas comprueba el hash ed2k completo y mueve el archivo a su nombre final.</summary>
    public async Task<string> FinishAsync(string directory, CancellationToken token = default)
    {
        if (!IsComplete) throw new InvalidOperationException("Al archivo aún le faltan partes.");
        await io.WaitAsync(token);
        try
        {
            await data.FlushAsync(token);
            data.Position = 0;
            var check = await Ed2kHash.ComputeAsync(data, token: token);
            if (!check.FileHash.AsSpan().SequenceEqual(Link.Hash)) throw new InvalidDataException("El hash ed2k del archivo completo no cuadra.");
            await data.DisposeAsync();
        }
        finally { io.Release(); }
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, Sanitize(Link.Name));
        for (int n = 1; File.Exists(target); n++)
            target = Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(Sanitize(Link.Name))} ({n}){Path.GetExtension(Link.Name)}");
        MoveFile(DataPath, target);
        File.Delete(StatePath);
        return target;
    }

    /// <summary>
    /// Mueve el archivo terminado. En el mismo volumen, un renombrado. Entre volúmenes (C: → E:, o un recurso de red)
    /// File.Move de Windows falla: se copia a «destino.tmp», se renombra y se borra el original. Si la copia falla
    /// (por ejemplo, disco lleno), el original queda intacto y se borra el .tmp.
    /// </summary>
    public static void MoveFile(string source, string target, bool forceCopy = false)
    {
        string? from = Path.GetPathRoot(Path.GetFullPath(source)), to = Path.GetPathRoot(Path.GetFullPath(target));
        if (!forceCopy && string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            File.Move(source, target);
            return;
        }
        string temp = target + ".tmp";
        try
        {
            File.Copy(source, temp, overwrite: true);
            File.Move(temp, target);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { }
            throw;
        }
        File.Delete(source);
    }

    /// <summary>ERROR_DISK_FULL (112) o ERROR_HANDLE_DISK_FULL (39), también en ENOSPC de Linux (HResult 28).</summary>
    public static bool IsDiskFull(Exception e) =>
        e is IOException io && (io.HResult & 0xFFFF) is 112 or 39 || e is IOException { HResult: 28 };

    public void Save()
    {
        lock (gate) SaveLocked();
    }

    private void SaveLocked()
    {
        var state = new State(Link.Name, Link.Size, Link.HashHex, partHashes?.Select(Convert.ToHexString).ToArray(),
            new string(partDone.Select(x => x ? '1' : '0').ToArray()), doneBlocks.Order().ToArray(), CorruptedBytes, SavedSources.Take(30).ToArray());
        string temp = StatePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state));
        File.Move(temp, StatePath, overwrite: true);
    }

    public async ValueTask DisposeAsync()
    {
        if (File.Exists(DataPath)) Save();
        await data.DisposeAsync();
        io.Dispose();
    }
}

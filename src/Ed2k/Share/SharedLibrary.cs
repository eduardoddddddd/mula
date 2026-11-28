using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Mula.Ed2k.Tcp;

namespace Mula.Ed2k.Share;

/// <summary>Contadores de un compartido, para la vista Compartidos.</summary>
public sealed class ShareStats
{
    public long Requests;
    public long Uploaded;
    public int Queued;
}

/// <summary>
/// Lo que compartimos: archivos completos de unas carpetas (con el hash guardado en caché) y las descargas en curso (sus partes
/// verificadas). La primera vez reaprovecha los hashes del <c>known.met</c> de aMule para no releer cientos de GB.
/// </summary>
public sealed class SharedLibrary
{
    private sealed record CacheEntry(string Path, long Size, long MTime, string Hash, string[]? Parts);

    private readonly ConcurrentDictionary<string, IShareable> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ShareStats> stats = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim scanGate = new(1, 1);

    public Action<string>? Log { get; init; }
    /// <summary>Se llama al aparecer un compartido nuevo (para publicarlo en Kad).</summary>
    public event Action<IShareable>? Added;

    public IReadOnlyCollection<IShareable> All => files.Values.ToList();
    public int Count => files.Count;
    public bool Hashing { get; private set; }

    public IShareable? Get(ReadOnlySpan<byte> hash) => hash.Length == 16 ? files.GetValueOrDefault(Convert.ToHexString(hash)) : null;
    public ShareStats Stats(Ed2kFileLink link) => stats.GetOrAdd(link.HashHex, _ => new ShareStats());

    public void Add(IShareable file)
    {
        // Un completo gana a una descarga a medias del mismo archivo.
        bool isNew = false;
        files.AddOrUpdate(file.Link.HashHex, _ => { isNew = true; return file; }, (_, old) => old.IsComplete && !file.IsComplete ? old : file);
        if (isNew) Added?.Invoke(file);
    }

    public void Remove(IShareable file) => files.TryRemove(new KeyValuePair<string, IShareable>(file.Link.HashHex, file));

    /// <summary>
    /// Recorre las carpetas: lo que ya está en caché (misma ruta, tamaño y fecha) no se vuelve a leer; lo que no, sale de
    /// known.met si cuadra (nombre y tamaño) o se calcula. Quita los completos que ya no existen.
    /// </summary>
    public async Task ScanAsync(IReadOnlyList<string> folders, string cachePath, string? knownMet = null, CancellationToken token = default)
    {
        await scanGate.WaitAsync(token);
        try
        {
            var cache = LoadCache(cachePath);
            var imported = knownMet is not null && File.Exists(knownMet) ? KnownMet.TryRead(knownMet, Log) : [];
            var found = new List<CacheEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int computed = 0, fromAmule = 0;
            var watch = Stopwatch.StartNew();
            foreach (var path in folders.Where(Directory.Exists).SelectMany(Walk).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                FileInfo info;
                try { info = new FileInfo(path); if (!info.Exists || info.Length == 0) continue; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                long mtime = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds();
                seen.Add(info.FullName);

                Ed2kHashSet? hashes = null;
                bool fresh = false;
                if (cache.TryGetValue(info.FullName, out var c) && c.Size == info.Length && c.MTime == mtime) hashes = FromEntry(c);
                if (hashes is null && imported.FirstOrDefault(k => k.Size == info.Length && k.Name.Equals(info.Name, StringComparison.OrdinalIgnoreCase)
                                                                    && Math.Abs(k.MTime - mtime) <= 7200) is { } k)
                {
                    hashes = k.Hashes;
                    fromAmule++;
                }
                if (hashes is null)
                {
                    fresh = true;
                    Hashing = true;
                    var one = Stopwatch.StartNew();
                    try
                    {
                        await using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan | FileOptions.Asynchronous);
                        hashes = await Ed2kHash.ComputeAsync(stream, token: token);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        Log?.Invoke($"Compartidos: no pude leer {info.Name}: {e.Message}");
                        continue;
                    }
                    computed++;
                    Log?.Invoke($"Compartidos: hash de {info.Name} ({info.Length / 1048576.0:0} MB en {one.Elapsed.TotalSeconds:0} s)");
                }
                var entry = new CacheEntry(info.FullName, hashes.Size, mtime, hashes.FileHashHex,
                    hashes.PartHashes.Count > 1 ? hashes.PartHashes.Select(Convert.ToHexString).ToArray() : null);
                found.Add(entry);
                cache[info.FullName] = entry;
                Add(new CompleteFile(info.FullName, hashes));
                // Cada 5 hashes nuevos se guarda la caché entera (lo que había más lo nuevo): si el escaneo se corta, no se
                // pierde nada. La lista final (solo lo que existe) se guarda al terminar.
                if (fresh && computed % 5 == 0) SaveCache(cachePath, cache.Values.ToList());
            }
            Hashing = false;
            foreach (var gone in files.Values.OfType<CompleteFile>().Where(f => !seen.Contains(f.LocalPath!)).ToList()) Remove(gone);
            SaveCache(cachePath, found);
            Log?.Invoke($"Compartidos: {found.Count} archivos ({computed} calculados, {fromAmule} de aMule) en {watch.Elapsed.TotalSeconds:0} s");
        }
        finally
        {
            Hashing = false;
            scanGate.Release();
        }
    }

    private static IEnumerable<string> Walk(string folder)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        foreach (var path in Directory.EnumerateFiles(folder, "*", options))
        {
            string name = Path.GetFileName(path);
            if (name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".part.json", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            yield return Path.GetFullPath(path);
        }
    }

    private static Ed2kHashSet? FromEntry(CacheEntry c)
    {
        try
        {
            var hash = Convert.FromHexString(c.Hash);
            IReadOnlyList<byte[]> parts = c.Parts is null ? [hash] : c.Parts.Select(Convert.FromHexString).ToList();
            return parts.Count == c.Size / Ed2kHash.PartSize + 1 || (parts.Count == 1 && c.Size < Ed2kHash.PartSize) ? new Ed2kHashSet(c.Size, hash, parts) : null;
        }
        catch (FormatException) { return null; }
    }

    private static Dictionary<string, CacheEntry> LoadCache(string path)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<List<CacheEntry>>(File.ReadAllText(path)) is { } list)
                return list.GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is JsonException or IOException) { }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    private static void SaveCache(string path, List<CacheEntry> entries)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(entries));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (IOException) { }
    }
}

/// <summary>Lectura de known.met de aMule (KnownFileList.cpp, KnownFile::LoadFromFile): fecha, hashset y etiquetas por archivo.</summary>
public static class KnownMet
{
    public sealed record Entry(string Name, long Size, long MTime, Ed2kHashSet Hashes);

    public static IReadOnlyList<Entry> TryRead(string path, Action<string>? log = null)
    {
        var list = new List<Entry>();
        try
        {
            using var r = new BinaryReader(File.OpenRead(path));
            byte version = r.ReadByte();
            if (version is not (0x0E or 0x0F)) return list;
            uint count = r.ReadUInt32();
            for (uint i = 0; i < count; i++)
            {
                long date = r.ReadUInt32();
                var hash = r.ReadBytes(16);
                int parts = r.ReadUInt16();
                var hashes = Enumerable.Range(0, parts).Select(_ => r.ReadBytes(16)).ToList();
                uint tags = r.ReadUInt32();
                string? name = null;
                ulong size = 0, sizeHigh = 0;
                for (uint t = 0; t < tags; t++)
                {
                    var tag = Ed2kTag.Read(r);
                    if (tag.Name is not null) continue;
                    if (tag.Id == 0x01 && name is null && tag.Text is { } n) name = n;
                    else if (tag.Id == 0x02 && tag.Int is { } s) size = s;
                    else if (tag.Id == 0x3A && tag.Int is { } h) sizeHigh = h; // FT_FILESIZE_HI de clientes antiguos
                }
                long total = (long)(size | (sizeHigh << 32));
                if (name is null || total <= 0) continue;
                IReadOnlyList<byte[]> partList = parts <= 1 ? [hash] : hashes;
                bool ok = parts <= 1 ? total < Ed2kHash.PartSize : partList.Count == total / Ed2kHash.PartSize + 1 && Ed2kHash.FromParts(partList).AsSpan().SequenceEqual(hash);
                if (ok) list.Add(new Entry(name, total, date, new Ed2kHashSet(total, hash, partList)));
            }
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or InvalidDataException or UnauthorizedAccessException)
        {
            log?.Invoke($"known.met: leído hasta donde se pudo ({list.Count} archivos): {e.Message}");
        }
        return list;
    }
}

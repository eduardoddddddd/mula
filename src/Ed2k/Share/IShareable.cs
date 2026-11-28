namespace Mula.Ed2k.Share;

/// <summary>Algo que podemos subir: un archivo completo o una descarga a medias (solo sus partes verificadas).</summary>
public interface IShareable
{
    Ed2kFileLink Link { get; }
    string? LocalPath { get; }
    /// <summary>Partes ed2k (tamaño / PARTSIZE + 1).</summary>
    int PartCount { get; }
    /// <summary>Hashes de parte; null mientras una descarga no tenga aún el hashset.</summary>
    IReadOnlyList<byte[]>? PartHashes { get; }
    bool IsComplete { get; }
    bool HasPart(int part);
    Task ReadAsync(long offset, Memory<byte> buffer, CancellationToken token = default);
    /// <summary>Bytes seguidos ya escritos a partir de <paramref name="offset"/> (para la vista previa por HTTP).</summary>
    long AvailableFrom(long offset);
}

/// <summary>Archivo completo en disco, con su hashset ya calculado.</summary>
public sealed class CompleteFile(string path, Ed2kHashSet hashes) : IShareable
{
    public Ed2kFileLink Link { get; } = new(Path.GetFileName(path), hashes.Size, hashes.FileHash);
    public string? LocalPath => path;
    public int PartCount => (int)(hashes.Size / Ed2kHash.PartSize + 1);
    public IReadOnlyList<byte[]>? PartHashes => hashes.PartHashes;
    public bool IsComplete => true;
    public bool HasPart(int part) => part >= 0 && part < PartCount;
    public long AvailableFrom(long offset) => Math.Max(0, hashes.Size - offset);

    public async Task ReadAsync(long offset, Memory<byte> buffer, CancellationToken token = default)
    {
        // Se abre en cada lectura (bloques de 180 KiB): no bloquea el archivo para YourFlix ni para borrarlo.
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
        int done = 0;
        while (done < buffer.Length)
        {
            int n = await RandomAccess.ReadAsync(handle, buffer[done..], offset + done, token);
            if (n == 0) throw new EndOfStreamException($"{path} es más corto de lo que era al calcular su hash.");
            done += n;
        }
    }
}

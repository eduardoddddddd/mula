namespace Mula.Ed2k;

/// <summary>Hash ed2k de un archivo y sus hashes de parte (MD4 por cada 9 728 000 bytes).</summary>
public sealed record Ed2kHashSet(long Size, byte[] FileHash, IReadOnlyList<byte[]> PartHashes)
{
    /// <summary>Hashes que se envían en OP_HASHSETANSWER: ninguno si el archivo cabe en una parte.</summary>
    public IReadOnlyList<byte[]> WireHashSet => Size < Ed2kHash.PartSize ? [] : PartHashes;

    public string FileHashHex => Convert.ToHexString(FileHash);
}

public static class Ed2kHash
{
    public const long PartSize = 9_728_000;

    /// <summary>
    /// Como aMule (ThreadTasks.cpp): número de partes = tamaño / PARTSIZE + 1, así que un archivo de tamaño múltiplo exacto
    /// lleva al final el MD4 de una parte vacía. Con una sola parte, el hash del archivo es el de esa parte.
    /// </summary>
    public static async Task<Ed2kHashSet> ComputeAsync(Stream stream, IProgress<long>? progress = null, CancellationToken token = default)
    {
        var parts = new List<byte[]>();
        var part = new Md4();
        long inPart = 0, total = 0;
        var buffer = new byte[1 << 20];
        while (true)
        {
            int want = (int)Math.Min(buffer.Length, PartSize - inPart);
            int read = await stream.ReadAsync(buffer.AsMemory(0, want), token);
            if (read == 0) break;
            part.Append(buffer.AsSpan(0, read));
            inPart += read;
            total += read;
            if (inPart == PartSize)
            {
                parts.Add(part.Finish());
                part = new Md4();
                inPart = 0;
            }
            progress?.Report(total);
        }
        parts.Add(part.Finish());
        return new Ed2kHashSet(total, FromParts(parts), parts);
    }

    public static Ed2kHashSet Compute(byte[] data) =>
        ComputeAsync(new MemoryStream(data, writable: false)).GetAwaiter().GetResult();

    public static byte[] FromParts(IReadOnlyList<byte[]> parts)
    {
        if (parts.Count == 0) throw new ArgumentException("Hace falta al menos un hash de parte.", nameof(parts));
        if (parts.Count == 1) return parts[0];
        var md4 = new Md4();
        foreach (var p in parts) md4.Append(p);
        return md4.Finish();
    }
}

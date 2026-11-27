using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace Mula.Ed2k.Kad;

/// <summary>Palabras clave de Kad (CSearchManager::GetWords y KadGetKeywordHash de aMule).</summary>
public static class KadKeyword
{
    public const string Separators = " ()[]{}<>,._-!?:;\\/\"";

    /// <summary>Palabras de al menos 3 bytes UTF-8, en minúsculas, sin repetir.</summary>
    public static IReadOnlyList<string> Words(string text) =>
        text.Split(Separators.ToCharArray(), StringSplitOptions.RemoveEmptyEntries)
            .Where(w => Encoding.UTF8.GetByteCount(w) >= 3)
            .Select(w => w.ToLowerInvariant())
            .Distinct()
            .ToList();

    /// <summary>aMule usa la palabra más larga como clave: suele ser la más rara y reparte la carga entre nodos.</summary>
    public static (string Keyword, IReadOnlyList<string> Others) Choose(IReadOnlyList<string> words)
    {
        if (words.Count == 0) throw new ArgumentException("La búsqueda necesita al menos una palabra de 3 letras o más.");
        string keyword = words.Aggregate((best, w) => w.Length > best.Length ? w : best);
        return (keyword, words.Where(w => w != keyword).ToList());
    }

    /// <summary>MD4 de la palabra en UTF-8, leído como entero big-endian (CUInt128::SetValueBE).</summary>
    public static UInt128 Hash(string keyword) => KadIo.FromHash(Md4.Hash(Encoding.UTF8.GetBytes(keyword)));

    /// <summary>
    /// Expresión de búsqueda para SEARCH_KEY_REQ cuando hay más palabras que la clave: aMule manda el resto como un solo
    /// parámetro de texto (tipo 1, uint16 + UTF-8) y el nodo exige que el nombre contenga todas.
    /// </summary>
    public static byte[] Terms(IReadOnlyList<string> rest)
    {
        if (rest.Count == 0) return [];
        var text = Encoding.UTF8.GetBytes(string.Join(' ', rest));
        return KadWire.Build(w => { w.Write((byte)1); w.Write(checked((ushort)text.Length)); w.Write(text); });
    }
}

public static class KadTagId
{
    public const string FileName = "\u0001", FileSize = "\u0002", FileType = "\u0003", FileFormat = "\u0004",
        Sources = "\u0015", PublishInfo = "3",
        MediaArtist = "Ð", MediaAlbum = "Ñ", MediaTitle = "Ò", MediaLength = "Ó", MediaBitrate = "Ô", MediaCodec = "Õ",
        Encryption = "ó", BuddyHash = "ø", ServerPort = "ú", ServerIp = "û",
        SourceUdpPort = "ü", SourcePort = "ý", SourceIp = "þ", SourceType = "ÿ";
}

/// <summary>KADEMLIA2_SEARCH_RES: quién contesta, para qué objetivo y una lista de (respuesta, etiquetas).</summary>
public sealed record KadSearchResponse(UInt128 Sender, UInt128 Target, IReadOnlyList<(UInt128 Answer, IReadOnlyList<KadTag> Tags)> Entries)
{
    public static KadSearchResponse Parse(byte[] payload) => KadWire.Parse(payload, r =>
    {
        var sender = r.ReadKadId();
        var target = r.ReadKadId();
        int count = r.ReadUInt16();
        var entries = new List<(UInt128, IReadOnlyList<KadTag>)>(count);
        for (int i = 0; i < count; i++) entries.Add((r.ReadKadId(), KadTag.ReadList(r)));
        return new KadSearchResponse(sender, target, entries);
    });

    public byte[] Encode() => KadWire.Build(w =>
    {
        w.WriteKadId(Sender);
        w.WriteKadId(Target);
        w.Write(checked((ushort)Entries.Count));
        foreach (var (answer, tags) in Entries)
        {
            w.WriteKadId(answer);
            KadTag.WriteList(w, tags);
        }
    });

    /// <summary>Peticiones: SEARCH_KEY_REQ (objetivo, posición inicial con 0x8000 si hay filtro, filtro) y SEARCH_SOURCE_REQ.</summary>
    public static byte[] KeywordRequest(UInt128 target, byte[] terms) => KadWire.Build(w =>
    {
        w.WriteKadId(target);
        w.Write((ushort)(terms.Length > 0 ? 0x8000 : 0));
        w.Write(terms);
    });

    public static byte[] SourceRequest(UInt128 fileId, ulong size) => KadWire.Build(w =>
    {
        w.WriteKadId(fileId);
        w.Write((ushort)0);
        w.Write(size);
    });
}

/// <summary>Un archivo encontrado por palabra clave, agregado entre todos los nodos que lo devuelven.</summary>
public sealed record KadFileResult(byte[] Hash, string Name, ulong Size, string? Type, uint Sources, uint PublishInfo, int Nodes, IReadOnlyList<KadTag> Tags)
{
    public string HashHex => Convert.ToHexString(Hash);
    public Ed2kFileLink Link => new(Name, (long)Size, Hash);

    /// <summary>Devuelve null si falta nombre o tamaño, como CSearch::ProcessResultKeyword.</summary>
    public static KadFileResult? From(UInt128 answer, IReadOnlyList<KadTag> tags)
    {
        string? name = tags.FirstOrDefault(t => t.Name == KadTagId.FileName)?.Text;
        var sizeTag = tags.FirstOrDefault(t => t.Name == KadTagId.FileSize);
        ulong? size = sizeTag?.Int ?? (sizeTag?.Value is byte[] { Length: 8 } bsob ? BinaryPrimitives.ReadUInt64LittleEndian(bsob) : null);
        if (string.IsNullOrEmpty(name) || size is null or 0) return null;
        uint sources = (uint)Math.Min(tags.FirstOrDefault(t => t.Name == KadTagId.Sources)?.Int ?? 0, 65500);
        uint publish = (uint)(tags.FirstOrDefault(t => t.Name == KadTagId.PublishInfo)?.Int ?? 0);
        return new KadFileResult(KadIo.ToHash(answer), name, size.Value, tags.FirstOrDefault(t => t.Name == KadTagId.FileType)?.Text, sources, publish, 1, tags);
    }
}

/// <summary>Una fuente de un archivo (CSearch::ProcessResultFile). Tipos 1/4: directa; 3/5: con «buddy»; 6: callback UDP.</summary>
public sealed record KadSourceResult(byte[] UserHash, byte Type, IPAddress? Address, ushort TcpPort, ushort UdpPort, IPAddress? BuddyAddress, ushort BuddyPort, byte CryptOptions)
{
    public bool Direct => Type is 1 or 4 && Address is not null && TcpPort != 0;
    public bool Firewalled => Type is 3 or 5 or 6;

    public static KadSourceResult? From(UInt128 answer, IReadOnlyList<KadTag> tags)
    {
        ulong N(string name) => tags.FirstOrDefault(t => t.Name == name)?.Int ?? 0;
        byte type = (byte)N(KadTagId.SourceType);
        if (type is not (1 or 3 or 4 or 5 or 6)) return null; // el 2 lo descarta aMule: hay clientes que lo usan mal
        var ip = N(KadTagId.SourceIp) is var raw and > 0 ? KadIo.KadIpToAddress((uint)raw) : null;
        var buddy = N(KadTagId.ServerIp) is var b and > 0 ? KadIo.KadIpToAddress((uint)b) : null;
        return new KadSourceResult(KadIo.ToHash(answer), type, ip, (ushort)N(KadTagId.SourcePort), (ushort)N(KadTagId.SourceUdpPort),
            buddy, (ushort)N(KadTagId.ServerPort), (byte)N(KadTagId.Encryption));
    }
}

public sealed record KadSearchReport(string Keyword, UInt128 Target, int NodesAsked, int NodesAnswered, int Packets, TimeSpan Elapsed);

using System.Net;
using Mula.Ed2k.Kad;

namespace Mula.Ed2k.Tcp;

/// <summary>
/// Intercambio de fuentes SX1 (OP_REQUESTSOURCES / OP_ANSWERSOURCES, CPartFile::CreateSrcInfoPacket y AddClientSources):
/// quien ya baja un archivo nos pasa las fuentes que conoce, sin esperar a Kad. Respuesta: hash, uint16 número y por fuente
/// ID (4), puerto (2), servidor (4 + 2), y según la versión del que pregunta, hash de usuario (v2+) y opciones de cifrado (v4).
/// El ID va en formato «híbrido» (IP en orden de host) desde la v3; antes, la IP en orden de red. Un ID &lt; 16 777 216 es LowID.
/// </summary>
public static class SourceExchange
{
    public const int Version = 4;
    /// <summary>aMule no contesta a la misma persona más de una vez cada 40 min (SOURCECLIENTREASKS).</summary>
    public static readonly TimeSpan ReaskEvery = TimeSpan.FromMinutes(40);

    public static byte[] Answer(byte[] fileHash, IReadOnlyList<Ed2kSource> sources, int version) => KadWire.Build(w =>
    {
        var usable = sources.Where(s => s.EndPoint.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && s.EndPoint.Port is > 0 and <= ushort.MaxValue)
            .Take(500).ToList();
        w.Write(fileHash);
        w.Write((ushort)usable.Count);
        foreach (var s in usable)
        {
            uint hybrid = KadIo.AddressToKadIp(s.EndPoint.Address);
            w.Write(version > 2 ? hybrid : BitConverter.ToUInt32(s.EndPoint.Address.MapToIPv4().GetAddressBytes()));
            w.Write((ushort)s.EndPoint.Port);
            w.Write(0u);
            w.Write((ushort)0);
            if (version >= 2) w.Write(s.UserHash is { Length: 16 } h ? h : new byte[16]);
            if (version >= 4) w.Write((byte)(s.CryptOptions & 0x07));
        }
    });

    /// <summary>Lee una respuesta; la versión se deduce del tamaño, como hace aMule. Las LowID se descartan (no se puede conectar).</summary>
    public static (byte[] FileHash, IReadOnlyList<Ed2kSource> Sources) Parse(byte[] payload)
    {
        return KadWire.Parse(payload, r =>
        {
            var hash = r.ReadBytes(16);
            int count = r.ReadUInt16();
            var list = new List<Ed2kSource>(count);
            if (count == 0) return (hash, (IReadOnlyList<Ed2kSource>)list);
            long data = payload.Length - 18;
            int entry = data % count == 0 ? (int)(data / count) : 0;
            if (entry is not (12 or 28 or 29)) throw new InvalidDataException($"Intercambio de fuentes con un tamaño que no cuadra ({data} bytes para {count}).");
            for (int i = 0; i < count; i++)
            {
                uint id = r.ReadUInt32();
                ushort port = r.ReadUInt16();
                r.ReadUInt32();
                r.ReadUInt16();
                byte[]? user = entry >= 28 ? r.ReadBytes(16) : null;
                byte crypt = entry == 29 ? r.ReadByte() : (byte)0;
                // v1: IP en orden de red; v3+: híbrido (orden de host). A nosotros nos contestan en v4 (la que anunciamos).
                uint hybrid = entry == 12 ? (uint)IPAddress.NetworkToHostOrder((int)id) : id;
                if (hybrid < 16_777_216 || port == 0) continue;
                var ip = KadIo.KadIpToAddress(hybrid);
                list.Add(new Ed2kSource(new IPEndPoint(ip, port), user is not null && user.Any(b => b != 0) ? user : null, crypt));
            }
            return (hash, (IReadOnlyList<Ed2kSource>)list);
        });
    }
}

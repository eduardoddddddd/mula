using System.Security.Cryptography;

namespace Mula.Ed2k.Tcp;

/// <summary>Saludo OP_HELLO / OP_HELLOANSWER (CUpDownClient::SendHelloTypePacket y ProcessHelloTypePacket).</summary>
public sealed record Ed2kHello(byte[] UserHash, uint ClientId, ushort Port, IReadOnlyList<Ed2kTag> Tags, uint ServerIp, ushort ServerPort)
{
    private ulong Tag(byte id) => Tags.FirstOrDefault(t => t.Id == id && t.Name is null)?.Int ?? 0;

    public string? Nick => Tags.FirstOrDefault(t => t.Id == Ed2kClientTag.Name && t.Name is null)?.Text;
    public string? Mod => Tags.FirstOrDefault(t => t.Id == Ed2kClientTag.ModVersion)?.Text;
    public bool IsMule => Tags.Any(t => t.Id == Ed2kClientTag.EmuleVersion);
    public uint MuleVersion => (uint)Tag(Ed2kClientTag.EmuleVersion);
    public ulong MiscOptions1 => Tag(Ed2kClientTag.EmuleMiscOptions1);
    public ulong MiscOptions2 => Tag(Ed2kClientTag.EmuleMiscOptions2);
    /// <summary>Versión de intercambio de fuentes (bits 12-15 de misc1; 0 = no lo soporta).</summary>
    public int SourceExchangeVersion => (int)((MiscOptions1 >> 12) & 0x0F);
    /// <summary>Compresión de datos (bits 20-23 de misc1): 1 = acepta OP_COMPRESSEDPART.</summary>
    public int DataCompVersion => (int)((MiscOptions1 >> 20) & 0x0F);
    public bool SupportsCrypt => (MiscOptions2 & (1 << 7)) != 0;
    public bool RequiresCrypt => (MiscOptions2 & (1 << 9)) != 0;
    public bool SupportsLargeFiles => (MiscOptions2 & (1 << 4)) != 0;

    public string Software
    {
        get
        {
            uint v = MuleVersion;
            if (v == 0) return "eDonkey";
            string name = (v >> 24) switch { 0 => "eMule", 1 => "cDonkey", 2 => "xMule", 3 => "aMule", 4 => "Shareaza", 10 => "MLDonkey", _ => $"cliente {v >> 24}" };
            return $"{name} {(v >> 17) & 0x7F}.{(v >> 10) & 0x7F}.{(v >> 7) & 0x7}";
        }
    }

    /// <summary>
    /// Nuestro saludo. Anunciamos solo lo que implementamos: compresión de datos, intercambio de fuentes v4 (SX1; no SX2, que
    /// aMule 3.0.1 rechaza fuera de un multipaquete), archivos grandes y ofuscación; sin AICH ni UDP. ID 0: el otro usará la IP
    /// desde la que conectamos.
    /// Sin puerto accesible (<paramref name="tcpPort"/> = 0) se manda ID 1: aMule nos trata como LowID y nos guarda el sitio
    /// hasta que volvamos a preguntar. Con ID 0 nos tomaría por HighID, intentaría llamarnos, fallaría y nos sacaría de su cola.
    /// </summary>
    public static Ed2kHello Mine(byte[] userHash, string nick, ushort tcpPort = 0) => new(userHash, tcpPort == 0 ? 1u : 0u, tcpPort,
    [
        Ed2kTag.String(Ed2kClientTag.Name, nick),
        Ed2kTag.Integer(Ed2kClientTag.Version, Ed2kClientTag.EdonkeyVersion),
        Ed2kTag.Integer(Ed2kClientTag.EmuleUdpPorts, 0),
        // Compatible con aMule 3.0.1 (SO_AMULE = 3); el nombre real va en ModVersion.
        Ed2kTag.Integer(Ed2kClientTag.EmuleVersion, (3u << 24) | (3u << 17) | (0u << 10) | (1u << 7)),
        // Misc1: unicode (bit 28), compresión de datos v1 (bits 20-23), intercambio de fuentes v4 (bits 12-15) y «no ver compartidos» (bit 2).
        Ed2kTag.Integer(Ed2kClientTag.EmuleMiscOptions1, (1u << 28) | (1u << 20) | (4u << 12) | (1u << 2)),
        // Misc2: archivos grandes (bit 4) y soporta ofuscación (bit 7).
        Ed2kTag.Integer(Ed2kClientTag.EmuleMiscOptions2, (1u << 4) | (1u << 7)),
        Ed2kTag.String(Ed2kClientTag.ModVersion, "mula"),
    ], 0, 0);

    /// <summary>OP_HELLO lleva delante un byte con el tamaño del hash (16); OP_HELLOANSWER no.</summary>
    public byte[] Encode(bool isHello) => Kad.KadWire.Build(w =>
    {
        if (isHello) w.Write((byte)16);
        w.Write(UserHash);
        w.Write(ClientId);
        w.Write(Port);
        w.Write((uint)Tags.Count);
        foreach (var t in Tags) t.Write(w);
        w.Write(ServerIp);
        w.Write(ServerPort);
    });

    public static Ed2kHello Parse(byte[] payload, bool isHello) => Kad.KadWire.Parse(payload, r =>
    {
        if (isHello && r.ReadByte() != 16) throw new InvalidDataException("HELLO con un hash de usuario que no es de 16 bytes.");
        var hash = r.ReadBytes(16);
        uint id = r.ReadUInt32();
        ushort port = r.ReadUInt16();
        uint count = r.ReadUInt32();
        if (count > 64) throw new InvalidDataException("HELLO con demasiadas etiquetas.");
        var tags = new List<Ed2kTag>((int)count);
        for (int i = 0; i < count; i++) tags.Add(Ed2kTag.Read(r));
        long left = r.BaseStream.Length - r.BaseStream.Position;
        uint serverIp = left >= 6 ? r.ReadUInt32() : 0;
        ushort serverPort = left >= 6 ? r.ReadUInt16() : (ushort)0;
        return new Ed2kHello(hash, id, port, tags, serverIp, serverPort);
    });
}

/// <summary>Hash de usuario: 16 bytes aleatorios con las marcas de eMule ([5] = 14, [14] = 111), guardado para no cambiarlo nunca.</summary>
public static class UserHash
{
    public static byte[] New()
    {
        var hash = RandomNumberGenerator.GetBytes(16);
        hash[5] = 14;
        hash[14] = 111;
        return hash;
    }

    /// <summary>aMule banea a quien cambia de hash desde la misma IP, así que se crea una vez y se reutiliza.</summary>
    public static byte[] LoadOrCreate(string path)
    {
        if (File.Exists(path) && File.ReadAllBytes(path) is { Length: 16 } saved) return saved;
        var hash = New();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllBytes(path, hash);
        return hash;
    }
}

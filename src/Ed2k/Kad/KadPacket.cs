using System.IO.Compression;

namespace Mula.Ed2k.Kad;

/// <summary>Opcodes Kad2 (include/protocol/kad2/Client2Client/UDP.h de aMule).</summary>
public static class KadOp
{
    public const byte Header = 0xE4;
    public const byte PackedHeader = 0xE5;
    public const byte Version = 0x08; // KADEMLIA_VERSION de aMule 3.0.1 (0.49b)

    public const byte BootstrapReq = 0x01;
    public const byte BootstrapRes = 0x09;
    public const byte HelloReq = 0x11;
    public const byte HelloRes = 0x19;
    public const byte Req = 0x21;
    public const byte HelloResAck = 0x22;
    public const byte Res = 0x29;
    public const byte SearchKeyReq = 0x33;
    public const byte SearchSourceReq = 0x34;
    public const byte SearchNotesReq = 0x35;
    public const byte SearchRes = 0x3B;
    public const byte PublishKeyReq = 0x43;
    public const byte PublishSourceReq = 0x44;
    public const byte PublishRes = 0x4B;
    public const byte FirewalledReq = 0x50;
    public const byte Firewalled2Req = 0x53;
    public const byte FirewalledRes = 0x58;
    public const byte FirewalledAckRes = 0x59;
    public const byte Ping = 0x60;
    public const byte Pong = 0x61;
    public const byte FirewallUdp = 0x62;
}

public sealed record KadPacket(byte Opcode, byte[] Payload)
{
    public byte[] Encode()
    {
        var data = new byte[2 + Payload.Length];
        data[0] = KadOp.Header;
        data[1] = Opcode;
        Payload.CopyTo(data, 2);
        return data;
    }

    /// <summary>Devuelve null si el datagrama no es Kad en claro (por ejemplo, uno ofuscado).</summary>
    public static KadPacket? TryDecode(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length < 2) return null;
        if (datagram[0] == KadOp.Header) return new(datagram[1], datagram[2..].ToArray());
        if (datagram[0] != KadOp.PackedHeader) return null;
        try
        {
            // aMule usa uncompress() de zlib (cabecera zlib, no deflate crudo).
            using var z = new ZLibStream(new MemoryStream(datagram[2..].ToArray()), CompressionMode.Decompress);
            using var output = new MemoryStream();
            z.CopyTo(output);
            return new(datagram[1], output.ToArray());
        }
        catch (InvalidDataException) { return null; }
    }
}

/// <summary>Respuesta KADEMLIA2_BOOTSTRAP_RES: el nodo que contesta y hasta 20 contactos suyos.</summary>
public sealed record BootstrapResponse(KadContact Sender, IReadOnlyList<KadContact> Contacts)
{
    public static BootstrapResponse Parse(byte[] payload, System.Net.IPEndPoint from)
    {
        using var r = new BinaryReader(new MemoryStream(payload, writable: false));
        var id = r.ReadKadId();
        ushort tcp = r.ReadUInt16();
        byte version = r.ReadByte();
        var sender = new KadContact(id, from.Address.MapToIPv4(), (ushort)from.Port, tcp, version, Verified: true);
        ushort count = r.ReadUInt16();
        var contacts = new List<KadContact>(count);
        for (int i = 0; i < count; i++)
        {
            var cid = r.ReadKadId();
            var ip = r.ReadKadIp();
            ushort udp = r.ReadUInt16();
            ushort ctcp = r.ReadUInt16();
            byte cver = r.ReadByte();
            contacts.Add(new KadContact(cid, ip, udp, ctcp, cver));
        }
        return new(sender, contacts);
    }
}

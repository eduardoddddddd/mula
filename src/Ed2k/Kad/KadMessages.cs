using System.Net;

namespace Mula.Ed2k.Kad;

/// <summary>Datos que manda un nodo en HELLO_REQ/HELLO_RES (CKademliaUDPListener::SendMyDetails y AddContact2).</summary>
public sealed record KadHello(UInt128 Id, ushort TcpPort, byte Version, IReadOnlyList<KadTag> Tags)
{
    private ulong Options => Tags.FirstOrDefault(t => t.Name == KadTagName.KadMiscOptions)?.Int ?? 0;
    public bool UdpFirewalled => (Options & 0x01) != 0;
    public bool TcpFirewalled => (Options & 0x02) != 0;
    public bool WantsAck => (Options & 0x04) != 0 && Version >= 8;
    public ushort? InternalUdpPort => Tags.FirstOrDefault(t => t.Name == KadTagName.SourceUdpPort)?.Int is { } p and > 0 ? (ushort)p : null;

    public byte[] Encode() => KadWire.Build(w =>
    {
        w.WriteKadId(Id);
        w.Write(TcpPort);
        w.Write(Version);
        KadTag.WriteList(w, Tags);
    });

    public static KadHello Parse(byte[] payload) => KadWire.Parse(payload, r =>
    {
        var id = r.ReadKadId();
        ushort tcp = r.ReadUInt16();
        byte version = r.ReadByte();
        if (version == 0) throw new InvalidDataException("HELLO con versión Kad 0.");
        return new KadHello(id, tcp, version, KadTag.ReadList(r));
    });

    /// <summary>Nuestro HELLO: si estamos detrás de un cortafuegos lo decimos, para que no nos metan en sus tablas.</summary>
    public static KadHello Mine(UInt128 id, ushort tcpPort, bool udpFirewalled, bool tcpFirewalled) =>
        new(id, tcpPort, KadOp.Version, udpFirewalled || tcpFirewalled
            ? [KadTag.Integer(KadTagName.KadMiscOptions, (ulong)((tcpFirewalled ? 2 : 0) | (udpFirewalled ? 1 : 0)))]
            : []);
}

/// <summary>KADEMLIA2_REQ: tipo (contactos pedidos), objetivo y el ID del receptor (si no es el suyo, no contesta).</summary>
public sealed record KadFindRequest(byte Type, UInt128 Target, UInt128 Receiver)
{
    public const byte FindNode = 0x0B, FindValue = 0x02, Store = 0x04;

    public byte[] Encode() => KadWire.Build(w => { w.Write(Type); w.WriteKadId(Target); w.WriteKadId(Receiver); });

    public static KadFindRequest Parse(byte[] payload) => KadWire.Parse(payload, r =>
    {
        byte type = (byte)(r.ReadByte() & 0x1F);
        if (type == 0) throw new InvalidDataException("KADEMLIA2_REQ de tipo 0.");
        return new KadFindRequest(type, r.ReadKadId(), r.ReadKadId());
    });
}

/// <summary>KADEMLIA2_RES: objetivo y hasta 32 contactos de 25 bytes.</summary>
public sealed record KadFindResponse(UInt128 Target, IReadOnlyList<KadContact> Contacts)
{
    public byte[] Encode() => KadWire.Build(w =>
    {
        w.WriteKadId(Target);
        w.Write(checked((byte)Contacts.Count));
        foreach (var c in Contacts) KadWire.WriteContact(w, c);
    });

    public static KadFindResponse Parse(byte[] payload) => KadWire.Parse(payload, r =>
    {
        var target = r.ReadKadId();
        int count = r.ReadByte();
        if (payload.Length != 17 + 25 * count) throw new InvalidDataException("KADEMLIA2_RES con tamaño incoherente.");
        var list = new List<KadContact>(count);
        for (int i = 0; i < count; i++) list.Add(KadWire.ReadContact(r));
        return new KadFindResponse(target, list);
    });
}

public static class KadWire
{
    public static byte[] Build(Action<BinaryWriter> write)
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms)) write(w);
        return ms.ToArray();
    }

    public static T Parse<T>(byte[] payload, Func<BinaryReader, T> read)
    {
        using var r = new BinaryReader(new MemoryStream(payload, writable: false));
        try { return read(r); }
        catch (EndOfStreamException) { throw new InvalidDataException("Paquete Kad truncado."); }
    }

    public static void WriteContact(BinaryWriter w, KadContact c)
    {
        w.WriteKadId(c.Id);
        w.WriteKadIp(c.Address);
        w.Write(c.UdpPort);
        w.Write(c.TcpPort);
        w.Write(c.Version);
    }

    public static KadContact ReadContact(BinaryReader r) =>
        new(r.ReadKadId(), r.ReadKadIp(), r.ReadUInt16(), r.ReadUInt16(), r.ReadByte());

    public static byte[] Pong(ushort seenPort) => Build(w => w.Write(seenPort));

    public static IPEndPoint V4(IPEndPoint ep) => new(ep.Address.MapToIPv4(), ep.Port);
}

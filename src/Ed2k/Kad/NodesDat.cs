namespace Mula.Ed2k.Kad;

/// <summary>Lector de nodes.dat (versiones 1-3 y la edición de bootstrap), según CRoutingZone::ReadFile de aMule.</summary>
public static class NodesDat
{
    public sealed record Contents(uint Version, bool BootstrapEdition, IReadOnlyList<KadContact> Contacts);

    public static Contents Read(string path) => Read(File.ReadAllBytes(path));

    public static Contents Read(byte[] data)
    {
        using var r = new BinaryReader(new MemoryStream(data, writable: false));
        long Left() => r.BaseStream.Length - r.BaseStream.Position;
        uint count = r.ReadUInt32();
        if (count != 0) throw new InvalidDataException("nodes.dat versión 0: demasiado antiguo, aMule tampoco lo lee.");
        if (Left() < 4) return new(0, false, []);
        uint version = r.ReadUInt32();
        if (version == 3 && Left() >= 4)
        {
            long mark = r.BaseStream.Position;
            if (r.ReadUInt32() == 1)
            {
                count = r.ReadUInt32();
                if ((long)count * 25 != Left()) throw new InvalidDataException("nodes.dat de bootstrap con tamaño incoherente.");
                return new(version, true, ReadEntries(r, count, withKey: false));
            }
            r.BaseStream.Position = mark;
        }
        if (version is < 1 or > 3) throw new InvalidDataException($"Versión de nodes.dat desconocida: {version}.");
        count = r.ReadUInt32();
        bool withKey = version >= 2;
        if ((long)count * (withKey ? 34 : 25) > Left()) throw new InvalidDataException("nodes.dat truncado.");
        return new(version, false, ReadEntries(r, count, withKey));
    }

    /// <summary>Escribe un nodes.dat versión 2, el que genera aMule (con clave UDP y marca de verificado).</summary>
    public static void Write(string path, IEnumerable<KadContact> contacts)
    {
        var list = contacts.Where(c => c.Version > 1).ToList();
        string temp = path + ".tmp";
        using (var w = new BinaryWriter(File.Create(temp)))
        {
            w.Write(0u);
            w.Write(2u);
            w.Write((uint)list.Count);
            foreach (var c in list)
            {
                KadWire.WriteContact(w, c);
                w.Write(c.UdpKey);
                w.Write((byte)(c.Verified ? 1 : 0));
            }
        }
        File.Move(temp, path, overwrite: true);
    }

    private static List<KadContact> ReadEntries(BinaryReader r, uint count, bool withKey)
    {
        var list = new List<KadContact>((int)count);
        for (uint i = 0; i < count; i++)
        {
            var id = r.ReadKadId();
            var ip = r.ReadKadIp();
            ushort udp = r.ReadUInt16();
            ushort tcp = r.ReadUInt16();
            byte version = r.ReadByte();
            ulong key = 0;
            bool verified = false;
            if (withKey)
            {
                key = r.ReadUInt64(); // CKadUDPKey: clave (uint32) + IP para la que vale (uint32)
                verified = r.ReadByte() != 0;
            }
            list.Add(new KadContact(id, ip, udp, tcp, version, key, verified));
        }
        return list;
    }
}

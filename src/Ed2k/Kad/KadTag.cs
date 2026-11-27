using System.Text;

namespace Mula.Ed2k.Kad;

/// <summary>
/// Etiqueta Kad (CFileDataIO::ReadTag/WriteTag de aMule): tipo (uint8), nombre (uint16 + bytes Latin-1) y valor.
/// Los enteros se escriben con el tipo más pequeño que quepa, como CTagVarInt.
/// </summary>
public sealed record KadTag(string Name, object Value)
{
    public const byte TypeHash16 = 0x01, TypeString = 0x02, TypeUInt32 = 0x03, TypeFloat32 = 0x04,
        TypeUInt16 = 0x08, TypeUInt8 = 0x09, TypeBsob = 0x0A, TypeUInt64 = 0x0B;

    private static readonly Encoding Latin1 = Encoding.Latin1;

    public ulong? Int => Value as ulong?;
    public string? Text => Value as string;

    public static KadTag Integer(string name, ulong value) => new(name, value);

    public static KadTag Read(BinaryReader r)
    {
        byte type = r.ReadByte();
        string name = Latin1.GetString(r.ReadBytes(r.ReadUInt16()));
        object value = type switch
        {
            TypeHash16 => r.ReadBytes(16),
            TypeString => Encoding.UTF8.GetString(r.ReadBytes(r.ReadUInt16())),
            TypeUInt64 => r.ReadUInt64(),
            TypeUInt32 => (ulong)r.ReadUInt32(),
            TypeUInt16 => (ulong)r.ReadUInt16(),
            TypeUInt8 => (ulong)r.ReadByte(),
            TypeFloat32 => r.ReadSingle(),
            TypeBsob => r.ReadBytes(r.ReadByte()),
            // aMule incluye aquí el nombre recibido; no lo hacemos para no meter bytes ajenos en los mensajes.
            _ => throw new InvalidDataException($"Tipo de etiqueta Kad no válido: 0x{type:X2}."),
        };
        return new KadTag(name, value);
    }

    public void Write(BinaryWriter w)
    {
        byte[] name = Latin1.GetBytes(Name);
        switch (Value)
        {
            case ulong n:
                byte type = n <= byte.MaxValue ? TypeUInt8 : n <= ushort.MaxValue ? TypeUInt16 : n <= uint.MaxValue ? TypeUInt32 : TypeUInt64;
                Head(type);
                if (type == TypeUInt8) w.Write((byte)n);
                else if (type == TypeUInt16) w.Write((ushort)n);
                else if (type == TypeUInt32) w.Write((uint)n);
                else w.Write(n);
                break;
            case string s:
                Head(TypeString);
                var bytes = Encoding.UTF8.GetBytes(s);
                w.Write(checked((ushort)bytes.Length));
                w.Write(bytes);
                break;
            case byte[] { Length: 16 } hash:
                Head(TypeHash16);
                w.Write(hash);
                break;
            case float f:
                Head(TypeFloat32);
                w.Write(f);
                break;
            default:
                throw new NotSupportedException($"No sé escribir una etiqueta Kad de tipo {Value.GetType().Name}.");
        }

        void Head(byte t)
        {
            w.Write(t);
            w.Write(checked((ushort)name.Length));
            w.Write(name);
        }
    }

    public static List<KadTag> ReadList(BinaryReader r)
    {
        int count = r.ReadByte();
        var list = new List<KadTag>(count);
        for (int i = 0; i < count; i++) list.Add(Read(r));
        return list;
    }

    public static void WriteList(BinaryWriter w, IReadOnlyList<KadTag> tags)
    {
        w.Write(checked((byte)tags.Count));
        foreach (var t in tags) t.Write(w);
    }
}

/// <summary>Nombres de etiqueta de un byte (include/tags/FileTags.h).</summary>
public static class KadTagName
{
    public const string KadMiscOptions = "ò"; // bit 0: UDP con cortafuegos, bit 1: TCP con cortafuegos, bit 2: pide HELLO_RES_ACK
    public const string SourceUdpPort = "ü";
}

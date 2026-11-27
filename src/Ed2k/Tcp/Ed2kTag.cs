using System.Text;

namespace Mula.Ed2k.Tcp;

/// <summary>
/// Etiqueta eD2k (CTag de aMule). Al leer acepta el formato compacto (tipo | 0x80 + ID de un byte) y las cadenas
/// cortas STR1..STR16. Al escribir usa el formato clásico: tipo, uint16 = 1, ID y valor (entero de 32 bits como CTagVarInt forzado).
/// </summary>
public sealed record Ed2kTag(byte Id, string? Name, object Value)
{
    private const byte Hash16 = 0x01, Str = 0x02, U32 = 0x03, F32 = 0x04, Bool = 0x05, BoolArray = 0x06, Blob = 0x07,
        U16 = 0x08, U8 = 0x09, Bsob = 0x0A, U64 = 0x0B, Str1 = 0x11, Str16 = 0x20;

    public ulong? Int => Value as ulong?;
    public string? Text => Value as string;

    public static Ed2kTag Integer(byte id, uint value) => new(id, null, (ulong)value);
    public static Ed2kTag String(byte id, string value) => new(id, null, value);

    public static Ed2kTag Read(BinaryReader r)
    {
        byte type = r.ReadByte();
        byte id = 0;
        string? name = null;
        if ((type & 0x80) != 0)
        {
            type &= 0x7F;
            id = r.ReadByte();
        }
        else
        {
            int length = r.ReadUInt16();
            if (length == 1) id = r.ReadByte();
            else name = Encoding.Latin1.GetString(r.ReadBytes(length));
        }
        object value = type switch
        {
            Str => Utf8(r.ReadBytes(r.ReadUInt16())),
            U32 => (ulong)r.ReadUInt32(),
            U64 => r.ReadUInt64(),
            U16 => (ulong)r.ReadUInt16(),
            U8 => (ulong)r.ReadByte(),
            F32 => r.ReadSingle(),
            Hash16 => r.ReadBytes(16),
            Bool => r.ReadByte() != 0,
            BoolArray => r.ReadBytes(r.ReadUInt16() / 8 + 1),
            Blob => r.ReadBytes(checked((int)r.ReadUInt32())),
            Bsob => r.ReadBytes(r.ReadByte()),
            >= Str1 and <= Str16 => Utf8(r.ReadBytes(type - Str1 + 1)),
            _ => throw new InvalidDataException($"Tipo de etiqueta eD2k desconocido: 0x{type:X2}."),
        };
        return new Ed2kTag(id, name, value);
    }

    // aMule acepta cadenas que no son UTF-8 (las trata como Latin-1); hacemos lo mismo.
    private static string Utf8(byte[] bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
    }

    public void Write(BinaryWriter w)
    {
        if (Name is not null) throw new NotSupportedException("Solo se escriben etiquetas con ID numérico.");
        switch (Value)
        {
            case ulong n when n <= uint.MaxValue:
                Head(U32); w.Write((uint)n); break;
            case ulong n:
                Head(U64); w.Write(n); break;
            case string s:
                Head(Str);
                var bytes = Encoding.UTF8.GetBytes(s);
                w.Write(checked((ushort)bytes.Length));
                w.Write(bytes);
                break;
            default:
                throw new NotSupportedException($"No sé escribir una etiqueta eD2k de tipo {Value.GetType().Name}.");
        }

        void Head(byte type)
        {
            w.Write(type);
            w.Write((ushort)1);
            w.Write(Id);
        }
    }
}

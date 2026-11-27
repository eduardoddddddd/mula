using System.Net;

namespace Mula.Ed2k.Kad;

/// <summary>Lectura y escritura con el formato de aMule: todo little-endian.</summary>
public static class KadIo
{
    // CFileDataIO::WriteUInt128: cuatro uint32 LE, de la palabra más significativa a la menos.
    public static UInt128 ReadKadId(this BinaryReader r)
    {
        UInt128 v = 0;
        for (int i = 0; i < 4; i++) v = (v << 32) | r.ReadUInt32();
        return v;
    }

    public static void WriteKadId(this BinaryWriter w, UInt128 id)
    {
        for (int i = 3; i >= 0; i--) w.Write((uint)(id >> (32 * i)));
    }

    // Las IP de Kad son uint32 en orden de host: a.b.c.d = a<<24 | b<<16 | c<<8 | d (KadIPToString).
    public static IPAddress ReadKadIp(this BinaryReader r) => KadIpToAddress(r.ReadUInt32());

    public static void WriteKadIp(this BinaryWriter w, IPAddress ip) => w.Write(AddressToKadIp(ip));

    public static IPAddress KadIpToAddress(uint ip) =>
        new([(byte)(ip >> 24), (byte)(ip >> 16), (byte)(ip >> 8), (byte)ip]);

    public static uint AddressToKadIp(IPAddress ip)
    {
        var b = ip.MapToIPv4().GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    /// <summary>Hash MD4 (16 bytes) → ID Kad: los bytes se leen como entero big-endian (CUInt128::SetValueBE).</summary>
    public static UInt128 FromHash(ReadOnlySpan<byte> hash) => System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(hash);

    /// <summary>ID Kad → hash MD4 (CUInt128::ToByteArray).</summary>
    public static byte[] ToHash(UInt128 id)
    {
        var hash = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt128BigEndian(hash, id);
        return hash;
    }

    public static string IdHex(UInt128 id) => ((ulong)(id >> 64)).ToString("X16") + ((ulong)id).ToString("X16");

    public static UInt128 RandomId()
    {
        Span<byte> b = stackalloc byte[16];
        System.Security.Cryptography.RandomNumberGenerator.Fill(b);
        return new UInt128(BitConverter.ToUInt64(b), BitConverter.ToUInt64(b[8..]));
    }
}

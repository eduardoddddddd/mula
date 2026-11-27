using System.Buffers.Binary;
using System.Numerics;

namespace Mula.Ed2k;

/// <summary>MD4 (RFC 1320). .NET no lo trae y eD2k lo usa para todo: hashes de archivo, de partes y de usuario.</summary>
public sealed class Md4
{
    public const int HashSize = 16;

    private uint a = 0x67452301, b = 0xefcdab89, c = 0x98badcfe, d = 0x10325476;
    private readonly byte[] buffer = new byte[64];
    private int buffered;
    private ulong length;
    private bool finished;

    public static byte[] Hash(ReadOnlySpan<byte> data)
    {
        var md4 = new Md4();
        md4.Append(data);
        return md4.Finish();
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        if (finished) throw new InvalidOperationException("Este MD4 ya se cerró.");
        length += (ulong)data.Length;
        if (buffered > 0)
        {
            int take = Math.Min(64 - buffered, data.Length);
            data[..take].CopyTo(buffer.AsSpan(buffered));
            buffered += take;
            data = data[take..];
            if (buffered < 64) return;
            Block(buffer);
            buffered = 0;
        }
        while (data.Length >= 64)
        {
            Block(data[..64]);
            data = data[64..];
        }
        data.CopyTo(buffer);
        buffered = data.Length;
    }

    public byte[] Finish()
    {
        ulong bits = length * 8;
        Span<byte> tail = stackalloc byte[72];
        tail.Clear();
        tail[0] = 0x80;
        int padding = (buffered < 56 ? 56 : 120) - buffered;
        Append(tail[..padding]);
        BinaryPrimitives.WriteUInt64LittleEndian(tail, bits);
        Append(tail[..8]);
        finished = true;

        var hash = new byte[HashSize];
        BinaryPrimitives.WriteUInt32LittleEndian(hash, a);
        BinaryPrimitives.WriteUInt32LittleEndian(hash.AsSpan(4), b);
        BinaryPrimitives.WriteUInt32LittleEndian(hash.AsSpan(8), c);
        BinaryPrimitives.WriteUInt32LittleEndian(hash.AsSpan(12), d);
        return hash;
    }

    private static uint F(uint x, uint y, uint z) => (x & y) | (~x & z);
    private static uint G(uint x, uint y, uint z) => (x & y) | (x & z) | (y & z);
    private static uint H(uint x, uint y, uint z) => x ^ y ^ z;
    private static uint Rot(uint v, int s) => BitOperations.RotateLeft(v, s);

    private void Block(ReadOnlySpan<byte> block)
    {
        Span<uint> x = stackalloc uint[16];
        for (int i = 0; i < 16; i++) x[i] = BinaryPrimitives.ReadUInt32LittleEndian(block[(i * 4)..]);
        uint aa = a, bb = b, cc = c, dd = d;

        for (int i = 0; i < 16; i += 4)
        {
            aa = Rot(aa + F(bb, cc, dd) + x[i], 3);
            dd = Rot(dd + F(aa, bb, cc) + x[i + 1], 7);
            cc = Rot(cc + F(dd, aa, bb) + x[i + 2], 11);
            bb = Rot(bb + F(cc, dd, aa) + x[i + 3], 19);
        }
        for (int i = 0; i < 4; i++)
        {
            aa = Rot(aa + G(bb, cc, dd) + x[i] + 0x5A827999, 3);
            dd = Rot(dd + G(aa, bb, cc) + x[i + 4] + 0x5A827999, 5);
            cc = Rot(cc + G(dd, aa, bb) + x[i + 8] + 0x5A827999, 9);
            bb = Rot(bb + G(cc, dd, aa) + x[i + 12] + 0x5A827999, 13);
        }
        foreach (int i in (ReadOnlySpan<int>)[0, 2, 1, 3])
        {
            aa = Rot(aa + H(bb, cc, dd) + x[i] + 0x6ED9EBA1, 3);
            dd = Rot(dd + H(aa, bb, cc) + x[i + 8] + 0x6ED9EBA1, 9);
            cc = Rot(cc + H(dd, aa, bb) + x[i + 4] + 0x6ED9EBA1, 11);
            bb = Rot(bb + H(cc, dd, aa) + x[i + 12] + 0x6ED9EBA1, 15);
        }
        a += aa; b += bb; c += cc; d += dd;
    }
}

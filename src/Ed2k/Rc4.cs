namespace Mula.Ed2k;

/// <summary>RC4 tal como lo usa aMule (RC4Encrypt.cpp). En TCP se descartan los primeros 1024 bytes del flujo; en UDP no.</summary>
public sealed class Rc4
{
    private readonly byte[] s = new byte[256];
    private byte x, y;

    public Rc4(ReadOnlySpan<byte> key, bool discard1024 = false)
    {
        for (int i = 0; i < 256; i++) s[i] = (byte)i;
        byte j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (byte)(j + s[i] + key[i % key.Length]);
            (s[i], s[j]) = (s[j], s[i]);
        }
        if (discard1024) Skip(1024);
    }

    private byte Next()
    {
        x++;
        y = (byte)(y + s[x]);
        (s[x], s[y]) = (s[y], s[x]);
        return s[(byte)(s[x] + s[y])];
    }

    public void Apply(ReadOnlySpan<byte> input, Span<byte> output)
    {
        for (int i = 0; i < input.Length; i++) output[i] = (byte)(input[i] ^ Next());
    }

    public void Apply(Span<byte> data) => Apply(data, data);

    public void Skip(int count)
    {
        for (int i = 0; i < count; i++) Next();
    }
}

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Mula.Ed2k.Kad;

/// <summary>
/// Ofuscación UDP de Kad (EncryptedDatagramSocket.cpp de aMule). Cabecera:
/// <c>marcador(1) parteAleatoria(2) | RC4: magia(4) relleno(1) [relleno] claveReceptor(4) claveEmisor(4) paquete</c>.
/// Clave RC4 = MD5(ID Kad del receptor (16) + parteAleatoria (2)), sin descartar los primeros 1024 bytes.
/// </summary>
public static class KadCrypt
{
    public const uint MagicSyncClient = 0x395F2EC1;
    private const int HeaderWithoutPadding = 8;

    public sealed record Decrypted(byte[] Packet, uint ReceiverVerifyKey, uint SenderVerifyKey);

    public static bool LooksPlain(byte first) => first is 0xC5 or KadOp.PackedHeader or KadOp.Header or 0xA3 or 0xB2 or 0xD4;

    /// <summary>Intenta descifrar un datagrama dirigido a nuestro ID. Null si no era para nosotros o no es Kad cifrado.</summary>
    public static Decrypted? TryDecrypt(ReadOnlySpan<byte> datagram, UInt128 myId)
    {
        if (datagram.Length <= HeaderWithoutPadding || LooksPlain(datagram[0])) return null;
        var rc4 = new Rc4(Key(myId, datagram.Slice(1, 2)));
        Span<byte> head = stackalloc byte[5];
        rc4.Apply(datagram.Slice(3, 5), head);
        if (BinaryPrimitives.ReadUInt32LittleEndian(head) != MagicSyncClient) return null;
        int pad = head[4];
        int rest = datagram.Length - HeaderWithoutPadding - pad;
        if (rest <= 8) return null; // en Kad faltarían las claves de verificación
        rc4.Skip(pad);
        var body = new byte[rest];
        rc4.Apply(datagram[(HeaderWithoutPadding + pad)..], body);
        return new Decrypted(body[8..], BinaryPrimitives.ReadUInt32LittleEndian(body), BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4)));
    }

    /// <summary>Cifra un paquete Kad completo (con cabecera E4/E5) para el nodo <paramref name="receiverId"/>.</summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> packet, UInt128 receiverId, uint receiverVerifyKey, uint senderVerifyKey)
    {
        var output = new byte[packet.Length + HeaderWithoutPadding + 8];
        Span<byte> random = stackalloc byte[3];
        do
        {
            RandomNumberGenerator.Fill(random);
            random[0] &= 0xFC; // bit 0 = 0: Kad; bit 1 = 0: clave por ID de nodo
        } while (LooksPlain(random[0]));
        random.CopyTo(output);
        var rc4 = new Rc4(Key(receiverId, random[1..3]));
        Span<byte> plain = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32LittleEndian(plain, MagicSyncClient);
        plain[4] = 0; // sin relleno, como aMule
        BinaryPrimitives.WriteUInt32LittleEndian(plain[5..], receiverVerifyKey);
        BinaryPrimitives.WriteUInt32LittleEndian(plain[9..], senderVerifyKey);
        rc4.Apply(plain, output.AsSpan(3, 13));
        rc4.Apply(packet, output.AsSpan(16));
        return output;
    }

    private static byte[] Key(UInt128 id, ReadOnlySpan<byte> randomPart)
    {
        Span<byte> data = stackalloc byte[18];
        var idBytes = KadWire.Build(w => w.WriteKadId(id)); // StoreCryptValue = mismo orden que WriteUInt128
        idBytes.CopyTo(data);
        randomPart.CopyTo(data[16..]);
        return MD5.HashData(data);
    }

    private sealed class Rc4
    {
        private readonly byte[] s = new byte[256];
        private byte x, y;

        public Rc4(byte[] key)
        {
            for (int i = 0; i < 256; i++) s[i] = (byte)i;
            byte j = 0;
            for (int i = 0; i < 256; i++)
            {
                j = (byte)(j + s[i] + key[i % key.Length]);
                (s[i], s[j]) = (s[j], s[i]);
            }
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

        public void Skip(int count)
        {
            for (int i = 0; i < count; i++) Next();
        }
    }
}

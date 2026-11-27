using System.Net;

namespace Mula.Ed2k.Kad;

public sealed record KadContact(UInt128 Id, IPAddress Address, ushort UdpPort, ushort TcpPort, byte Version, ulong UdpKey = 0, bool Verified = false)
{
    public IPEndPoint UdpEndPoint => new(Address, UdpPort);

    /// <summary>Kad2 (versión &gt; 1) y una IP pública con puerto razonable, como IsGoodIPPort de aMule.</summary>
    public bool IsUsable => Version > 1 && UdpPort != 0 && IsPublic(Address) && !(UdpPort == 53 && Version <= 5);

    public static bool IsPublic(IPAddress ip)
    {
        var b = ip.MapToIPv4().GetAddressBytes();
        return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224
            || (b[0] == 100 && b[1] >= 64 && b[1] < 128)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && b[1] >= 16 && b[1] < 32)
            || (b[0] == 192 && b[1] == 168));
    }

    public override string ToString() => $"{Address}:{UdpPort} v{Version} {KadIo.IdHex(Id)}";
}

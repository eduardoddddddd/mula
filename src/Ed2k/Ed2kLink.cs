using System.Globalization;
using System.Net;

namespace Mula.Ed2k;

/// <summary>Enlace <c>ed2k://|file|nombre|tamaño|hash|…|/</c>, con fuentes opcionales <c>/|sources,ip:puerto,…|/</c>.</summary>
public sealed record Ed2kFileLink(string Name, long Size, byte[] Hash, string? AichHash = null, IReadOnlyList<IPEndPoint>? Sources = null)
{
    public string HashHex => Convert.ToHexString(Hash);

    public override string ToString()
    {
        var text = $"ed2k://|file|{Uri.EscapeDataString(Name)}|{Size.ToString(CultureInfo.InvariantCulture)}|{HashHex}|";
        if (AichHash is not null) text += $"h={AichHash}|";
        text += "/";
        if (Sources is { Count: > 0 }) text += "|sources," + string.Join(",", Sources.Select(s => $"{s.Address}:{s.Port}")) + "|/";
        return text;
    }
}

public sealed record Ed2kServerLink(string Host, ushort Port)
{
    public override string ToString() => $"ed2k://|server|{Host}|{Port}|/";
}

public static class Ed2kLink
{
    /// <summary>Devuelve un <see cref="Ed2kFileLink"/> o un <see cref="Ed2kServerLink"/>.</summary>
    public static object Parse(string link)
    {
        link = link.Trim();
        if (!link.StartsWith("ed2k://|", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("No es un enlace ed2k:// válido.");
        var fields = link["ed2k://|".Length..].Split('|');
        string kind = fields[0].ToLowerInvariant();
        switch (kind)
        {
            case "file":
            {
                if (fields.Length < 5) throw new FormatException("Al enlace de archivo le faltan campos (nombre, tamaño, hash).");
                string name = Uri.UnescapeDataString(fields[1]);
                if (name.Length == 0) throw new FormatException("El enlace no tiene nombre de archivo.");
                if (!long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out long size) || size <= 0)
                    throw new FormatException("Tamaño no válido en el enlace.");
                byte[] hash = ParseHash(fields[3]);
                string? aich = null;
                List<IPEndPoint>? sources = null;
                foreach (var extra in fields.Skip(4))
                {
                    if (extra.StartsWith("h=", StringComparison.OrdinalIgnoreCase)) aich = extra[2..];
                    else if (extra.StartsWith("sources,", StringComparison.OrdinalIgnoreCase))
                    {
                        sources = [];
                        foreach (var s in extra["sources,".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries))
                            if (IPEndPoint.TryParse(s, out var ep) && ep.Port != 0) sources.Add(ep);
                    }
                }
                return new Ed2kFileLink(name, size, hash, aich, sources);
            }
            case "server":
                if (fields.Length < 3 || !ushort.TryParse(fields[2], out ushort port) || port == 0)
                    throw new FormatException("Enlace de servidor no válido.");
                return new Ed2kServerLink(fields[1], port);
            default:
                throw new FormatException($"Tipo de enlace ed2k no soportado: {fields[0]}.");
        }
    }

    public static byte[] ParseHash(string hex)
    {
        if (hex.Length != 32) throw new FormatException("El hash ed2k debe tener 32 caracteres hexadecimales.");
        try { return Convert.FromHexString(hex); }
        catch (FormatException) { throw new FormatException("El hash ed2k no es hexadecimal."); }
    }
}

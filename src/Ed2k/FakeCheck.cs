using Mula.Ed2k.Kad;

namespace Mula.Ed2k;

/// <summary>
/// Escudo anti-fakes: heurísticas baratas para avisar (nunca para borrar nada).
/// <list type="bullet">
/// <item>Resultados de búsqueda: ejecutables camuflados, vídeos grandes que dicen durar segundos, muchas fuentes según un solo
/// nodo, o el mismo hash publicado con muchos nombres distintos.</item>
/// <item>Descargas: nombres que dan las fuentes distintos del esperado, y cabecera del archivo (bloque 0) que no cuadra con su
/// extensión.</item>
/// </list>
/// </summary>
public static class FakeCheck
{
    private static readonly HashSet<string> Executable = new(StringComparer.OrdinalIgnoreCase)
        { ".exe", ".scr", ".bat", ".cmd", ".com", ".pif", ".lnk", ".msi", ".vbs", ".js", ".jse", ".wsf", ".hta" };
    /// <summary>Estas no las usa nadie para compartir algo legítimo: siempre se marcan.</summary>
    private static readonly HashSet<string> AlwaysBad = new(StringComparer.OrdinalIgnoreCase) { ".scr", ".pif", ".lnk", ".com", ".vbs", ".jse", ".wsf", ".hta" };
    private static readonly HashSet<string> Media = new(StringComparer.OrdinalIgnoreCase)
        { ".avi", ".mkv", ".mp4", ".m4v", ".mov", ".wmv", ".mpg", ".mpeg", ".divx", ".ts", ".webm", ".mp3", ".flac", ".ogg", ".m4a", ".wav", ".pdf", ".epub", ".iso", ".zip", ".rar", ".7z", ".jpg", ".png" };
    private static readonly string[] MediaWords =
        ["1080p", "720p", "2160p", "4k", "dvdrip", "bdrip", "bluray", "webrip", "web-dl", "hdtv", "x264", "x265", "hevc", "xvid", "divx", "mp3", "flac", "temporada", "capitulo", "season", "episode", "castellano", "latino", "dual"];
    private static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase)
        { ".avi", ".mkv", ".mp4", ".m4v", ".mov", ".wmv", ".mpg", ".mpeg", ".divx", ".ts", ".webm", ".ogm" };

    /// <summary>Motivo por el que un resultado de búsqueda parece falso, o null.</summary>
    public static string? SuspiciousResult(string name, ulong size, IReadOnlyList<KadTag> tags, uint sources, int nodes, uint publishInfo)
    {
        string ext = Path.GetExtension(name);
        if (Executable.Contains(ext))
        {
            string inner = Path.GetExtension(Path.GetFileNameWithoutExtension(name));
            string lower = name.ToLowerInvariant();
            if (AlwaysBad.Contains(ext)) return $"extensión {ext.ToLowerInvariant()}: casi siempre es un virus";
            if (Media.Contains(inner)) return $"ejecutable camuflado ({inner.ToLowerInvariant()}{ext.ToLowerInvariant()})";
            if (MediaWords.FirstOrDefault(w => lower.Contains(w)) is { } word) return $"ejecutable ({ext.ToLowerInvariant()}) con nombre de película o música («{word}»)";
        }
        ulong length = tags.FirstOrDefault(t => t.Name == KadTagId.MediaLength)?.Int ?? 0;
        if (Video.Contains(ext) && size > 300 * 1048576UL && length is > 0 and < 300)
            return $"vídeo de {size / 1048576} MB que dice durar {length} s";
        if (sources >= 500 && nodes <= 1) return $"{sources} fuentes según un solo nodo";
        if (publishInfo >> 24 is var names and >= 10) return $"publicado con {names} nombres distintos";
        return null;
    }

    /// <summary>Firmas de la cabecera por extensión. Devuelve el motivo si no cuadra, o null (cuadra o no sabemos).</summary>
    public static string? MagicMismatch(string name, ReadOnlySpan<byte> head)
    {
        if (head.Length < 12) return null;
        string ext = Path.GetExtension(name).ToLowerInvariant();
        bool exe = head[0] == 'M' && head[1] == 'Z';
        bool? ok = ext switch
        {
            ".mkv" or ".webm" or ".mka" => head[..4].SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }),
            ".mp4" or ".m4v" or ".mov" or ".m4a" or ".3gp" => Ascii(head[4..8]) is "ftyp" or "moov" or "mdat" or "free" or "wide" or "skip",
            ".avi" or ".divx" => Ascii(head[..4]) == "RIFF" && Ascii(head[8..12]) == "AVI ",
            ".mp3" => Ascii(head[..3]) == "ID3" || (head[0] == 0xFF && (head[1] & 0xE0) == 0xE0),
            ".flac" => Ascii(head[..4]) == "fLaC" || Ascii(head[..3]) == "ID3",
            ".pdf" => Ascii(head[..4]) == "%PDF",
            ".zip" or ".epub" or ".cbz" or ".docx" or ".xlsx" or ".odt" or ".jar" or ".apk" => head[0] == 'P' && head[1] == 'K' && head[2] is 3 or 5 or 7,
            ".rar" or ".cbr" => Ascii(head[..4]) == "Rar!",
            ".7z" => head[..6].SequenceEqual(new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }),
            ".ogg" or ".ogm" or ".opus" => Ascii(head[..4]) == "OggS",
            _ => null,
        };
        if (ok is not false) return null;
        return exe ? $"dice ser {ext} pero es un ejecutable de Windows (empieza por MZ)" : $"la cabecera no es la de un {ext}";
    }

    /// <summary>Si la mayoría de los nombres que dan las fuentes no se parece al esperado (al menos 3 nombres), el motivo.</summary>
    public static string? NameMismatch(string expected, IReadOnlyCollection<string> reported)
    {
        if (reported.Count < 3) return null;
        var mine = Words(expected);
        int differ = reported.Count(n => !Similar(mine, Words(n)));
        if (differ * 2 <= reported.Count) return null;
        var sample = reported.Where(n => !Similar(mine, Words(n))).GroupBy(n => n).OrderByDescending(g => g.Count()).First().Key;
        return $"{differ} de {reported.Count} fuentes lo llaman distinto (p. ej. «{sample}»)";
    }

    private static HashSet<string> Words(string name) => KadKeyword.Words(Path.GetFileNameWithoutExtension(name)).ToHashSet();

    /// <summary>Se parecen si comparten al menos la mitad de las palabras del más corto (o los dos son iguales sin palabras).</summary>
    private static bool Similar(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return a.Count == b.Count;
        int shared = a.Count(b.Contains);
        return shared * 2 >= Math.Min(a.Count, b.Count);
    }

    private static string Ascii(ReadOnlySpan<byte> bytes) => System.Text.Encoding.ASCII.GetString(bytes);
}

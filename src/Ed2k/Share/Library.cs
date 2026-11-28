using System.Globalization;
using System.IO.Compression;

namespace Mula.Ed2k.Share;

/// <summary>Tamaños escritos a mano: «700m», «4g», «1.5G», «900k», «12345».</summary>
public static class SizeText
{
    public static long? Parse(string text)
    {
        text = text.Trim().ToLowerInvariant().Replace(',', '.');
        if (text.EndsWith('b')) text = text[..^1]; // «900kb», «4gb»
        if (text.Length == 0) return null;
        long unit = text[^1] switch { 'k' => 1L << 10, 'm' => 1L << 20, 'g' => 1L << 30, 't' => 1L << 40, _ => 1 };
        if (unit > 1) text = text[..^1];
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && n >= 0 ? (long)(n * unit) : null;
    }
}

/// <summary>
/// Filtro de /filtrar: palabras que deben aparecer, <c>!palabra</c> que no, <c>&gt;100m</c> tamaño mínimo y <c>&lt;4g</c> máximo.
/// Sin mayúsculas ni tildes que importen.
/// </summary>
public sealed record TextFilter(IReadOnlyList<string> Include, IReadOnlyList<string> Exclude, long? MinSize, long? MaxSize)
{
    public static TextFilter? Parse(string text)
    {
        List<string> include = [], exclude = [];
        long? min = null, max = null;
        foreach (var raw in text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.Length > 1 && raw[0] == '!') exclude.Add(Fold(raw[1..]));
            else if (raw.Length > 1 && raw[0] == '>' && SizeText.Parse(raw[1..]) is { } a) min = a;
            else if (raw.Length > 1 && raw[0] == '<' && SizeText.Parse(raw[1..]) is { } b) max = b;
            else include.Add(Fold(raw));
        }
        return include.Count + exclude.Count == 0 && min is null && max is null ? null : new(include, exclude, min, max);
    }

    public bool Matches(string name, long size)
    {
        if (MinSize is { } min && size < min) return false;
        if (MaxSize is { } max && size > max) return false;
        string folded = Fold(name);
        return Include.All(folded.Contains) && !Exclude.Any(folded.Contains);
    }

    /// <summary>Minúsculas y sin tildes: «Película» y «pelicula» son lo mismo.</summary>
    public static string Fold(string text)
    {
        var d = text.ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD);
        return new string(d.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
    }
}

/// <summary>Una búsqueda vigilada: cada pocas horas se repite en Kad y se añade sola lo que encaje.</summary>
public sealed record Watch(int Id, string Query, long? MinSize = null, long? MaxSize = null, string[]? Extensions = null)
{
    public DateTime LastRun { get; set; }
    public int LastFound { get; set; }
    /// <summary>Hashes ya añadidos alguna vez: no se vuelven a añadir aunque se cancelen.</summary>
    public List<string> Added { get; set; } = [];

    public bool Matches(string name, long size)
    {
        if (MinSize is { } min && size < min) return false;
        if (MaxSize is { } max && size > max) return false;
        if (Extensions is { Length: > 0 } exts && !exts.Any(e => name.EndsWith("." + e.TrimStart('.'), StringComparison.OrdinalIgnoreCase))) return false;
        string folded = TextFilter.Fold(name);
        return Kad.KadKeyword.Words(Query).All(w => folded.Contains(TextFilter.Fold(w)));
    }

    public string Describe() =>
        $"«{Query}»{(MinSize is { } a ? $" ≥{a / 1048576} MB" : "")}{(MaxSize is { } b ? $" ≤{b / 1048576} MB" : "")}{(Extensions is { Length: > 0 } e ? " ." + string.Join(" .", e) : "")}";
}

public enum MediaKind { Other, Video, Audio, Book, Rom }

/// <summary>Post-procesado al terminar: a qué carpeta va cada tipo y extracción segura de zips de solo audio.</summary>
public static class PostProcess
{
    private static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase) { ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".mpg", ".mpeg", ".divx", ".ts", ".webm", ".ogm", ".flv" };
    private static readonly HashSet<string> Audio = new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".flac", ".ogg", ".opus", ".m4a", ".aac", ".wav", ".wma", ".ape", ".alac", ".aiff", ".cue", ".m3u", ".nfo", ".jpg", ".jpeg", ".png", ".txt", ".log", ".sfv" };
    private static readonly HashSet<string> AudioOnly = new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".flac", ".ogg", ".opus", ".m4a", ".aac", ".wav", ".wma", ".ape", ".aiff" };
    private static readonly HashSet<string> Book = new(StringComparer.OrdinalIgnoreCase) { ".epub", ".pdf", ".mobi", ".azw", ".azw3", ".djvu", ".cbz", ".cbr", ".fb2" };
    private static readonly HashSet<string> Rom = new(StringComparer.OrdinalIgnoreCase)
        { ".nes", ".sfc", ".smc", ".gb", ".gbc", ".gba", ".n64", ".z64", ".v64", ".nds", ".3ds", ".md", ".gen", ".sms", ".gg", ".pce", ".a26", ".chd", ".cso", ".rvz", ".wbfs", ".xci", ".nsp" };

    public static MediaKind KindOf(string name)
    {
        string ext = Path.GetExtension(name);
        return Video.Contains(ext) ? MediaKind.Video : AudioOnly.Contains(ext) ? MediaKind.Audio : Book.Contains(ext) ? MediaKind.Book : Rom.Contains(ext) ? MediaKind.Rom : MediaKind.Other;
    }

    /// <summary>
    /// Si el zip solo lleva audio (y sus portadas, listas, .cue…), lo extrae en <paramref name="audioDir"/>/&lt;nombre&gt;/ y
    /// devuelve los archivos creados; si lleva otra cosa, null. Protegido contra rutas que se salen (zip-slip), contra
    /// zips enormes (más de 8 GiB descomprimidos o más de 2000 entradas) y sin sobrescribir nada.
    /// </summary>
    public static IReadOnlyList<string>? ExtractAudioZip(string zipPath, string audioDir)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var files = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
        if (files.Count == 0 || files.Count > 2000) return null;
        if (!files.Any(e => AudioOnly.Contains(Path.GetExtension(e.Name))) || files.Any(e => !Audio.Contains(Path.GetExtension(e.Name)))) return null;
        if (files.Sum(e => e.Length) > 8L << 30) return null;
        string target = Path.GetFullPath(Path.Combine(audioDir, Download.PartFile.Sanitize(Path.GetFileNameWithoutExtension(zipPath))));
        for (int n = 1; Directory.Exists(target); n++) target = Path.GetFullPath(Path.Combine(audioDir, $"{Download.PartFile.Sanitize(Path.GetFileNameWithoutExtension(zipPath))} ({n})"));
        string root = target.EndsWith(Path.DirectorySeparatorChar) ? target : target + Path.DirectorySeparatorChar;
        var created = new List<string>();
        foreach (var entry in files)
        {
            string path = Path.GetFullPath(Path.Combine(target, entry.FullName.Replace('\\', '/')));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"El zip intenta escribir fuera de su carpeta: {entry.FullName}");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path, overwrite: false);
            created.Add(path);
        }
        return created;
    }
}

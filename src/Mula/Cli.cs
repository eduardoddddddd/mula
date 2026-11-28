using System.Text.Json;
using AmuleModern.Amule;

namespace Mula;

/// <summary>
/// Órdenes de línea para scripts y bots. Con <c>--json</c>, estado, buscar y compartidos escriben JSON en stdout (y nada
/// más). La última búsqueda se guarda numerada para <c>mula bajar 1 3</c>; las descargas se numeran como en <c>mula estado</c>.
/// </summary>
static class Cli
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static string LastSearchPath => Path.Combine(Path.GetDirectoryName(SearchStore.DefaultPath())!, "ultima-busqueda.json");

    private sealed record Found(int N, string Name, ulong Size, ulong Sources, string Hash, string Link, string? Media, string? Warning, bool InLibrary);

    public static async Task<int?> RunAsync(Engine engine, List<string> rest, bool json)
    {
        switch (rest[0])
        {
            case "estado" or "status": return await StatusAsync(engine, json);
            case "buscar": return await SearchAsync(engine, string.Join(' ', rest.Skip(1)), json);
            case "bajar": return await DownloadAsync(engine, rest.Skip(1).ToList());
            case "compartidos": return await SharedAsync(engine, json);
            case "pausa" or "pausar": return await OnDownloadsAsync(engine, rest.Skip(1).ToList(), "pausa");
            case "reanudar": return await OnDownloadsAsync(engine, rest.Skip(1).ToList(), "reanudar");
            case "cancelar": return await OnDownloadsAsync(engine, rest.Skip(1).ToList(), "cancelar");
            case "limpiar": return await ClearAsync(engine);
            default: return null;
        }
    }

    private static async Task<EcClient?> ConnectAsync(Engine engine)
    {
        if (await engine.TryConnectAsync()) return engine.Client;
        Console.Error.WriteLine("Motor parado. Arráncalo con: mula iniciar");
        return null;
    }

    /// <summary>Mismo orden que la lista de <c>mula estado</c>: primero las que faltan, por nombre.</summary>
    private static async Task<List<DownloadItem>> NumberedDownloadsAsync(EcClient client) =>
        [.. (await client.GetDownloadsAsync()).OrderBy(d => d.IsComplete).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];

    private static async Task<int> StatusAsync(Engine engine, bool json)
    {
        if (await ConnectAsync(engine) is not { } client) return 1;
        var stats = await client.RequestAsync(new(0x0a, EcTag.Integer(4, 0)));
        var net = NetworkState.FromTag(stats.Find(5) ?? throw new InvalidDataException("Falta el estado de red."));
        var downloads = await NumberedDownloadsAsync(client);
        ulong down = stats.Find(0x201)?.Number ?? 0, up = stats.Find(0x200)?.Number ?? 0;
        string? summary = stats.Find(0x2F0)?.String;
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                engine = engine.DisplayName,
                kad = new { connected = net.KadConnected, running = net.KadRunning, highId = engine.IsOwn ? !net.KadFirewalled : (bool?)null },
                ed2k = engine.IsOwn ? null : new { connected = net.Connected, text = net.Ed2kText },
                downloadSpeed = down, uploadSpeed = up, summary,
                incoming = engine.IncomingPath, temp = engine.TempPath,
                downloads = downloads.Select((d, i) => new
                {
                    n = i + 1, name = d.Name, hash = d.Hash, size = d.Size, done = d.Done, progress = Math.Round(d.Progress, 2), speed = d.Speed,
                    state = d.StateText, stateCode = d.State, sources = d.Sources, parts = d.Detail.PartsTotal is null ? null : $"{d.Detail.PartsDone}/{d.Detail.PartsTotal}",
                    warning = d.Detail.Warning, error = d.Detail.ErrorText, preview = d.Detail.PreviewUrl, link = d.Detail.Link,
                }),
            }, Json));
            return 0;
        }
        Console.WriteLine(engine.IsOwn ? $"{engine.DisplayName} · Kad {net.KadIdText}" : $"aMule {engine.Version} · eD2k {net.Ed2kText}{(net.Connected && net.Server is { } s ? $" ({s.Name})" : "")} · Kad {net.KadText}");
        Console.WriteLine($"↓ {DownloadItem.FormatBytes(down)}/s  ↑ {DownloadItem.FormatBytes(up)}/s");
        if (summary is not null) Console.WriteLine(summary);
        Console.WriteLine($"Completas: {engine.IncomingPath}  ·  Temporales: {engine.TempPath}");
        for (int i = 0; i < downloads.Count; i++)
        {
            var d = downloads[i];
            string mark = d.Detail.Warning is not null ? " ⚠" : "";
            Console.WriteLine($"  {i + 1,3}  {d.ProgressText,8}  {d.SpeedText,11}  {d.StateText,-12} {TextWidth.Clean(d.Name)}{mark}");
        }
        return 0;
    }

    /// <summary>Busca en Kad mostrando el recuento en vivo (en stderr) y termina en cuanto el motor dice que ha acabado.</summary>
    private static async Task<int> SearchAsync(Engine engine, string query, bool json)
    {
        if (query.Length == 0) { Console.Error.WriteLine("Uso: mula buscar <texto> [--json]"); return 2; }
        if (await ConnectAsync(engine) is not { } client) return 1;
        await client.StartSearchAsync(query, kad: true);
        IReadOnlyList<SearchResult> found = [];
        bool live = !Console.IsErrorRedirected;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(1000);
            found = await client.GetSearchResultsAsync();
            if (live) Console.Error.Write($"\r  {found.Count} resultados… {clock.Elapsed.TotalSeconds:0} s ");
            if (client.LastSearchFinished == true && clock.Elapsed > TimeSpan.FromSeconds(2)) break;
            if (client.LastSearchFinished is null && clock.Elapsed > TimeSpan.FromSeconds(24)) break; // amuled no avisa
        }
        if (live) Console.Error.Write("\r" + new string(' ', 40) + "\r");
        var list = found.OrderByDescending(r => r.Sources).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select((r, i) => new Found(i + 1, r.Name, r.Size, r.Sources, r.Hash, $"ed2k://|file|{Uri.EscapeDataString(r.Name)}|{r.Size}|{r.Hash}|/", r.Media, r.Warning, r.InLibrary)).ToList();
        try { File.WriteAllText(LastSearchPath, JsonSerializer.Serialize(new { query, at = DateTime.UtcNow, results = list }, Json)); } catch (IOException) { }
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { query, count = list.Count, seconds = Math.Round(clock.Elapsed.TotalSeconds, 1), results = list }, Json));
            return list.Count > 0 ? 0 : 1;
        }
        foreach (var r in list.Take(50))
            Console.WriteLine($"  {r.N,3}  {r.Sources,4} fuentes  {DownloadItem.FormatBytes(r.Size),10}  {TextWidth.Clean(r.Name)}{(r.Warning is not null ? "  ⚠ " + r.Warning : r.InLibrary ? "  ✓ ya lo tienes" : "")}");
        Console.WriteLine($"{list.Count} resultados en {clock.Elapsed.TotalSeconds:0} s.{(list.Count > 0 ? " Descarga por número: mula bajar 1 3 …" : "")}");
        return list.Count > 0 ? 0 : 1;
    }

    private static async Task<int> DownloadAsync(Engine engine, List<string> args)
    {
        var numbers = args.Select(a => int.TryParse(a, out int n) ? n : -1).ToList();
        if (numbers.Count == 0 || numbers.Any(n => n < 1)) { Console.Error.WriteLine("Uso: mula bajar <n> [n…]   (números de la última «mula buscar»)"); return 2; }
        if (!File.Exists(LastSearchPath)) { Console.Error.WriteLine("No hay ninguna búsqueda guardada: primero mula buscar <texto>."); return 2; }
        var saved = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(LastSearchPath));
        var results = saved.GetProperty("results").EnumerateArray().ToList();
        if (await ConnectAsync(engine) is not { } client) return 1;
        int ok = 0;
        foreach (int n in numbers)
        {
            if (n > results.Count) { Console.Error.WriteLine($"  {n}: no existe (la última búsqueda tiene {results.Count})."); continue; }
            var r = results[n - 1];
            var reply = await client.AddLinkAsync(r.GetProperty("Link").GetString()!);
            string text = reply.Find(0)?.String ?? "Añadido.";
            if (text.StartsWith("Añadido", StringComparison.Ordinal)) ok++;
            Console.WriteLine($"  {n}: {TextWidth.Clean(r.GetProperty("Name").GetString() ?? "")} → {text}{(r.TryGetProperty("Warning", out var w) && w.ValueKind == JsonValueKind.String ? "  ⚠ " + w.GetString() : "")}");
        }
        return ok == numbers.Count ? 0 : 3;
    }

    private static async Task<int> SharedAsync(Engine engine, bool json)
    {
        if (await ConnectAsync(engine) is not { } client) return 1;
        var shared = (await client.GetSharedFilesAsync()).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(shared.Select(s => new { name = s.Name, size = s.Size, hash = s.Hash, path = s.Path, link = s.Ed2kLink, requests = s.Requests, uploaded = s.Uploaded, queue = s.Queue }), Json));
            return 0;
        }
        foreach (var s in shared) Console.WriteLine($"  {s.SizeText,10}  {DownloadItem.FormatBytes(s.Uploaded),10} subidos  {TextWidth.Clean(s.Name)}");
        Console.WriteLine($"{shared.Count} compartidos.");
        return 0;
    }

    /// <summary>pausa / reanudar / cancelar por número de <c>mula estado</c>, por hash (o su principio, 6+ letras) o «todas».</summary>
    private static async Task<int> OnDownloadsAsync(Engine engine, List<string> args, string action)
    {
        if (args.Count == 0) { Console.Error.WriteLine($"Uso: mula {action} <n | hash | todas> […]   (números de mula estado)"); return 2; }
        if (await ConnectAsync(engine) is not { } client) return 1;
        var downloads = await NumberedDownloadsAsync(client);
        var chosen = new List<DownloadItem>();
        foreach (var a in args)
        {
            if (a is "todas" or "todo") chosen.AddRange(downloads.Where(d => !d.IsComplete));
            else if (int.TryParse(a, out int n) && n >= 1 && n <= downloads.Count) chosen.Add(downloads[n - 1]);
            else if (a.Length >= 6 && downloads.Where(d => d.Hash.StartsWith(a, StringComparison.OrdinalIgnoreCase)).ToList() is [var one]) chosen.Add(one);
            else { Console.Error.WriteLine($"  «{a}» no es ningún número de mula estado ni hash conocido."); return 2; }
        }
        var hashes = chosen.Where(d => !d.IsComplete).Select(d => d.Hash).Distinct().ToList();
        if (hashes.Count == 0) { Console.Error.WriteLine("Nada que hacer: están terminadas."); return 1; }
        if (action == "cancelar") await client.CancelDownloadsAsync(hashes);
        else await client.PauseAsync(hashes, action == "pausa");
        Console.WriteLine($"{hashes.Count} descarga(s) {(action == "pausa" ? "pausada(s)" : action == "reanudar" ? "reanudada(s)" : "cancelada(s)")}.");
        return 0;
    }

    private static async Task<int> ClearAsync(Engine engine)
    {
        if (await ConnectAsync(engine) is not { } client) return 1;
        var done = (await client.GetDownloadsAsync()).Where(d => d.IsComplete).ToList();
        if (done.Count > 0) await client.ClearCompletedAsync([.. done.Select(d => d.EcId)]);
        Console.WriteLine($"{done.Count} completada(s) quitadas de la lista (los archivos se quedan).");
        return 0;
    }
}

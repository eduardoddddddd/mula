using System.Text;
using AmuleModern.Amule;
using Mula;

Console.OutputEncoding = new UTF8Encoding(false);
string? profile = null, enginePath = null;
bool autoStart = false, useAmule = Environment.GetEnvironmentVariable("MULA_MOTOR") == "amule";
var rest = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--perfil" when i + 1 < args.Length: profile = args[++i]; break;
        case "--motor" when i + 1 < args.Length: enginePath = args[++i]; break;
        case "--iniciar": autoStart = true; break;
        case "--amule": useAmule = true; break;
        case "-c" when i + 1 < args.Length: profile = args[++i]; break;
        case "-h" or "--help" or "ayuda":
            Console.WriteLine("""
                mula: cliente eD2k/Kad de terminal, pensado para SSH. Lleva su propio motor (sin aMule).

                  mula                 abre la interfaz (ssh -t si la lanzas en una sola línea)
                  mula --iniciar       la abre y arranca el motor si está parado, sin preguntar
                  mula estado          red, velocidades y cola, en texto
                  mula add <ed2k://…>  añade uno o varios enlaces
                  mula iniciar         arranca el motor en segundo plano (sobrevive al SSH)
                  mula parar           para el motor (la cola queda guardada)
                  mula servicio        el motor en primer plano (lo usa «iniciar»)
                  mula kad …           laboratorio del cliente eD2k propio (mula kad para ver la ayuda)

                Perfil del motor: ~/.mula/motor (mula.conf, cola, temporales, nodes.dat). Opción: --perfil <carpeta>.
                --amule: usar el amuled de aMule Modern en vez del motor propio (con --motor <amuled.exe>).
                """);
            return 0;
        default: rest.Add(args[i]); break;
    }
}

if (rest.Count > 0 && rest[0] == "kad")
{
    try { return await KadLab.RunAsync(rest, profile); }
    catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
    {
        Console.Error.WriteLine("mula kad: " + ex.Message);
        return 1;
    }
}

if (rest.Count > 0 && rest[0] == "servicio")
{
    if (useAmule) { Console.Error.WriteLine("mula servicio es el motor propio; no se combina con --amule."); return 2; }
    return await OwnEngine.RunAsync(Path.GetFullPath(profile ?? OwnProfile.DefaultRoot));
}

using var engine = useAmule ? Engine.Locate(profile, enginePath) : Engine.LocateOwn(profile);
try
{
    if (rest.Count == 0)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            Console.Error.WriteLine("mula necesita una terminal interactiva. Por SSH en una línea: ssh -t <host> mula");
            return 2;
        }
        await new App(engine, autoStart).RunAsync();
        return 0;
    }
    switch (rest[0])
    {
        case "iniciar":
            if (await engine.TryConnectAsync()) { Console.WriteLine($"El motor ya está en marcha ({engine.DisplayName})."); return 0; }
            await engine.StartAsync();
            Console.WriteLine($"Motor en marcha ({engine.DisplayName}, EC 127.0.0.1:{engine.Port}).");
            return 0;
        case "parar":
            if (!await engine.TryConnectAsync()) { Console.WriteLine("El motor no está en marcha."); return 0; }
            engine.RememberSnapshots(await engine.Client!.GetServersAsync(), await engine.Client.GetDownloadsAsync());
            await engine.StopAsync();
            Console.WriteLine("Motor parado.");
            return 0;
        case "buscar":
        {
            string query = string.Join(' ', rest.Skip(1));
            if (query.Length == 0) { Console.Error.WriteLine("Uso: mula buscar <texto>"); return 2; }
            if (!await engine.TryConnectAsync()) { Console.Error.WriteLine("Motor parado. Arráncalo con: mula iniciar"); return 1; }
            await engine.Client!.StartSearchAsync(query, kad: true);
            IReadOnlyList<SearchResult> found = [];
            for (int i = 0; i < 12; i++)
            {
                await Task.Delay(2000);
                found = await engine.Client.GetSearchResultsAsync();
            }
            foreach (var r in found.OrderByDescending(r => r.Sources).Take(30))
                Console.WriteLine($"  {r.Sources,4} fuentes  {r.SizeText,10}  ed2k://|file|{Uri.EscapeDataString(r.Name)}|{r.Size}|{r.Hash}|/");
            Console.WriteLine($"{found.Count} resultados.");
            return found.Count > 0 ? 0 : 1;
        }
        case "estado" or "status":
        {
            if (!await engine.TryConnectAsync()) { Console.WriteLine("Motor parado. Arráncalo con: mula iniciar"); return 1; }
            var client = engine.Client!;
            var stats = await client.RequestAsync(new(0x0a, EcTag.Integer(4, 0)));
            var net = NetworkState.FromTag(stats.Find(5) ?? throw new InvalidDataException("Falta el estado de red."));
            Console.WriteLine(engine.IsOwn ? $"{engine.DisplayName} · Kad {net.KadIdText}" : $"aMule {engine.Version} · eD2k {net.Ed2kText}{(net.Connected && net.Server is { } s ? $" ({s.Name})" : "")} · Kad {net.KadText}");
            Console.WriteLine($"↓ {DownloadItem.FormatBytes(stats.Find(0x201)?.Number ?? 0)}/s  ↑ {DownloadItem.FormatBytes(stats.Find(0x200)?.Number ?? 0)}/s");
            if (stats.Find(0x2F0)?.String is { } summary) Console.WriteLine(summary);
            Console.WriteLine($"Completas: {engine.IncomingPath}  ·  Temporales: {engine.TempPath}");
            foreach (var d in (await client.GetDownloadsAsync()).OrderBy(d => d.IsComplete).ThenBy(d => d.Name))
                Console.WriteLine($"  {d.ProgressText,8}  {d.SpeedText,11}  {d.StateText,-12} {TextWidth.Clean(d.Name)}");
            return 0;
        }
        case "add" or "añadir":
        {
            var links = rest.Skip(1).Where(l => l.StartsWith("ed2k://", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (links.Length == 0) { Console.Error.WriteLine("Uso: mula add \"ed2k://|file|…|/\""); return 2; }
            if (!await engine.TryConnectAsync()) { Console.Error.WriteLine("Motor parado. Arráncalo con: mula iniciar"); return 1; }
            int added = 0;
            foreach (var link in links)
            {
                var reply = await engine.Client!.AddLinkAsync(link);
                string text = reply.Find(0)?.String ?? "Añadido.";
                if (text.StartsWith("Añadido", StringComparison.Ordinal)) added++;
                Console.WriteLine(links.Length > 1 ? $"{TextWidth.Clean(link)[..Math.Min(60, link.Length)]}…: {text}" : text);
            }
            return added == links.Length ? 0 : 3;
        }
        default:
            Console.Error.WriteLine($"Orden desconocida: {rest[0]}. Prueba mula --help");
            return 2;
    }
}
catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or EcCommandException or ArgumentException or TimeoutException or InvalidOperationException)
{
    Console.Error.WriteLine("mula: " + ex.Message);
    return 1;
}

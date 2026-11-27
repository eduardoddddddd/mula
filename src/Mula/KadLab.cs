using System.Diagnostics;
using Mula.Ed2k;
using Mula.Ed2k.Kad;

namespace Mula;

// Órdenes de laboratorio del cliente eD2k propio: hablan con la red sin pasar por amuled.
static class KadLab
{
    public const string Help = """
        Laboratorio del cliente eD2k propio (sin amuled):

          mula kad bootstrap [--nodes <nodes.dat>] [--n 30] [--espera 6] [--puerto 0]
                               pide contactos a nodos Kad reales (KADEMLIA2_BOOTSTRAP)
          mula kad bajar <ed2k://…> [--fuente ip:puerto[@hash]]… [--conexiones 8] [--sin-kad] [--dir <carpeta>]
                               descarga con varias fuentes (Kad + las dadas), reanudable con Ctrl+C
          mula kad cercanos [<id hex>] [--nodes <nodes.dat>] [--doble] [--guardar <nodes.dat>]
                               busca los nodos más cercanos a un ID (aleatorio si no se da);
                               --doble lo repite desde otro nodo para comprobar que convergen
          mula kad buscar <texto> [--espera 8] [--max 25] [--enlaces]
                               búsqueda por palabra clave en Kad (la más larga es la clave)
          mula kad fuentes <ed2k://…> [--espera 8]
                               quién tiene un archivo, según Kad
          mula kad nodes [<nodes.dat>]   resume un nodes.dat
          mula kad hash <archivo>        hash ed2k y enlace del archivo
          mula kad verificar [--n 4]     compara el hash propio con el de aMule en sus compartidos

        Sin --nodes usa el nodes.dat del perfil de aMule Modern.
        """;

    public static async Task<int> RunAsync(IReadOnlyList<string> args, string? profile)
    {
        string sub = args.Count > 1 ? args[1] : "";
        var opts = Options(args.Skip(2).ToList(), out var positional, out var sources);
        switch (sub)
        {
            case "hash":
                if (positional.Count == 0) { Console.Error.WriteLine("Uso: mula kad hash <archivo>"); return 2; }
                return await HashAsync(positional[0]);
            case "nodes":
            {
                var nodes = NodesDat.Read(NodesPath(positional.FirstOrDefault() ?? opts.GetValueOrDefault("nodes"), profile));
                Console.WriteLine($"nodes.dat versión {nodes.Version}{(nodes.BootstrapEdition ? " (bootstrap)" : "")}: {nodes.Contacts.Count} contactos, " +
                    $"{nodes.Contacts.Count(c => c.IsUsable)} utilizables, {nodes.Contacts.Count(c => c.Verified)} verificados.");
                foreach (var g in nodes.Contacts.GroupBy(c => c.Version).OrderBy(g => g.Key))
                    Console.WriteLine($"  Kad v{g.Key}: {g.Count()}");
                return 0;
            }
            case "compartidos":
            {
                using var engine = Engine.Locate(profile, null);
                if (!await engine.TryConnectAsync()) { Console.Error.WriteLine("Hace falta el motor en marcha: mula iniciar"); return 1; }
                foreach (var f in (await engine.Client!.GetSharedFilesAsync()).OrderBy(f => f.Size))
                    Console.WriteLine(f.Ed2kLink.Length > 0 ? f.Ed2kLink : new Ed2kFileLink(f.Name, (long)f.Size, Convert.FromHexString(f.Hash)).ToString());
                return 0;
            }
            case "verificar":
                return await VerifyAsync(profile, int.Parse(opts.GetValueOrDefault("n") ?? "4"));
            case "buscar":
                if (positional.Count == 0) { Console.Error.WriteLine("Uso: mula kad buscar <texto> [--espera 8] [--max 25]"); return 2; }
                return await SearchAsync(NodesPath(opts.GetValueOrDefault("nodes"), profile), string.Join(' ', positional),
                    Seconds(opts, 8), int.Parse(opts.GetValueOrDefault("max") ?? "25"), opts.ContainsKey("enlaces"));
            case "fuentes":
                if (positional.Count == 0) { Console.Error.WriteLine("Uso: mula kad fuentes <ed2k://…> [--espera 8]"); return 2; }
                return await SourcesAsync(NodesPath(opts.GetValueOrDefault("nodes"), profile), (Ed2kFileLink)Ed2kLink.Parse(positional[0]), Seconds(opts, 8));
            case "bajar":
                if (positional.Count == 0) { Console.Error.WriteLine("Uso: mula kad bajar <ed2k://…> [--fuente ip:puerto[@hash]]… [--conexiones 8] [--sin-kad] [--dir <carpeta>]"); return 2; }
                return await GetAsync(opts, profile, (Ed2kFileLink)Ed2kLink.Parse(positional[0]), sources);
            case "cercanos":
                return await ClosestAsync(NodesPath(opts.GetValueOrDefault("nodes"), profile), positional.FirstOrDefault(),
                    opts.ContainsKey("doble"),opts.GetValueOrDefault("guardar"), int.Parse(opts.GetValueOrDefault("puerto") ?? "0"));
            case "bootstrap":
                return await BootstrapAsync(
                    NodesPath(opts.GetValueOrDefault("nodes"), profile),
                    int.Parse(opts.GetValueOrDefault("n") ?? "30"),
                    TimeSpan.FromSeconds(double.Parse(opts.GetValueOrDefault("espera") ?? "6", System.Globalization.CultureInfo.InvariantCulture)),
                    int.Parse(opts.GetValueOrDefault("puerto") ?? "0"));
            default:
                Console.WriteLine(Help);
                return sub.Length == 0 ? 0 : 2;
        }
    }

    private static async Task<int> HashAsync(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) { Console.Error.WriteLine($"No existe: {path}"); return 1; }
        var watch = Stopwatch.StartNew();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20, useAsync: true);
        var set = await Ed2kHash.ComputeAsync(stream);
        Console.WriteLine($"Hash ed2k: {set.FileHashHex}  ({set.PartHashes.Count} partes, {watch.Elapsed.TotalSeconds:0.0} s)");
        Console.WriteLine(new Ed2kFileLink(info.Name, set.Size, set.FileHash));
        return 0;
    }

    // Compara el hash ed2k propio con el que aMule calculó para sus archivos compartidos.
    private static async Task<int> VerifyAsync(string? profile, int count)
    {
        using var engine = Engine.Locate(profile, null);
        if (!await engine.TryConnectAsync()) { Console.Error.WriteLine("Hace falta el motor en marcha para leer los compartidos: mula iniciar"); return 1; }
        var shared = await engine.Client!.GetSharedFilesAsync();
        string Full(AmuleModern.Amule.SharedFile f) => Directory.Exists(f.Path) ? Path.Combine(f.Path, f.Name) : f.Path;
        var picks = shared.Where(f => File.Exists(Full(f)))
            .OrderBy(f => f.Size < (ulong)Ed2kHash.PartSize ? 0 : 1).ThenBy(f => f.Size)
            .GroupBy(f => f.Size < (ulong)Ed2kHash.PartSize).SelectMany(g => g.Take(Math.Max(1, count / 2)))
            .ToList();
        if (picks.Count == 0) { Console.Error.WriteLine($"Ninguno de los {shared.Count} compartidos está accesible en disco."); return 1; }
        int bad = 0;
        foreach (var f in picks)
        {
            await using var stream = File.OpenRead(Full(f));
            var set = await Ed2kHash.ComputeAsync(stream);
            bool ok = string.Equals(set.FileHashHex, f.Hash, StringComparison.OrdinalIgnoreCase);
            if (!ok) bad++;
            Console.WriteLine($"  {(ok ? "✓" : "✗")} {set.PartHashes.Count,4} partes  {DownloadSize(f.Size),10}  aMule {f.Hash}  mula {set.FileHashHex}");
        }
        Console.WriteLine(bad == 0 ? $"Coinciden los {picks.Count} hashes." : $"{bad} de {picks.Count} no coinciden.");
        return bad == 0 ? 0 : 1;
    }

    private static string DownloadSize(ulong bytes) => AmuleModern.Amule.DownloadItem.FormatBytes(bytes);

    private static async Task<int> BootstrapAsync(string nodesPath, int count, TimeSpan wait, int port)
    {
        var nodes = NodesDat.Read(nodesPath);
        var usable = nodes.Contacts.Where(c => c.IsUsable).OrderByDescending(c => c.Verified).ThenBy(_ => Random.Shared.Next()).Take(count).ToList();
        if (usable.Count == 0) { Console.Error.WriteLine("El nodes.dat no tiene contactos Kad2 utilizables."); return 1; }

        using var node = new KadNode(port) { RequestTimeout = wait };
        Console.WriteLine($"Mi ID Kad: {KadIo.IdHex(node.Id)} · UDP local {node.LocalPort}");
        Console.WriteLine($"Enviando KADEMLIA2_BOOTSTRAP_REQ a {usable.Count} de {nodes.Contacts.Count} nodos de {Path.GetFileName(nodesPath)}; espero {wait.TotalSeconds:0} s…");
        var watch = Stopwatch.StartNew();
        var responses = await node.BootstrapAsync(usable);
        foreach (var r in responses)
            Console.WriteLine($"  ✓ {r.Sender.Address}:{r.Sender.UdpPort,-5}  Kad v{r.Sender.Version}  {r.Contacts.Count,2} contactos");
        Console.WriteLine($"Respondieron {responses.Count}/{usable.Count} en {watch.Elapsed.TotalSeconds:0.0} s. " +
            $"Contactos en la tabla: {node.Table.Count}. Datagramas ignorados (ofuscados o raros): {node.Socket.Ignored}.");
        return responses.Count > 0 ? 0 : 1;
    }

    // Fase 2: arranque, PING/HELLO de muestra y búsqueda iterativa de los nodos más cercanos a un ID.
    private static async Task<int> ClosestAsync(string nodesPath, string? targetHex, bool twice, string? savePath, int port)
    {
        var seeds = NodesDat.Read(nodesPath).Contacts.Where(c => c.IsUsable).OrderBy(_ => Random.Shared.Next()).ToList();
        if (seeds.Count < 4) { Console.Error.WriteLine("Hacen falta más contactos en el nodes.dat."); return 1; }
        UInt128 target = targetHex is null ? KadIo.RandomId() : UInt128.Parse(targetHex, System.Globalization.NumberStyles.HexNumber);
        Console.WriteLine($"Objetivo: {KadIo.IdHex(target)}");

        // Con --doble, dos nodos con semillas distintas buscan lo mismo: si convergen, la búsqueda funciona de verdad.
        var halves = twice ? new[] { seeds.Where((_, i) => i % 2 == 0).ToList(), seeds.Where((_, i) => i % 2 == 1).ToList() } : [seeds];
        var results = new List<KadLookupResult>();
        KadNode? first = null;
        try
        {
            foreach (var (half, n) in halves.Select((h, n) => (h, n)))
            {
                var node = new KadNode(n == 0 ? port : 0);
                if (n == 0) first = node;
                Console.WriteLine($"\n[Nodo {n + 1}] ID {KadIo.IdHex(node.Id)} · UDP local {node.LocalPort} · {half.Count} semillas");
                foreach (var c in half.Where(c => c.Verified)) node.Table.Add(c);
                var boot = await node.BootstrapAsync(half.Take(20));
                Console.WriteLine($"  Bootstrap: {boot.Count}/{Math.Min(20, half.Count)} respondieron · tabla con {node.Table.Count} contactos");

                if (n == 0)
                {
                    var sample = node.Table.All().Where(c => c.Verified).OrderBy(_ => Random.Shared.Next()).Take(6).ToList();
                    var pongs = await Task.WhenAll(sample.Select(c => node.PingAsync(c)));
                    var seen = pongs.Where(p => p is not null).Select(p => p!.Value).Distinct().ToList();
                    Console.WriteLine($"  PING: {pongs.Count(p => p is not null)}/{sample.Count} PONG · nos ven en el puerto UDP {string.Join(", ", seen)}" +
                        (seen.Count == 1 && seen[0] != node.LocalPort ? $" (el router lo traduce desde {node.LocalPort})" : ""));
                    var hellos = await Task.WhenAll(sample.Select(c => node.HelloAsync(c)));
                    var ok = hellos.Where(h => h is not null).ToList();
                    Console.WriteLine($"  HELLO: {ok.Count}/{sample.Count} HELLO_RES · versiones {string.Join(", ", ok.Select(h => h!.Version).Order())}" +
                        $" · con cortafuegos UDP: {ok.Count(h => h!.UdpFirewalled)}");
                }

                var result = await node.LookupAsync(target);
                results.Add(result);
                Console.WriteLine($"  Búsqueda: {result.Elapsed.TotalSeconds:0.0} s · preguntados {result.Queried}, contestaron {result.Responded}, contactos nuevos {result.Learned}");
                foreach (var c in result.Closest)
                    Console.WriteLine($"    {RoutingTable.SharedPrefix(c.Id, target),3} bits en común  {KadIo.IdHex(c.Id)}  Kad v{c.Version}");
                if (n > 0) node.Dispose();
            }

            if (results.Count == 2)
            {
                var a = results[0].Closest.Select(c => c.Id).ToHashSet();
                int common = results[1].Closest.Count(c => a.Contains(c.Id));
                Console.WriteLine($"\nConvergencia: {common} de {results[1].Closest.Count} nodos coinciden entre las dos búsquedas independientes.");
            }
            if (savePath is not null && first is not null)
            {
                NodesDat.Write(savePath, first.Table.All());
                Console.WriteLine($"Guardado {first.Table.Count} contactos en {savePath}");
            }
            if (first is not null)
            {
                var hist = first.Table.Histogram();
                Console.WriteLine($"Tabla del nodo 1: {first.Table.Count} contactos en {hist.Count} cubos; peticiones recibidas sin pedir: {first.Unsolicited}; " +
                    $"paquetes ofuscados descifrados: {first.Socket.Decrypted}; ignorados: {first.Socket.Ignored}.");
            }
        }
        finally { first?.Dispose(); }
        return results.All(r => r.Responded > 0) ? 0 : 1;
    }

    private static TimeSpan Seconds(Dictionary<string, string> opts, double fallback) =>
        TimeSpan.FromSeconds(double.Parse(opts.GetValueOrDefault("espera") ?? fallback.ToString(System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture));

    // Nodo listo para buscar: tabla con el nodes.dat y bootstrap contra 20 semillas.
    private static async Task<KadNode> ReadyNodeAsync(string nodesPath)
    {
        var seeds = NodesDat.Read(nodesPath).Contacts.Where(c => c.IsUsable).OrderBy(_ => Random.Shared.Next()).ToList();
        var node = new KadNode();
        foreach (var c in seeds.Where(c => c.Verified)) node.Table.Add(c);
        var boot = await node.BootstrapAsync(seeds.Take(20));
        Console.WriteLine($"Kad: {boot.Count}/{Math.Min(20, seeds.Count)} semillas contestaron · tabla con {node.Table.Count} contactos");
        return node;
    }

    // Fase 3: búsqueda por palabra clave en Kad, sin amuled.
    private static async Task<int> SearchAsync(string nodesPath, string query, TimeSpan collect, int max, bool links)
    {
        using var node = await ReadyNodeAsync(nodesPath);
        var (files, report) = await node.SearchKeywordAsync(query, collect);
        Console.WriteLine($"Palabra clave «{report.Keyword}» → {KadIo.IdHex(report.Target)}");
        Console.WriteLine($"Nodos responsables preguntados: {report.NodesAsked}, contestaron {report.NodesAnswered} con {report.Packets} paquetes · {report.Elapsed.TotalSeconds:0.0} s");
        Console.WriteLine($"{files.Count} archivos distintos{(files.Count > max ? $" (muestro {max})" : "")}:");
        foreach (var f in files.Take(max))
            Console.WriteLine(links ? $"  {f.Link}" : $"  {f.Sources,5} fuentes  {DownloadSize(f.Size),10}  {f.HashHex}  {TextWidth.Clean(f.Name)}");
        return files.Count > 0 ? 0 : 1;
    }

    private static async Task<int> SourcesAsync(string nodesPath, Ed2kFileLink link, TimeSpan collect)
    {
        using var node = await ReadyNodeAsync(nodesPath);
        var (sources, report) = await node.FindSourcesAsync(link.Hash, (ulong)link.Size, collect);
        Console.WriteLine($"Archivo {link.HashHex} ({DownloadSize((ulong)link.Size)}) · {TextWidth.Clean(link.Name)}");
        Console.WriteLine($"Nodos responsables preguntados: {report.NodesAsked}, contestaron {report.NodesAnswered} · {report.Elapsed.TotalSeconds:0.0} s");
        Console.WriteLine($"{sources.Count} fuentes: {sources.Count(s => s.Direct)} directas (HighID), {sources.Count(s => s.Firewalled)} detrás de cortafuegos (LowID)");
        foreach (var g in sources.GroupBy(s => s.Type).OrderBy(g => g.Key))
            Console.WriteLine($"  tipo {g.Key}: {g.Count()}{(g.Key is 1 or 4 ? "  (conexión TCP directa)" : g.Key is 3 or 5 ? "  (a través de buddy)" : "  (callback UDP)")}");
        foreach (var s in sources.Where(s => s.Direct).Take(5))
            Console.WriteLine($"    {s.Address}:{s.TcpPort}  UDP {s.UdpPort}  cifrado 0x{s.CryptOptions:X2}  usuario {Convert.ToHexString(s.UserHash)[..8]}…");
        return sources.Count > 0 ? 0 : 1;
    }

    // Fase 5: descarga con varias fuentes a la vez, reanudable. Las fuentes salen de Kad y de --fuente ip:puerto[@hash].
    private static async Task<int> GetAsync(Dictionary<string, string> opts, string? profile, Ed2kFileLink link, IReadOnlyList<string> manual)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var hash = Mula.Ed2k.Tcp.UserHash.LoadOrCreate(Path.Combine(home, ".mula", "userhash"));
        string temp = opts.GetValueOrDefault("temp") ?? Path.Combine(home, ".mula", "temp");
        string done = opts.GetValueOrDefault("dir") ?? Path.Combine(home, ".mula", "completos");
        bool useKad = !opts.ContainsKey("sin-kad");

        await using var file = await Mula.Ed2k.Download.PartFile.OpenAsync(link, temp);
        Console.WriteLine($"Archivo: {link.Name} · {DownloadSize((ulong)link.Size)} · {link.HashHex}");
        Console.WriteLine($"Temporal: {file.DataPath} · ya hecho {file.BytesDone * 100.0 / link.Size:0.0}% ({file.DoneParts}/{file.PartCount} partes)");

        KadNode? node = useKad ? await ReadyNodeAsync(NodesPath(opts.GetValueOrDefault("nodes"), profile)) : null;
        try
        {
            var download = new Mula.Ed2k.Download.Ed2kDownload(file, hash, node)
            {
                MaxConnections = int.Parse(opts.GetValueOrDefault("conexiones") ?? "8"),
                QueueWait = TimeSpan.FromSeconds(double.Parse(opts.GetValueOrDefault("cola") ?? "120", System.Globalization.CultureInfo.InvariantCulture)),
                Log = m => Console.WriteLine($"  {DateTime.Now:HH:mm:ss} {m}"),
            };
            foreach (var m in manual)
            {
                var parts = m.Split('@');
                byte[]? user = parts.Length > 1 ? Convert.FromHexString(parts[1]) : null;
                download.AddSource(new(System.Net.IPEndPoint.Parse(parts[0]), user, (byte)(user is null ? 0 : 1)));
            }

            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            if (opts.TryGetValue("max-segundos", out var limit)) stop.CancelAfter(TimeSpan.FromSeconds(double.Parse(limit, System.Globalization.CultureInfo.InvariantCulture)));
            var watch = Stopwatch.StartNew();
            var run = download.RunAsync(stop.Token);
            while (!run.IsCompleted)
            {
                await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5)));
                var s = download.Status();
                Console.WriteLine($"  [{watch.Elapsed:mm\\:ss}] {s.Done * 100.0 / s.Size,5:0.0}%  {s.PartsDone}/{s.Parts} partes  {s.Speed / 1024,7:0} KB/s  " +
                    $"fuentes {s.Sources}: {s.Downloading} bajando, {s.Queued} en cola, {s.Connecting} conectando, {s.Dead} descartadas");
            }
            bool complete;
            try { complete = await run; }
            catch (OperationCanceledException) { complete = false; }
            if (!complete)
            {
                Console.WriteLine($"Parada. Estado guardado en {file.StatePath}: se reanuda con la misma orden.");
                return 3;
            }
            string final = await file.FinishAsync(done);
            Console.WriteLine($"COMPLETO y verificado (hash ed2k correcto) en {watch.Elapsed.TotalSeconds:0} s → {final}");
            foreach (var src in download.Sources.Where(x => x.Bytes > 0).OrderByDescending(x => x.Bytes))
                Console.WriteLine($"  {src.Source.Key,-22} {src.Bytes / 1048576.0,8:0.0} MB  {src.Peer}");
            return 0;
        }
        finally { node?.Dispose(); }
    }

    private static string NodesPath(string? explicitPath, string? profile)
    {
        string path = explicitPath ?? Path.Combine(Engine.Locate(profile, null).ProfilePath, "nodes.dat");
        if (!File.Exists(path)) throw new IOException($"No encuentro nodes.dat en {path}. Pásalo con --nodes <ruta>.");
        return path;
    }

    private static Dictionary<string, string> Options(List<string> args, out List<string> positional) => Options(args, out positional, out _);

    private static Dictionary<string, string> Options(List<string> args, out List<string> positional, out List<string> sources)
    {
        var opts = new Dictionary<string, string>();
        positional = [];
        sources = [];
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] is "--doble" or "--enlaces" or "--sin-kad") opts[args[i][2..]] = "1";
            else if (args[i] == "--fuente" && i + 1 < args.Count) sources.Add(args[++i]);
            else if (args[i].StartsWith("--") && i + 1 < args.Count) opts[args[i][2..]] = args[++i];
            else positional.Add(args[i]);
        }
        return opts;
    }
}

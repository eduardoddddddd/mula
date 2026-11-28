using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmuleModern.Amule;
using Mula.Ed2k;
using Mula.Ed2k.Download;
using Mula.Ed2k.Kad;
using Mula.Ed2k.Share;
using Mula.Ed2k.Upload;

namespace Mula;

/// <summary>
/// Motor propio de mula (<c>mula servicio</c>): Kad, descargas con varias fuentes, compartidos y subida, y un servidor EC
/// en 127.0.0.1 que imita la parte de amuled que usa la interfaz. Corre en segundo plano y sobrevive al cierre de SSH.
/// </summary>
sealed class OwnEngine : IAsyncDisposable
{
    public const string Version = "mula 0.3";

    private sealed record Saved(string Link, bool Paused, string? FinalPath, bool Sequential = false);

    private sealed class Item(Ed2kFileLink link, uint ecId)
    {
        /// <summary>Se sustituye al añadir el mismo enlace con fuentes nuevas (así se guardan en descargas.json).</summary>
        public Ed2kFileLink Link = link;
        public readonly uint EcId = ecId;
        public bool Paused;
        /// <summary>Falta de espacio al reservar, escribir o mover: estado EC 5 («Sin espacio»).</summary>
        public bool NoSpace;
        /// <summary>Modo secuencial para la vista previa (/vista).</summary>
        public bool Sequential;
        public string? FinalPath;
        public string? Error;
        public PartFile? File;
        public Ed2kDownload? Manager;
        public CancellationTokenSource? Cts;
        public Task? Task;
        public bool Complete => FinalPath is not null;
    }

    private readonly OwnProfile profile;
    private readonly CancellationTokenSource life = new();
    private readonly ConcurrentDictionary<string, Item> items = new();
    private readonly ConcurrentQueue<string> log = new();
    private readonly SemaphoreSlim listGate = new(1, 1);
    private readonly byte[] userHash;
    private readonly SharedLibrary library;
    private readonly CreditStore credits;
    private readonly RateLimiter downLimiter = new();
    private Ed2kUploadServer? uploads;
    private PreviewServer? preview;
    private KadNode? kad;
    private uint nextEcId = 1;
    private uint limitDown, limitUp;
    private DateTime lastFirewallAck = DateTime.MinValue;
    private DateTime? lastFirewallCheck, lastPublish;
    private int publishedSourceCount, publishedKeywordCount;

    // Publicación en Kad: cuándo se publicó cada fuente y cada palabra.
    private readonly ConcurrentDictionary<string, DateTime> publishedSources = new();
    private readonly ConcurrentDictionary<string, DateTime> publishedKeywords = new();

    // Búsquedas vigiladas (vigiladas.json)
    private readonly List<Watch> watches = [];
    private readonly SemaphoreSlim watchGate = new(1, 1);
    private string WatchPath => Path.Combine(profile.Root, "vigiladas.json");

    // Búsqueda en curso
    private readonly ConcurrentDictionary<string, KadFileResult> results = new();
    private CancellationTokenSource? searchCts;

    private OwnEngine(OwnProfile profile)
    {
        this.profile = profile;
        userHash = Mula.Ed2k.Tcp.UserHash.LoadOrCreate(Path.Combine(profile.Root, "userhash"));
        library = new SharedLibrary { Log = Log };
        credits = new CreditStore(Path.Combine(profile.Root, "creditos.json"));
        limitDown = profile.MaxDownload;
        limitUp = profile.MaxUpload;
        downLimiter.BytesPerSecond = limitDown * 1024L;
    }

    private string ListPath => Path.Combine(profile.Root, "descargas.json");
    private string NodesPath => Path.Combine(profile.Root, "nodes.dat");
    private bool TcpOpen => DateTime.UtcNow - lastFirewallAck < TimeSpan.FromMinutes(75);
    private ushort TcpPort => (ushort)(uploads?.Port ?? 0);

    public static async Task<int> RunAsync(string profileDir)
    {
        var profile = OwnProfile.Load(profileDir);
        await using var engine = new OwnEngine(profile);
        var listener = new TcpListener(IPAddress.Loopback, profile.EcPort);
        try { listener.Start(); }
        catch (SocketException) { Console.Error.WriteLine($"mula servicio: el puerto EC {profile.EcPort} ya está ocupado (¿otro motor en marcha?)."); return 1; }
        engine.Log($"Motor propio en marcha · EC 127.0.0.1:{profile.EcPort} · completos en {profile.IncomingDir}");
        engine.StartUploads();
        engine.StartPreview();
        await engine.LoadListAsync();
        engine.LoadWatches();
        _ = Task.Run(engine.KadLoopAsync);
        _ = Task.Run(engine.ShareLoopAsync);
        try
        {
            while (!engine.life.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(engine.life.Token);
                _ = Task.Run(() => engine.ServeAsync(client));
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
        return 0;
    }

    private void Log(string text)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}: {text}";
        log.Enqueue(line);
        while (log.Count > 500) log.TryDequeue(out _);
        try { File.AppendAllText(Path.Combine(profile.Root, "mula.log"), line + Environment.NewLine); } catch (IOException) { }
    }

    // ---------------- Subida ----------------

    private void StartUploads()
    {
        try
        {
            var server = new Ed2kUploadServer(library, userHash, credits, profile.TcpPort)
            {
                Slots = profile.UploadSlots,
                Log = Log,
                OnUploadAccepted = AcceptGrantAsync,
                // Intercambio de fuentes: las que conocemos de un archivo que también estamos bajando.
                SourcesFor = (hash, requester) => items.GetValueOrDefault(Convert.ToHexString(hash))?.Manager?.ShareableSources(requester) ?? [],
                OnFirewallAck = ep =>
                {
                    bool was = TcpOpen;
                    lastFirewallAck = DateTime.UtcNow;
                    if (kad is { } k) k.TcpFirewalled = false;
                    if (!was) Log($"Kad: {ep.Address} ha conectado a nuestro TCP {TcpPort}: somos accesibles (HighID)");
                },
            };
            server.Limiter.BytesPerSecond = limitUp * 1024L;
            server.Start();
            uploads = server;
            Log($"Subida: escuchando en TCP {server.Port}, {server.Slots} huecos{(limitUp > 0 ? $", límite {limitUp} KiB/s" : "")}");
        }
        catch (SocketException e) { Log($"Subida: no puedo escuchar en TCP {profile.TcpPort} ({e.Message}); solo se descargará."); }
    }

    // ---------------- Inspector ----------------

    private DownloadInspect Inspect(Item i)
    {
        var m = i.Manager;
        var status = m?.Status();
        var file = i.File;
        string map = i.Complete ? new string('V', PartsOf(i.Link)) : file is null ? "" : new string(file.PartMap().Select(b => "-PFV"[b]).ToArray());
        string dest = i.FinalPath is { } done ? Path.GetDirectoryName(done)! : DestinationFor(i.Link.Name);
        long? free = null;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dest))!).AvailableFreeSpace; } catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { }
        var now = DateTime.UtcNow;
        var sources = (m?.Sources ?? []).OrderBy(s => s.State switch { SourceState.Downloading => 0, SourceState.Queued => 1, SourceState.Connecting => 2, SourceState.Waiting => 3, SourceState.NothingNeeded => 4, _ => 5 })
            .ThenByDescending(s => s.Bytes)
            .Select(s => new SourceRow(s.Peer ?? "?", s.Source.Key, s.Origin.Length > 0 ? s.Origin : "—", s.State.ToString(), s.Obfuscated, s.Compressed, s.Speed, s.Bytes,
                s.State == SourceState.Downloading ? s.CurrentBlock : null, s.QueueRank, s.PreviousRank,
                s.NextTry > now ? (s.NextTry - now).TotalSeconds : null, s.Detail)).ToArray();
        double speed = status?.Speed ?? 0;
        double? eta = speed > 1 && !i.Complete ? (i.Link.Size - (file?.BytesDone ?? 0)) / speed : null;
        return new DownloadInspect(i.Link.Name, i.Link.HashHex, i.Link.Size, i.Complete ? i.Link.Size : file?.BytesDone ?? 0, map,
            m?.Availability() ?? [], file?.InFlightBlocks ?? 0, file?.CorruptedBytes ?? 0, speed, m?.AverageSpeed ?? 0, m?.PeakSpeed ?? 0, eta,
            file?.NeedsHashSet ?? false, [.. (m?.ReportedNames ?? []).Distinct()], m?.Warning, file?.DataPath ?? i.FinalPath ?? "", dest, free,
            Interlocked.Read(ref library.Stats(i.Link).Uploaded), i.Sequential, i.Sequential && preview is not null ? preview.UrlFor(i.Link) : null, sources);
    }

    private NetInspect InspectNetwork()
    {
        var snapshot = uploads?.Snapshot() ?? [];
        UploadRow Row(UploadSnapshot u) => new(u.Peer, u.File, u.State.ToString(), u.Speed, u.SessionBytes, u.SlotProgress, u.CompressionSaved, u.Modifier, u.Score, u.Waiting.TotalMinutes, u.TotalBytes);
        var buckets = new int[128];
        if (kad is { } k) foreach (var (bucket, count) in k.Table.Histogram()) if (bucket is >= 0 and < 128) buckets[bucket] = count;
        return new NetInspect(kad is null ? null : KadIo.IdHex(kad.Id), kad?.PublicIp?.ToString(), TcpPort, kad?.LocalPort ?? 0, TcpOpen, kad?.Table.Count ?? 0, buckets,
            uploads?.Slots ?? 0, uploads?.Speed ?? 0, Interlocked.Read(ref uploads is null ? ref zero : ref uploads.TotalUploaded),
            uploads is null ? 0 : Interlocked.Read(ref uploads.CompressionSaved),
            [.. snapshot.Where(u => u.State != UploadState.Waiting).Select(Row)], [.. snapshot.Where(u => u.State == UploadState.Waiting).Take(50).Select(Row)],
            library.Count, library.Hashing, publishedSourceCount, publishedKeywordCount, lastPublish, lastFirewallCheck,
            "sin UPnP: abre TcpPort en el router (bloque 2 pendiente)");
    }

    private static long zero;

    // ---------------- Búsquedas vigiladas ----------------

    private void LoadWatches()
    {
        try
        {
            if (File.Exists(WatchPath) && JsonSerializer.Deserialize<List<Watch>>(File.ReadAllText(WatchPath)) is { } saved) watches.AddRange(saved);
        }
        catch (Exception e) when (e is JsonException or IOException) { Log("vigiladas.json: " + e.Message); }
    }

    private void SaveWatches()
    {
        try
        {
            File.WriteAllText(WatchPath + ".tmp", JsonSerializer.Serialize(watches, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(WatchPath + ".tmp", WatchPath, overwrite: true);
        }
        catch (IOException e) { Log("vigiladas.json: " + e.Message); }
    }

    /// <summary>
    /// Cada vigilada se repite cada WatchHours horas. Se añaden como mucho 3 coincidencias por vuelta: que cumplan sus filtros,
    /// que no estén ya en Compartidos ni en la cola, que no se añadieran antes y que el escudo anti-fakes no las marque.
    /// </summary>
    private async Task WatchLoopAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), life.Token);
            while (!life.IsCancellationRequested)
            {
                List<Watch> due;
                await watchGate.WaitAsync(life.Token);
                try { due = watches.Where(w => DateTime.UtcNow - w.LastRun >= TimeSpan.FromHours(profile.WatchHours)).ToList(); }
                finally { watchGate.Release(); }
                foreach (var w in due)
                {
                    if (kad is not { } node) break;
                    try
                    {
                        var (files, _) = await node.SearchKeywordAsync(w.Query, TimeSpan.FromSeconds(20), token: life.Token);
                        var hits = files.Where(f => w.Matches(f.Name, (long)f.Size)).ToList();
                        var fresh = hits.Where(f => library.Get(f.Hash) is null && !items.ContainsKey(f.HashHex) && !w.Added.Contains(f.HashHex)
                                                    && FakeCheck.SuspiciousResult(f.Name, f.Size, f.Tags, f.Sources, f.Nodes, f.PublishInfo) is null)
                            .OrderByDescending(f => f.Sources).Take(3).ToList();
                        foreach (var f in fresh)
                        {
                            await AddAsync(f.Link.ToString());
                            w.Added.Add(f.HashHex);
                            Log($"Vigilada {w.Describe()}: añadido {f.Name}");
                        }
                        w.LastRun = DateTime.UtcNow;
                        w.LastFound = hits.Count;
                    }
                    catch (InvalidOperationException) { } // la misma palabra se está buscando a mano: a la próxima
                    catch (Exception e) when (e is IOException or FormatException) { Log($"Vigilada {w.Describe()}: {e.Message}"); w.LastRun = DateTime.UtcNow; }
                    await watchGate.WaitAsync(life.Token);
                    try { SaveWatches(); } finally { watchGate.Release(); }
                }
                await Task.Delay(TimeSpan.FromMinutes(10), life.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    // ---------------- Post-procesado ----------------

    /// <summary>VideoDir, AudioDir, BookDir o RomDir según la extensión; si no hay, la carpeta de completos.</summary>
    private string DestinationFor(string name) =>
        profile.KindDirs.TryGetValue(PostProcess.KindOf(name), out var dir) && dir.Length > 0 ? dir : profile.IncomingDir;

    /// <summary>
    /// Tras completar: un .zip de solo audio se extrae en AudioDir (el .zip se queda y se sigue compartiendo); luego
    /// OnCompleteUrl (POST JSON) y OnCompleteCmd (con los datos en variables de entorno MULA_*, nunca dentro de la orden).
    /// </summary>
    private async Task AfterCompleteAsync(Ed2kFileLink link, string path)
    {
        IReadOnlyList<string>? extracted = null;
        if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && profile.KindDirs.TryGetValue(MediaKind.Audio, out var audio) && audio.Length > 0)
        {
            try
            {
                extracted = PostProcess.ExtractAudioZip(path, audio);
                if (extracted is not null) Log($"Extraído {link.Name}: {extracted.Count} archivos en {audio}");
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { Log($"No pude extraer {link.Name}: {e.Message}"); }
        }
        string kind = PostProcess.KindOf(link.Name).ToString().ToLowerInvariant();
        if (profile.OnCompleteUrl is { Length: > 0 } url)
        {
            try
            {
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                var body = JsonSerializer.Serialize(new { name = link.Name, path, size = link.Size, hash = link.HashHex, kind, link = link.ToString(), extracted });
                using var response = await http.PostAsync(url, new System.Net.Http.StringContent(body, Encoding.UTF8, "application/json"), life.Token);
                Log($"OnCompleteUrl {url}: {(int)response.StatusCode}");
            }
            catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or UriFormatException or InvalidOperationException) { Log($"OnCompleteUrl {url}: {e.Message}"); }
        }
        if (profile.OnCompleteCmd is { Length: > 0 } cmd)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(cmd, profile.OnCompleteArgs) { UseShellExecute = false, CreateNoWindow = true };
                psi.Environment["MULA_FILE"] = path;
                psi.Environment["MULA_NAME"] = link.Name;
                psi.Environment["MULA_HASH"] = link.HashHex;
                psi.Environment["MULA_SIZE"] = link.Size.ToString(System.Globalization.CultureInfo.InvariantCulture);
                psi.Environment["MULA_KIND"] = kind;
                using var process = System.Diagnostics.Process.Start(psi);
                Log($"OnCompleteCmd lanzado para {link.Name}");
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { Log($"OnCompleteCmd: {e.Message}"); }
        }
    }

    /// <summary>Vista previa por HTTP (PreviewBind:PreviewPort de mula.conf; 0 la desactiva).</summary>
    private void StartPreview()
    {
        if (profile.PreviewPort <= 0) return;
        try
        {
            var server = new PreviewServer(hash => items.GetValueOrDefault(hash)?.File as IShareable ?? library.Get(Convert.FromHexString(hash)),
                profile.PreviewBind, profile.PreviewPort);
            server.Start();
            preview = server;
            Log($"Vista previa: http://{profile.PreviewBind}:{server.Port}/preview/<hash>");
        }
        catch (SocketException e) { Log($"Vista previa: no puedo escuchar en {profile.PreviewBind}:{profile.PreviewPort} ({e.Message})."); }
    }

    /// <summary>Una fuente nos llama para darnos hueco: la conexión pasa a la descarga que la tenga en cola.</summary>
    private async Task<bool> AcceptGrantAsync(Mula.Ed2k.Tcp.Ed2kConnection conn, Mula.Ed2k.Tcp.Ed2kHello peer, CancellationToken token)
    {
        foreach (var item in items.Values)
            if (item.Manager is { } m && await m.TryAcceptGrantAsync(conn, peer, token)) return true;
        return false;
    }

    /// <summary>Compartidos: escanea al arrancar y cada hora (o con /recargar).</summary>
    private async Task ShareLoopAsync()
    {
        try
        {
            while (!life.IsCancellationRequested)
            {
                await RescanAsync();
                credits.Save();
                await Task.Delay(TimeSpan.FromHours(1), life.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RescanAsync()
    {
        try
        {
            var folders = new[] { profile.IncomingDir }.Concat(profile.SharedDirs).Concat(profile.KindDirs.Values)
                .Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            await library.ScanAsync(folders, Path.Combine(profile.Root, "compartidos.json"), profile.AmuleKnownMet, life.Token);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { Log("Compartidos: " + e.Message); }
    }

    // ---------------- Kad ----------------

    private async Task KadLoopAsync()
    {
        try
        {
            // ID Kad fijo entre arranques, como aMule (preferencesKad.dat): los demás nodos nos reconocen.
            string idPath = Path.Combine(profile.Root, "kadid");
            UInt128 id = File.Exists(idPath) && UInt128.TryParse(File.ReadAllText(idPath).Trim(), System.Globalization.NumberStyles.HexNumber, null, out var saved) ? saved : KadIo.RandomId();
            File.WriteAllText(idPath, KadIo.IdHex(id));
            var node = new KadNode(profile.KadPort, id) { TcpPort = TcpPort };
            if (uploads is { } server) node.TcpFirewallTester = (ep, hash, options) => server.FirewallTestAsync(ep, hash ?? [], options);
            Log($"Kad: ID {KadIo.IdHex(node.Id)}, UDP {node.LocalPort}");
            while (!life.IsCancellationRequested)
            {
                if (node.Table.Count < 20)
                {
                    var seeds = SeedContacts().Where(c => c.IsUsable).OrderBy(_ => Random.Shared.Next()).ToList();
                    foreach (var c in seeds.Where(c => c.Verified)) node.Table.Add(c);
                    var boot = await node.BootstrapAsync(seeds.Take(30), token: life.Token);
                    Log($"Kad: arranque con {boot.Count}/{Math.Min(30, seeds.Count)} nodos; tabla con {node.Table.Count} contactos");
                }
                // Refresco: una búsqueda de un ID al azar llena cubos y descarta nodos muertos.
                await node.LookupAsync(KadIo.RandomId(), token: life.Token);
                if (kad is null)
                {
                    kad = node; // visible para búsquedas y descargas tras el primer arranque
                    _ = Task.Run(PublishLoopAsync);
                    _ = Task.Run(WatchLoopAsync);
                    if (uploads is not null) _ = Task.Run(() => FirewallLoopAsync(node));
                }
                if (node.Table.Count > 0) NodesDat.Write(NodesPath, node.Table.All());
                await Task.Delay(node.Table.Count < 20 ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(5), life.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log("Kad: " + e.Message); }
    }

    /// <summary>Prueba de cortafuegos a los 20 s de tener Kad y luego cada hora.</summary>
    private async Task FirewallLoopAsync(KadNode node)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), life.Token);
            while (!life.IsCancellationRequested)
            {
                if (node.Table.Count >= 10) await FirewallCheckAsync(node);
                await Task.Delay(TimeSpan.FromHours(1), life.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Prueba de cortafuegos TCP (KADEMLIA_FIREWALLED2_REQ): si en 45 s ningún nodo ha conectado a nuestro puerto, somos LowID
    /// y no publicamos fuentes (nadie podría conectarnos).
    /// </summary>
    private async Task FirewallCheckAsync(KadNode node)
    {
        try
        {
            var started = DateTime.UtcNow;
            lastFirewallCheck = started;
            var ips = await node.RequestFirewallCheckAsync(userHash, TcpPort, 0x01, token: life.Token);
            await Task.Delay(TimeSpan.FromSeconds(45), life.Token);
            bool open = lastFirewallAck >= started;
            if (!open) node.TcpFirewalled = !TcpOpen;
            Log($"Kad: prueba de cortafuegos con {ips.Count} nodos · IP pública {node.PublicIp?.ToString() ?? "?"} · TCP {TcpPort} {(open ? "accesible (HighID)" : TcpOpen ? "accesible en la prueba anterior" : "cerrado (LowID): no se publican fuentes")}");
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log("Kad, prueba de cortafuegos: " + e.Message); }
    }

    /// <summary>
    /// Cada minuto, si somos accesibles: publica como fuente cada compartido (cada 5 h, como KADEMLIAREPUBLISHTIMES) y cada
    /// palabra de sus nombres (cada 24 h), con pausas para no saturar la red.
    /// </summary>
    private async Task PublishLoopAsync()
    {
        try
        {
            while (!life.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), life.Token);
                if (kad is not { } node || !TcpOpen || uploads is null) continue;
                var now = DateTime.UtcNow;
                var files = library.All.Where(f => f.IsComplete || Enumerable.Range(0, f.PartCount).Any(f.HasPart)).ToList();

                int sources = 0;
                foreach (var f in files.Where(f => !publishedSources.TryGetValue(f.Link.HashHex, out var at) || now - at > TimeSpan.FromHours(5)))
                {
                    int stored = await node.PublishSourceAsync(f.Link.Hash, f.Link.Size, userHash, TcpPort, 0x01, life.Token);
                    publishedSources[f.Link.HashHex] = DateTime.UtcNow;
                    if (stored > 0) sources++;
                    await Task.Delay(TimeSpan.FromSeconds(2), life.Token);
                    if (!TcpOpen) break;
                }

                int keywords = 0;
                var byWord = files.Where(f => f.IsComplete)
                    .SelectMany(f => KadKeyword.Words(f.Link.Name).Select(w => (Word: w, File: f)))
                    .GroupBy(x => x.Word).ToList();
                foreach (var g in byWord.Where(g => !publishedKeywords.TryGetValue(g.Key, out var at) || now - at > TimeSpan.FromHours(24)))
                {
                    var list = g.Select(x => new KadNode.PublishedFile(x.File.Link.Hash, x.File.Link.Name, x.File.Link.Size, 1, FileType(x.File.Link.Name))).ToList();
                    int stored = await node.PublishKeywordAsync(g.Key, list, life.Token);
                    publishedKeywords[g.Key] = DateTime.UtcNow;
                    if (stored > 0) keywords++;
                    await Task.Delay(TimeSpan.FromSeconds(3), life.Token);
                    if (!TcpOpen) break;
                }
                if (sources + keywords > 0)
                {
                    Log($"Kad: publicadas {sources} fuentes y {keywords} palabras");
                    lastPublish = DateTime.UtcNow;
                    publishedSourceCount = publishedSources.Count;
                    publishedKeywordCount = publishedKeywords.Count;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log("Kad, publicación: " + e.Message); }
    }

    /// <summary>Tipo de archivo de eD2k para la búsqueda (GetED2KFileTypeSearchTerm): imágenes de CD y archivadores van como «Pro».</summary>
    private static string? FileType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".mp3" or ".ogg" or ".flac" or ".wav" or ".m4a" or ".aac" or ".wma" or ".opus" => "Audio",
        ".avi" or ".mkv" or ".mp4" or ".mpg" or ".mpeg" or ".mov" or ".wmv" or ".webm" or ".m4v" or ".ts" or ".ogm" or ".divx" => "Video",
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".tif" or ".tiff" => "Image",
        ".pdf" or ".epub" or ".doc" or ".docx" or ".txt" or ".mobi" or ".cbr" or ".cbz" or ".djvu" => "Doc",
        ".iso" or ".zip" or ".rar" or ".7z" or ".exe" or ".msi" or ".bin" or ".cue" or ".img" or ".gz" or ".tar" or ".nrg" => "Pro",
        _ => null,
    };

    /// <summary>Semillas: el nodes.dat propio; si no hay, el de un perfil de aMule; si tampoco, el que lleva mula dentro.</summary>
    private IReadOnlyList<KadContact> SeedContacts()
    {
        foreach (var path in new[] { NodesPath, profile.AmuleNodesDat })
        {
            if (path is null || !File.Exists(path)) continue;
            try { if (NodesDat.Read(path).Contacts is { Count: > 0 } list) return list; } catch (InvalidDataException) { }
        }
        using var embedded = typeof(OwnEngine).Assembly.GetManifestResourceStream("Mula.nodes.dat");
        if (embedded is null) return [];
        using var ms = new MemoryStream();
        embedded.CopyTo(ms);
        return NodesDat.Read(ms.ToArray()).Contacts;
    }

    // ---------------- Descargas ----------------

    private async Task LoadListAsync()
    {
        if (!File.Exists(ListPath)) return;
        var saved = JsonSerializer.Deserialize<List<Saved>>(await File.ReadAllTextAsync(ListPath)) ?? [];
        foreach (var s in saved)
        {
            try
            {
                var item = new Item((Ed2kFileLink)Ed2kLink.Parse(s.Link), nextEcId++) { Paused = s.Paused, FinalPath = s.FinalPath, Sequential = s.Sequential };
                items[item.Link.HashHex] = item;
                if (!item.Complete) await OpenAsync(item);
            }
            catch (Exception e) when (e is FormatException or IOException or InvalidDataException)
            {
                Log($"No pude recuperar {s.Link}: {e.Message}");
                if (PartFile.IsDiskFull(e) && items.Values.FirstOrDefault(i => i.Link.ToString() == s.Link) is { } failed)
                {
                    failed.NoSpace = true;
                    failed.Error = "Sin espacio en disco para reservar el archivo.";
                }
            }
        }
        Log($"Cola recuperada: {items.Count} descargas");
    }

    private async Task SaveListAsync()
    {
        await listGate.WaitAsync();
        try
        {
            var list = items.Values.OrderBy(i => i.EcId).Select(i => new Saved(i.Link.ToString(), i.Paused, i.FinalPath, i.Sequential)).ToList();
            string temp = ListPath + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, ListPath, overwrite: true);
        }
        finally { listGate.Release(); }
    }

    private async Task<string> AddAsync(string text)
    {
        if (Ed2kLink.Parse(text) is not Ed2kFileLink link) throw new FormatException("Solo se pueden añadir enlaces de archivo.");
        if (items.TryGetValue(link.HashHex, out var existing))
        {
            // Mismo archivo con fuentes nuevas en el enlace: se suman a la descarga y al enlace guardado.
            var known = existing.Link.Sources ?? [];
            var fresh = (link.Sources ?? []).Where(s => !known.Contains(s)).ToList();
            if (fresh.Count == 0 || existing.Complete) return "Ya estaba en la cola.";
            existing.Link = existing.Link with { Sources = [.. known, .. fresh] };
            foreach (var s in fresh) existing.Manager?.AddSource(new Mula.Ed2k.Tcp.Ed2kSource(s), "enlace");
            await SaveListAsync();
            return $"Ya estaba en la cola; {fresh.Count} fuente(s) nueva(s) del enlace.";
        }
        if (library.Get(link.Hash) is { IsComplete: true } have) return $"Ya lo tienes: {have.LocalPath}";
        var item = new Item(link, nextEcId++);
        items[link.HashHex] = item;
        try { await OpenAsync(item); }
        catch (IOException e) when (PartFile.IsDiskFull(e))
        {
            items.TryRemove(link.HashHex, out _);
            throw new IOException($"Sin espacio en disco para reservar {link.Name} ({link.Size / 1048576.0:0} MB).", e);
        }
        await SaveListAsync();
        Log($"Añadido: {link.Name}");
        return "Añadido.";
    }

    private async Task OpenAsync(Item item)
    {
        item.File = await PartFile.OpenAsync(item.Link, profile.TempDir);
        item.File.Sequential = item.Sequential;
        library.Add(item.File); // se comparten sus partes verificadas
        if (!item.Paused) Start(item);
    }

    private void Start(Item item)
    {
        if (item.Task is { IsCompleted: false } || item.Complete) return;
        item.Cts = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        var cts = item.Cts;
        item.Task = Task.Run(async () =>
        {
            PartFile? file = item.File;
            bool finishing = false;
            try
            {
                // Sin PartFile (falló la reserva o el movimiento final, p. ej. por disco lleno): se reabre desde su estado.
                if (file is null)
                {
                    file = item.File = await PartFile.OpenAsync(item.Link, profile.TempDir);
                    file.Sequential = item.Sequential;
                    library.Add(file);
                }
                // Kad tarda unos segundos en arrancar y el gestor lo necesita para buscar fuentes.
                for (int i = 0; i < 120 && kad is null; i++) await Task.Delay(500, cts.Token);
                var manager = new Ed2kDownload(file, userHash, kad)
                {
                    // Solo anunciamos el puerto si la prueba de cortafuegos dice que es accesible: si no, aMule nos llamaría,
                    // fallaría y nos sacaría de su cola. Se consulta en cada sesión.
                    AdvertisedTcpPort = () => TcpOpen ? TcpPort : (ushort)0,
                    Limiter = downLimiter,
                    OnPeerData = (peer, n) => credits.AddDownloaded(peer, n),
                    Log = m => { if (m.Contains("CORRUPTA") || m.StartsWith("Kad:") || m.StartsWith("Intercambio")) Log($"{item.Link.Name}: {m}"); },
                };
                foreach (var s in item.Link.Sources ?? []) manager.AddSource(new Mula.Ed2k.Tcp.Ed2kSource(s), "enlace");
                item.Manager = manager;
                if (!await manager.RunAsync(cts.Token)) return;
                var hashes = file.PartHashes;
                finishing = true;
                item.FinalPath = await file.FinishAsync(DestinationFor(item.Link.Name), cts.Token);
                library.Remove(file);
                await file.DisposeAsync();
                item.File = null;
                if (hashes is not null) library.Add(new CompleteFile(item.FinalPath, new Ed2kHashSet(item.Link.Size, item.Link.Hash, hashes)));
                Log($"Completado: {item.Link.Name} → {item.FinalPath}");
                await SaveListAsync();
                await AfterCompleteAsync(item.Link, item.FinalPath);
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                if (finishing && file is not null)
                {
                    // FinishAsync ya cerró el .part: al reanudar se vuelve a abrir (el .part.json sigue ahí).
                    library.Remove(file);
                    try { await file.DisposeAsync(); } catch (Exception) { }
                    item.File = null;
                }
                item.NoSpace = PartFile.IsDiskFull(e);
                item.Error = item.NoSpace ? $"Sin espacio en disco ({e.Message})" : e.Message;
                Log($"{item.Link.Name}: {item.Error}");
            }
        });
    }

    private async Task StopAsync(Item item)
    {
        item.Cts?.Cancel();
        if (item.Task is { } t) { try { await t; } catch (Exception) { } }
        item.Cts?.Dispose();
        item.Cts = null;
        item.Task = null;
    }

    private async Task PauseAsync(IEnumerable<Item> list, bool paused)
    {
        foreach (var item in list)
        {
            if (item.Complete) continue;
            item.Paused = paused;
            item.Error = null;
            item.NoSpace = false;
            if (paused) await StopAsync(item);
            else Start(item);
        }
        await SaveListAsync();
    }

    private async Task CancelAsync(IEnumerable<Item> list)
    {
        foreach (var item in list.ToList())
        {
            if (item.Complete) continue;
            await StopAsync(item);
            if (item.File is { } f)
            {
                library.Remove(f);
                string data = f.DataPath, state = f.StatePath;
                await f.DisposeAsync();
                File.Delete(data);
                File.Delete(state);
            }
            items.TryRemove(item.Link.HashHex, out _);
            Log($"Cancelado: {item.Link.Name}");
        }
        await SaveListAsync();
    }

    // ---------------- Servidor EC ----------------

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        bool authed = false;
        ulong salt = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)) | 1;
        try
        {
            while (!life.IsCancellationRequested)
            {
                var header = new byte[8];
                await stream.ReadExactlyAsync(header, life.Token);
                uint length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
                if (length < 3 || length > EcProtocol.MaxPacketBytes) return;
                var body = new byte[length];
                await stream.ReadExactlyAsync(body, life.Token);
                var request = EcProtocol.DecodeBody(body);

                EcPacket reply;
                if (request.Operation == 0x02) reply = new(0x4f, EcTag.Integer(0xb, salt, 8));
                else if (request.Operation == 0x50)
                {
                    string expected = EcClient.Md5Hex(profile.EcPasswordHash.ToLowerInvariant() + EcClient.Md5Hex(salt.ToString("X")));
                    authed = request.Find(1)?.Data is { Length: 16 } got && Convert.ToHexString(got).Equals(expected, StringComparison.OrdinalIgnoreCase);
                    reply = authed ? new(4, EcTag.Text(0x050b, Version)) : Fail("Contraseña EC incorrecta.");
                }
                else if (!authed) reply = Fail("Sin autenticar.");
                else
                {
                    try { reply = await HandleAsync(request); }
                    catch (Exception e) when (e is FormatException or ArgumentException or IOException or InvalidDataException or InvalidOperationException) { reply = Fail(e.Message); }
                }
                await stream.WriteAsync(EcProtocol.Encode(reply), life.Token);
                if (request.Operation == 8 && authed) { Log("Parada pedida por EC."); life.Cancel(); return; }
            }
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or OperationCanceledException or ObjectDisposedException or InvalidDataException) { }
    }

    private static EcPacket Fail(string message) => new(5, EcTag.Text(0, message));
    private static EcPacket Ok() => new(1);

    private IEnumerable<Item> Selected(EcPacket request) =>
        request.Tags.Where(t => t.Name == 0x300 && t.Data.Length == 16)
            .Select(t => items.GetValueOrDefault(Convert.ToHexString(t.Data))).OfType<Item>();

    /// <summary>Resumen en texto para <c>mula estado</c> (etiqueta propia 0x2F0, que amuled no tiene).</summary>
    private string Summary()
    {
        var up = uploads?.Snapshot() ?? [];
        string tcp = uploads is null ? "sin TCP" : $"TCP {TcpPort} {(TcpOpen ? "accesible (HighID)" : "cerrado (LowID)")}";
        return $"Compartidos: {library.Count}{(library.Hashing ? " (calculando hashes…)" : "")} · subiendo a {up.Count(u => u.State == UploadState.Uploading)}, " +
               $"{up.Count(u => u.State != UploadState.Uploading)} en cola · {tcp}{(kad?.PublicIp is { } ip ? $" · IP {ip}" : "")}";
    }

    private async Task<EcPacket> HandleAsync(EcPacket request)
    {
        switch (request.Operation)
        {
            case 0x0a: // estadísticas
            {
                ulong down = (ulong)items.Values.Sum(i => i.Manager?.Status().Speed ?? 0);
                ulong up = (ulong)(uploads?.Speed ?? 0);
                int queue = uploads?.Snapshot().Count(u => u.State != UploadState.Uploading) ?? 0;
                return new(0x0c, EcTag.Integer(0x201, down), EcTag.Integer(0x200, up), EcTag.Integer(0x208, (ulong)queue), EcTag.Text(0x2F0, Summary()), Network());
            }
            case 0x0b: return new(0x0c, Network());
            case 0x0d: return new(0x1f, items.Values.OrderBy(i => i.EcId).Select(DownloadTag).ToArray());
            case 0x09: return new(1, EcTag.Text(0, await AddAsync(request.Find(0)?.String ?? "")));
            case 0x19: await PauseAsync(Selected(request), true); return Ok();
            case 0x1a: await PauseAsync(Selected(request), false); return Ok();
            case 0x1d: await CancelAsync(Selected(request)); return Ok();
            case 0x53:
            {
                var ids = request.Tags.Where(t => t.Name == 0x0f).Select(t => (uint)t.Number).ToHashSet();
                foreach (var done in items.Values.Where(i => i.Complete && ids.Contains(i.EcId)).ToList()) items.TryRemove(done.Link.HashHex, out _);
                await SaveListAsync();
                return Ok();
            }
            case 0x26: // empezar búsqueda (siempre en Kad)
            {
                string query = request.Tags.FirstOrDefault()?.Find(0x702)?.String ?? "";
                await StartSearchAsync(query);
                return Ok();
            }
            case 0x27: searchCts?.Cancel(); return Ok();
            case 0x28:
                // 0x2FF (propia): la búsqueda ya terminó (Kad la corta en cuanto contestan los nodos).
                return new(0x28, [.. results.Values.Select(ResultTag), EcTag.Integer(0x2FF, searchTask is null or { IsCompleted: true } ? 1ul : 0)]);
            case 0x2a:
            {
                string hash = Convert.ToHexString(request.Tags.FirstOrDefault()?.Data ?? []);
                if (!results.TryGetValue(hash, out var r)) return Fail("Ese resultado ya no está en la búsqueda.");
                await AddAsync(r.Link.ToString());
                return Ok();
            }
            case 0x2c: return new(0x2d);   // servidores: el motor propio solo usa Kad
            case 0x10: return new(0x22, library.All.OrderBy(f => f.Link.Name, StringComparer.CurrentCultureIgnoreCase).Select(SharedTag).ToArray());
            case 0x23:
                _ = Task.Run(RescanAsync);
                return Ok();
            case 0x48: case 0x49: case 0x2e: return Ok();
            case 0x35: return new(0x38, EcTag.Text(0, string.Join('\n', log)));
            case 0x37: return new(0x3a, EcTag.Text(0, ""));
            case 0x3f:
                return new(0x3f, new EcTag(0x1300, 1, [], EcTag.Integer(0x1303, limitDown, 4), EcTag.Integer(0x1304, limitUp, 4), EcTag.Integer(0x130e, 1)));
            case 0x40:
            {
                var conn = request.Find(0x1300);
                if (conn?.Find(0x1303) is { } d) limitDown = (uint)d.Number;
                if (conn?.Find(0x1304) is { } u) limitUp = (uint)u.Number;
                downLimiter.BytesPerSecond = limitDown * 1024L;
                if (uploads is not null) uploads.Limiter.BytesPerSecond = limitUp * 1024L;
                profile.SaveLimits(limitDown, limitUp);
                return Ok();
            }
            case 0x08: return Ok();
            case 0xF4: // propia: inspector de una descarga (JSON)
            {
                var item = Selected(request).FirstOrDefault();
                if (item is null) return Fail("Esa descarga ya no está en la cola.");
                return new(0xF4, EcTag.Text(0, TelemetryJson.Write(Inspect(item))));
            }
            case 0xF5: // propia: subidas, cola y Kad (JSON)
                return new(0xF5, EcTag.Text(0, TelemetryJson.Write(InspectNetwork())));
            case 0xF1: // propia: vigilar una búsqueda
            {
                string query = request.Find(0)?.String?.Trim() ?? "";
                if (KadKeyword.Words(query).Count == 0) return Fail("La búsqueda vigilada necesita al menos una palabra de 3 letras o más.");
                long? min = request.Find(0x2E0)?.Number is { } a ? (long)a : null, max = request.Find(0x2E1)?.Number is { } b ? (long)b : null;
                var exts = request.Find(0x2E2)?.String?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(e => e.TrimStart('.').ToLowerInvariant()).ToArray();
                Watch w;
                await watchGate.WaitAsync(life.Token);
                try
                {
                    w = new Watch(watches.Count == 0 ? 1 : watches.Max(x => x.Id) + 1, query, min, max, exts is { Length: > 0 } ? exts : null);
                    watches.Add(w);
                    SaveWatches();
                }
                finally { watchGate.Release(); }
                return new(1, EcTag.Text(0, $"Vigilando {w.Describe()} (n.º {w.Id}): se busca cada {profile.WatchHours} h y se añade solo lo que encaje y no parezca falso."));
            }
            case 0xF2: // propia: listar vigiladas
                return new(0xF2, [.. watches.Select(w => EcTag.Text(0x2E5,
                    $"{w.Id}. {w.Describe()} · {(w.LastRun == default ? "aún sin buscar" : $"última {w.LastRun.ToLocalTime():dd/MM HH:mm}, {w.LastFound} coinciden")} · {w.Added.Count} añadidas"))]);
            case 0xF3: // propia: dejar de vigilar
            {
                int id = (int)(request.Find(0x2E6)?.Number ?? 0);
                await watchGate.WaitAsync(life.Token);
                try
                {
                    if (watches.RemoveAll(w => w.Id == id) == 0) return Fail($"No hay ninguna búsqueda vigilada con el número {id}.");
                    SaveWatches();
                }
                finally { watchGate.Release(); }
                return new(1, EcTag.Text(0, $"Búsqueda vigilada {id} borrada."));
            }
            case 0xF0: // propia: modo secuencial / vista previa de la selección (0x2FE = 1 activa, 0 desactiva; sin ella, alterna)
            {
                var chosen = Selected(request).Where(i => !i.Complete).ToList();
                if (chosen.Count == 0) return Fail("Selecciona una descarga sin terminar.");
                ulong? want = request.Find(0x2FE)?.Number;
                foreach (var i in chosen)
                {
                    i.Sequential = want is null ? !i.Sequential : want == 1;
                    if (i.File is { } f) f.Sequential = i.Sequential;
                }
                await SaveListAsync();
                var on = chosen.Where(i => i.Sequential).ToList();
                string text = on.Count == 0 ? "Modo secuencial desactivado: vuelve a pedir primero las partes más raras."
                    : preview is null ? "Modo secuencial activado (la vista previa por HTTP está desactivada en mula.conf)."
                    : on.Count == 1 ? $"Modo secuencial: ábrelo en un reproductor cuando lleve un 2-3 %: {preview.UrlFor(on[0].Link)}"
                    : $"Modo secuencial en {on.Count} descargas; la dirección de cada una sale en su ficha.";
                return new(1, EcTag.Text(0, text));
            }
            case 0x2f: case 0x30: case 0x31:
                return Fail("El motor propio de mula usa solo Kad: no hay servidores eD2k.");
            default:
                return Fail($"Operación EC 0x{request.Operation:X2} no disponible en el motor propio.");
        }
    }

    private EcTag Network()
    {
        // bit 2: Kad conectado; bit 3: Kad con cortafuegos (LowID); bit 4: Kad en marcha. eD2k (servidores) nunca.
        ulong flags = (kad is { Table.Count: >= 10 } ? 4ul : 0) | (kad is not null ? 16ul : 0) | (kad is not null && !TcpOpen ? 8ul : 0);
        return EcTag.Integer(5, flags);
    }

    private EcTag SharedTag(IShareable f)
    {
        var stats = library.Stats(f.Link);
        return new EcTag(0x400, 9, f.Link.Hash,
            new EcTag(0x31e, 9, f.Link.Hash),
            EcTag.Text(0x301, f.Link.Name),
            EcTag.Integer(0x303, (ulong)f.Link.Size),
            EcTag.Text(0x408, f.IsComplete ? f.LocalPath ?? "" : $"(descargando) {f.LocalPath}"),
            EcTag.Text(0x30e, f.Link.ToString()),
            EcTag.Integer(0x403, (ulong)Interlocked.Read(ref stats.Requests)),
            EcTag.Integer(0x401, (ulong)Interlocked.Read(ref stats.Uploaded)),
            EcTag.Integer(0x40c, (ulong)Math.Max(0, stats.Queued)));
    }

    private EcTag DownloadTag(Item i)
    {
        var status = i.Manager?.Status();
        long done = i.Complete ? i.Link.Size : i.File?.BytesDone ?? 0;
        byte state = i.Complete ? (byte)9 : i.Paused ? (byte)7 : i.NoSpace ? (byte)5 : i.Error is not null ? (byte)4 : (byte)0;
        ulong speed = i.Paused || i.Complete ? 0 : (ulong)(status?.Speed ?? 0);
        return EcTag.Integer(0x300, i.EcId, 4) with
        {
            Children =
            [
                new EcTag(0x31e, 9, i.Link.Hash),
                EcTag.Text(0x301, i.Link.Name),
                EcTag.Integer(0x303, (ulong)i.Link.Size),
                EcTag.Integer(0x306, (ulong)done),
                EcTag.Integer(0x307, speed),
                EcTag.Integer(0x30a, (ulong)(status?.Sources - status?.Dead ?? 0)),
                EcTag.Integer(0x30d, (ulong)(status?.Downloading ?? 0)),
                EcTag.Integer(0x308, state),
                EcTag.Text(0x30e, i.Link.ToString()),
                // Propias del motor de mula (amuled no las tiene): partes verificadas, fuentes en cola, bytes corruptos y error.
                EcTag.Integer(0x2F2, (ulong)(i.Complete ? PartsOf(i.Link) : i.File?.DoneParts ?? 0)),
                EcTag.Integer(0x2F3, (ulong)PartsOf(i.Link)),
                EcTag.Integer(0x2F4, (ulong)(status?.Queued ?? 0)),
                EcTag.Integer(0x2F5, (ulong)(status?.Corrupted ?? 0)),
                .. i.Error is { } error ? [EcTag.Text(0x2F6, error)] : Array.Empty<EcTag>(),
                .. i.Manager?.Warning is { } warning ? [EcTag.Text(0x2F7, warning)] : Array.Empty<EcTag>(),
                .. i.Sequential && preview is not null ? [EcTag.Text(0x2FD, preview.UrlFor(i.Link))] : Array.Empty<EcTag>(),
                EcTag.Integer(0x2FE, i.Sequential ? 1ul : 0),
                EcTag.Integer(0x2E7, (ulong)(i.File?.InFlightBlocks ?? 0)),
                EcTag.Integer(0x2E9, (ulong)Math.Max(0, Interlocked.Read(ref library.Stats(i.Link).Uploaded))),
                .. FreeBytes(i) is { } freeBytes ? [EcTag.Integer(0x2E8, (ulong)freeBytes)] : Array.Empty<EcTag>(),
            ]
        };
    }

    private long? FreeBytes(Item i)
    {
        if (i.Complete) return null;
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(DestinationFor(i.Link.Name)))!).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Partes con datos (las que se ven en la ficha): un archivo de PARTSIZE exacto tiene una.</summary>
    private static int PartsOf(Ed2kFileLink link) => Math.Max(1, Mula.Ed2k.Tcp.Ed2kSourceSession.DataParts(link.Size));

    /// <summary>
    /// Un resultado de búsqueda. Además de lo de amuled: si ya está en Compartidos (0x2FA), duración · bitrate · códec de las
    /// etiquetas Media* de Kad (0x2F8) y PublishInfo, que en Kad es «nombres distintos · publicadores · confianza» (0x2FB);
    /// Kad no da el número de fuentes completas.
    /// </summary>
    private EcTag ResultTag(KadFileResult r)
    {
        var tags = new List<EcTag> { new EcTag(0x31e, 9, r.Hash), EcTag.Text(0x301, r.Name), EcTag.Integer(0x303, r.Size), EcTag.Integer(0x30a, r.Sources), EcTag.Integer(0x30d, 0) };
        if (library.Get(r.Hash) is { IsComplete: true }) tags.Add(EcTag.Integer(0x2FA, 1));
        if (MediaText(r) is { } media) tags.Add(EcTag.Text(0x2F8, media));
        if (FakeCheck.SuspiciousResult(r.Name, r.Size, r.Tags, r.Sources, r.Nodes, r.PublishInfo) is { } why) tags.Add(EcTag.Text(0x2F9, why));
        if (r.PublishInfo != 0)
            tags.Add(EcTag.Text(0x2FB, $"{r.PublishInfo >> 24} nombres · {(r.PublishInfo >> 16) & 0xFF} publicadores · confianza {(r.PublishInfo & 0xFFFF) / 100.0:0.00}"));
        return new EcTag(0x700, 9, r.Hash, [.. tags]);
    }

    private static string? MediaText(KadFileResult r)
    {
        ulong N(string name) => r.Tags.FirstOrDefault(t => t.Name == name)?.Int ?? 0;
        var parts = new List<string>();
        if (N(KadTagId.MediaLength) is var secs and > 0) parts.Add(TimeSpan.FromSeconds(secs).ToString(secs >= 3600 ? @"h\:mm\:ss" : @"m\:ss"));
        if (N(KadTagId.MediaBitrate) is var kbps and > 0) parts.Add($"{kbps} kbps");
        if (r.Tags.FirstOrDefault(t => t.Name == KadTagId.MediaCodec)?.Text is { Length: > 0 } codec) parts.Add(codec);
        return parts.Count > 0 ? string.Join(" · ", parts) : null;
    }

    private readonly SemaphoreSlim searchGate = new(1, 1);
    private Task? searchTask;

    /// <summary>
    /// Una búsqueda cada vez: se cancela la anterior y se espera a que termine (sale de KadNode.searches) antes de lanzar la
    /// nueva. Si no, /rebuscar con la misma palabra fallaría con «ya hay una búsqueda en marcha para ese objetivo».
    /// </summary>
    private async Task StartSearchAsync(string query)
    {
        // Validar antes de lanzar nada: sin palabras de 3 bytes no hay búsqueda Kad posible, y la interfaz debe saberlo ya.
        if (KadKeyword.Words(query).Count == 0) throw new ArgumentException("La búsqueda necesita al menos una palabra de 3 letras o más.");
        if (kad is null) throw new InvalidOperationException("Kad aún está arrancando; prueba en unos segundos.");
        await searchGate.WaitAsync(life.Token);
        try
        {
            searchCts?.Cancel();
            if (searchTask is { } previous)
            {
                try { await previous.WaitAsync(TimeSpan.FromSeconds(10), life.Token); }
                catch (TimeoutException) { Log("Búsqueda: la anterior no terminó en 10 s; se lanza la nueva igualmente."); }
            }
            results.Clear();
            var cts = searchCts = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
            var node = kad;
            searchTask = RunSearchAsync(node, query, cts);
        }
        finally { searchGate.Release(); }
    }

    private Task RunSearchAsync(KadNode node, string query, CancellationTokenSource cts) => Task.Run(async () =>
        {
            try
            {
                var (_, report) = await node.SearchKeywordAsync(query, TimeSpan.FromSeconds(20), token: cts.Token, onFile: f => results[f.HashHex] = f);
                Log($"Búsqueda «{query}»: {results.Count} archivos de {report.NodesAnswered} nodos");
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Log($"Búsqueda «{query}»: {e.Message}"); }
        });

    public async ValueTask DisposeAsync()
    {
        life.Cancel();
        foreach (var item in items.Values)
        {
            await StopAsync(item);
            if (item.File is { } f) await f.DisposeAsync();
        }
        if (uploads is not null) await uploads.DisposeAsync();
        if (preview is not null) await preview.DisposeAsync();
        credits.Save();
        if (kad is { Table.Count: > 0 }) NodesDat.Write(NodesPath, kad.Table.All());
        kad?.Dispose();
    }
}

/// <summary>Perfil del motor propio: <c>~/.mula/motor/mula.conf</c> con el mismo formato clave=valor que amule.conf.</summary>
sealed record OwnProfile(string Root, int EcPort, string EcPasswordHash, string IncomingDir, string TempDir, int KadPort, string? AmuleNodesDat,
    int TcpPort, uint MaxDownload, uint MaxUpload, int UploadSlots, IReadOnlyList<string> SharedDirs, string? AmuleKnownMet,
    IPAddress PreviewBind, int PreviewPort,
    IReadOnlyDictionary<MediaKind, string> KindDirs, string? OnCompleteUrl, string? OnCompleteCmd, string OnCompleteArgs, int WatchHours)
{
    public const int DefaultEcPort = 60780;
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".mula", "motor");
    public static string ConfigFile(string root) => Path.Combine(root, "mula.conf");

    /// <summary>
    /// Crea el perfil si no existe y añade las claves nuevas a uno antiguo. Las descargas terminadas van, por defecto, a la carpeta
    /// de completos de aMule Modern si la hay. El puerto TCP se elige al azar una vez (entre 20000 y 60000) y se guarda.
    /// </summary>
    public static OwnProfile Load(string root)
    {
        Directory.CreateDirectory(root);
        string conf = ConfigFile(root);
        string? amuleProfile = Engine.AmuleProfileDir();
        if (!File.Exists(conf))
        {
            string incoming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "mula");
            if (amuleProfile is not null && File.Exists(Path.Combine(amuleProfile, "amule.conf")))
            {
                var line = File.ReadAllLines(Path.Combine(amuleProfile, "amule.conf")).FirstOrDefault(l => l.StartsWith("IncomingDir="));
                if (line is { Length: > 12 } && Directory.Exists(line[12..].Replace('/', Path.DirectorySeparatorChar))) incoming = line[12..].Replace('/', Path.DirectorySeparatorChar);
            }
            string password = EcClient.Md5Hex(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
            File.WriteAllLines(conf,
            [
                "# Motor propio de mula. Mismo formato que amule.conf.",
                $"ECPort={DefaultEcPort}",
                $"ECPassword={password}",
                $"IncomingDir={incoming}",
                $"TempDir={Path.Combine(root, "temp")}",
                "KadPort=0",
            ]);
        }
        var lines = File.ReadAllLines(conf).ToList();
        string Value(string key) => lines.FirstOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..].Trim() ?? "";
        // Claves de la fase 6 en perfiles creados antes.
        var missing = new List<string>();
        if (Value("TcpPort") == "") missing.Add($"TcpPort={Random.Shared.Next(20000, 60000)}");
        if (Value("MaxDownload") == "") missing.Add("MaxDownload=0");
        if (Value("MaxUpload") == "") missing.Add("MaxUpload=0");
        if (Value("UploadSlots") == "") missing.Add("UploadSlots=6");
        if (Value("SharedDirs") == "") missing.Add("SharedDirs=");
        if (!lines.Any(l => l.StartsWith("VideoDir=", StringComparison.Ordinal)))
            missing.AddRange(["# Post-procesado: carpeta por tipo (vacía = IncomingDir); OnCompleteUrl recibe un POST JSON y OnCompleteCmd se lanza con MULA_FILE, MULA_NAME, MULA_HASH, MULA_SIZE y MULA_KIND",
                "VideoDir=", "AudioDir=", "BookDir=", "RomDir=", "OnCompleteUrl=", "OnCompleteCmd=", "OnCompleteArgs=", "# Búsquedas vigiladas: cada cuántas horas", "WatchHours=4"]);
        if (Value("PreviewPort") == "") missing.AddRange(["# Vista previa por HTTP del modo secuencial (/vista); PreviewPort=0 la desactiva", "PreviewBind=127.0.0.1", "PreviewPort=60790"]);
        if (missing.Count > 0)
        {
            File.AppendAllLines(conf, ["# Subida (fase 6): puerto TCP (ábrelo en el router para ser HighID), límites en KiB/s (0 = sin límite), huecos y carpetas extra separadas por ;", .. missing]);
            lines = File.ReadAllLines(conf).ToList();
        }
        var shared = Value("SharedDirs").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(Directory.Exists).ToList();
        string? knownMet = amuleProfile is null ? null : Path.Combine(amuleProfile, "known.met");
        var profile = new OwnProfile(root, int.Parse(Value("ECPort")), Value("ECPassword"), Value("IncomingDir"), Value("TempDir"),
            int.TryParse(Value("KadPort"), out int kp) ? kp : 0,
            amuleProfile is null ? null : Path.Combine(amuleProfile, "nodes.dat"),
            int.TryParse(Value("TcpPort"), out int tp) ? tp : 0,
            uint.TryParse(Value("MaxDownload"), out uint md) ? md : 0,
            uint.TryParse(Value("MaxUpload"), out uint mu) ? mu : 0,
            int.TryParse(Value("UploadSlots"), out int us) && us > 0 ? us : 6,
            shared, knownMet is not null && File.Exists(knownMet) ? knownMet : null,
            IPAddress.TryParse(Value("PreviewBind"), out var bind) ? bind : IPAddress.Loopback,
            int.TryParse(Value("PreviewPort"), out int pp) ? pp : 0,
            new Dictionary<MediaKind, string> { [MediaKind.Video] = Value("VideoDir"), [MediaKind.Audio] = Value("AudioDir"), [MediaKind.Book] = Value("BookDir"), [MediaKind.Rom] = Value("RomDir") }
                .Where(kv => kv.Value.Length > 0).ToDictionary(),
            Value("OnCompleteUrl") is { Length: > 0 } ocu ? ocu : null, Value("OnCompleteCmd") is { Length: > 0 } occ ? occ : null, Value("OnCompleteArgs"),
            int.TryParse(Value("WatchHours"), out int wh) && wh > 0 ? wh : 4);
        foreach (var dir in profile.KindDirs.Values) Directory.CreateDirectory(dir);
        Directory.CreateDirectory(profile.IncomingDir);
        Directory.CreateDirectory(profile.TempDir);
        return profile;
    }

    /// <summary>/limites desde la interfaz: se guardan para el próximo arranque.</summary>
    public void SaveLimits(uint down, uint up)
    {
        try
        {
            string conf = ConfigFile(Root);
            var lines = File.ReadAllLines(conf).Select(l =>
                l.StartsWith("MaxDownload=", StringComparison.Ordinal) ? $"MaxDownload={down}" :
                l.StartsWith("MaxUpload=", StringComparison.Ordinal) ? $"MaxUpload={up}" : l).ToList();
            File.WriteAllLines(conf, lines);
        }
        catch (IOException) { }
    }
}

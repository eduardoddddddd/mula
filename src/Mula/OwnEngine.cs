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

namespace Mula;

/// <summary>
/// Motor propio de mula (<c>mula servicio</c>): Kad, descargas con varias fuentes y un servidor EC en 127.0.0.1 que
/// imita la parte de amuled que usa la interfaz. Corre en segundo plano y sobrevive al cierre de la sesión SSH.
/// </summary>
sealed class OwnEngine : IAsyncDisposable
{
    public const string Version = "mula 0.2";

    private sealed record Saved(string Link, bool Paused, string? FinalPath);

    private sealed class Item(Ed2kFileLink link, uint ecId)
    {
        public readonly Ed2kFileLink Link = link;
        public readonly uint EcId = ecId;
        public bool Paused;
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
    private KadNode? kad;
    private uint nextEcId = 1;
    private uint limitDown, limitUp;

    // Búsqueda en curso
    private readonly ConcurrentDictionary<string, KadFileResult> results = new();
    private CancellationTokenSource? searchCts;

    private OwnEngine(OwnProfile profile)
    {
        this.profile = profile;
        userHash = Mula.Ed2k.Tcp.UserHash.LoadOrCreate(Path.Combine(profile.Root, "userhash"));
    }

    private string ListPath => Path.Combine(profile.Root, "descargas.json");
    private string NodesPath => Path.Combine(profile.Root, "nodes.dat");

    public static async Task<int> RunAsync(string profileDir)
    {
        var profile = OwnProfile.Load(profileDir);
        await using var engine = new OwnEngine(profile);
        var listener = new TcpListener(IPAddress.Loopback, profile.EcPort);
        try { listener.Start(); }
        catch (SocketException) { Console.Error.WriteLine($"mula servicio: el puerto EC {profile.EcPort} ya está ocupado (¿otro motor en marcha?)."); return 1; }
        engine.Log($"Motor propio en marcha · EC 127.0.0.1:{profile.EcPort} · completos en {profile.IncomingDir}");
        await engine.LoadListAsync();
        _ = Task.Run(engine.KadLoopAsync);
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

    // ---------------- Kad ----------------

    private async Task KadLoopAsync()
    {
        try
        {
            // ID Kad fijo entre arranques, como aMule (preferencesKad.dat): los demás nodos nos reconocen.
            string idPath = Path.Combine(profile.Root, "kadid");
            UInt128 id = File.Exists(idPath) && UInt128.TryParse(File.ReadAllText(idPath).Trim(), System.Globalization.NumberStyles.HexNumber, null, out var saved) ? saved : KadIo.RandomId();
            File.WriteAllText(idPath, KadIo.IdHex(id));
            var node = new KadNode(profile.KadPort, id);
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
                kad ??= node; // visible para búsquedas y descargas tras el primer arranque
                if (node.Table.Count > 0) NodesDat.Write(NodesPath, node.Table.All());
                await Task.Delay(node.Table.Count < 20 ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(10), life.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log("Kad: " + e.Message); }
    }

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
                var item = new Item((Ed2kFileLink)Ed2kLink.Parse(s.Link), nextEcId++) { Paused = s.Paused, FinalPath = s.FinalPath };
                items[item.Link.HashHex] = item;
                if (!item.Complete) await OpenAsync(item);
            }
            catch (Exception e) when (e is FormatException or IOException or InvalidDataException) { Log($"No pude recuperar {s.Link}: {e.Message}"); }
        }
        Log($"Cola recuperada: {items.Count} descargas");
    }

    private async Task SaveListAsync()
    {
        await listGate.WaitAsync();
        try
        {
            var list = items.Values.OrderBy(i => i.EcId).Select(i => new Saved(i.Link.ToString(), i.Paused, i.FinalPath)).ToList();
            string temp = ListPath + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, ListPath, overwrite: true);
        }
        finally { listGate.Release(); }
    }

    private async Task<string> AddAsync(string text)
    {
        if (Ed2kLink.Parse(text) is not Ed2kFileLink link) throw new FormatException("Solo se pueden añadir enlaces de archivo.");
        if (items.ContainsKey(link.HashHex)) return "Ya estaba en la cola.";
        var item = new Item(link, nextEcId++);
        items[link.HashHex] = item;
        await OpenAsync(item);
        await SaveListAsync();
        Log($"Añadido: {link.Name}");
        return "Añadido.";
    }

    private async Task OpenAsync(Item item)
    {
        item.File = await PartFile.OpenAsync(item.Link, profile.TempDir);
        if (!item.Paused) Start(item);
    }

    private void Start(Item item)
    {
        if (item.File is null || item.Task is { IsCompleted: false } || item.Complete) return;
        item.Cts = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        var cts = item.Cts;
        var file = item.File;
        item.Task = Task.Run(async () =>
        {
            try
            {
                // Kad tarda unos segundos en arrancar y el gestor lo necesita para buscar fuentes.
                for (int i = 0; i < 120 && kad is null; i++) await Task.Delay(500, cts.Token);
                var manager = new Ed2kDownload(file, userHash, kad)
                {
                    Log = m => { if (m.Contains("CORRUPTA") || m.StartsWith("Kad:")) Log($"{item.Link.Name}: {m}"); },
                };
                item.Manager = manager;
                if (!await manager.RunAsync(cts.Token)) return;
                item.FinalPath = await file.FinishAsync(profile.IncomingDir, cts.Token);
                await file.DisposeAsync();
                item.File = null;
                Log($"Completado: {item.Link.Name} → {item.FinalPath}");
                await SaveListAsync();
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                item.Error = e.Message;
                Log($"{item.Link.Name}: {e.Message}");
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

    private async Task<EcPacket> HandleAsync(EcPacket request)
    {
        switch (request.Operation)
        {
            case 0x0a: // estadísticas
            {
                ulong down = (ulong)items.Values.Sum(i => i.Manager?.Status().Speed ?? 0);
                return new(0x0c, EcTag.Integer(0x201, down), EcTag.Integer(0x200, 0), Network());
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
                StartSearch(query);
                return Ok();
            }
            case 0x27: searchCts?.Cancel(); return Ok();
            case 0x28:
                return new(0x28, results.Values.Select(r => new EcTag(0x700, 9, r.Hash,
                    new EcTag(0x31e, 9, r.Hash), EcTag.Text(0x301, r.Name), EcTag.Integer(0x303, r.Size), EcTag.Integer(0x30a, r.Sources), EcTag.Integer(0x30d, 0))).ToArray());
            case 0x2a:
            {
                string hash = Convert.ToHexString(request.Tags.FirstOrDefault()?.Data ?? []);
                if (!results.TryGetValue(hash, out var r)) return Fail("Ese resultado ya no está en la búsqueda.");
                await AddAsync(r.Link.ToString());
                return Ok();
            }
            case 0x2c: return new(0x2d);   // servidores: el motor propio solo usa Kad
            case 0x10: return new(0x22);   // compartidos: aún no compartimos (fase 6)
            case 0x23: case 0x48: case 0x49: case 0x2e: return Ok();
            case 0x35: return new(0x38, EcTag.Text(0, string.Join('\n', log)));
            case 0x37: return new(0x3a, EcTag.Text(0, ""));
            case 0x3f:
                return new(0x3f, new EcTag(0x1300, 1, [], EcTag.Integer(0x1303, limitDown, 4), EcTag.Integer(0x1304, limitUp, 4), EcTag.Integer(0x130e, 1)));
            case 0x40:
            {
                var conn = request.Find(0x1300);
                if (conn?.Find(0x1303) is { } d) limitDown = (uint)d.Number;
                if (conn?.Find(0x1304) is { } u) limitUp = (uint)u.Number;
                return Ok();
            }
            case 0x08: return Ok();
            case 0x2f: case 0x30: case 0x31:
                return Fail("El motor propio de mula usa solo Kad: no hay servidores eD2k.");
            default:
                return Fail($"Operación EC 0x{request.Operation:X2} no disponible en el motor propio.");
        }
    }

    private EcTag Network()
    {
        // bit 2: Kad conectado; bit 4: Kad en marcha. eD2k (servidores) nunca.
        ulong flags = (kad is { Table.Count: >= 10 } ? 4ul : 0) | (kad is not null ? 16ul : 0);
        return EcTag.Integer(5, flags);
    }

    private EcTag DownloadTag(Item i)
    {
        var status = i.Manager?.Status();
        long done = i.Complete ? i.Link.Size : i.File?.BytesDone ?? 0;
        byte state = i.Complete ? (byte)9 : i.Paused ? (byte)7 : i.Error is not null ? (byte)4 : (byte)0;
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
            ]
        };
    }

    private void StartSearch(string query)
    {
        if (kad is null) throw new InvalidOperationException("Kad aún está arrancando; prueba en unos segundos.");
        searchCts?.Cancel();
        results.Clear();
        var cts = searchCts = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        var node = kad;
        _ = Task.Run(async () =>
        {
            try
            {
                var (_, report) = await node.SearchKeywordAsync(query, TimeSpan.FromSeconds(20), token: cts.Token, onFile: f => results[f.HashHex] = f);
                Log($"Búsqueda «{query}»: {results.Count} archivos de {report.NodesAnswered} nodos");
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Log($"Búsqueda «{query}»: {e.Message}"); }
        });
    }

    public async ValueTask DisposeAsync()
    {
        life.Cancel();
        foreach (var item in items.Values)
        {
            await StopAsync(item);
            if (item.File is { } f) await f.DisposeAsync();
        }
        if (kad is { Table.Count: > 0 }) NodesDat.Write(NodesPath, kad.Table.All());
        kad?.Dispose();
    }
}

/// <summary>Perfil del motor propio: <c>~/.mula/motor/mula.conf</c> con el mismo formato clave=valor que amule.conf.</summary>
sealed record OwnProfile(string Root, int EcPort, string EcPasswordHash, string IncomingDir, string TempDir, int KadPort, string? AmuleNodesDat)
{
    public const int DefaultEcPort = 60780;
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".mula", "motor");
    public static string ConfigFile(string root) => Path.Combine(root, "mula.conf");

    /// <summary>Crea el perfil si no existe. Las descargas terminadas van, por defecto, a la carpeta de completos de aMule Modern si la hay.</summary>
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
        var lines = File.ReadAllLines(conf);
        string Value(string key) => lines.FirstOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..].Trim() ?? "";
        var profile = new OwnProfile(root, int.Parse(Value("ECPort")), Value("ECPassword"), Value("IncomingDir"), Value("TempDir"),
            int.TryParse(Value("KadPort"), out int kp) ? kp : 0,
            amuleProfile is null ? null : Path.Combine(amuleProfile, "nodes.dat"));
        Directory.CreateDirectory(profile.IncomingDir);
        Directory.CreateDirectory(profile.TempDir);
        return profile;
    }
}

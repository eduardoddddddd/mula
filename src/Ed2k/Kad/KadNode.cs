using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace Mula.Ed2k.Kad;

public sealed record KadLookupResult(UInt128 Target, IReadOnlyList<KadContact> Closest, int Queried, int Responded, int Learned, TimeSpan Elapsed);

/// <summary>
/// Nodo Kad: tabla de enrutamiento, peticiones con respuesta (BOOTSTRAP, HELLO, PING, KADEMLIA2_REQ)
/// y respuestas a lo que nos piden. Sin cifrado UDP (fase 6).
/// </summary>
public sealed class KadNode : IDisposable
{
    private readonly KadSocket socket;
    private readonly ConcurrentDictionary<(IPEndPoint, byte, UInt128), TaskCompletionSource<KadPacket>> pending = new();
    private readonly CancellationTokenSource life = new();
    private readonly Task dispatcher;

    public UInt128 Id { get; }
    public RoutingTable Table { get; }
    public int LocalPort => socket.LocalPort;
    public KadSocket Socket => socket;
    /// <summary>Mientras no haya prueba de cortafuegos (fase 6) decimos que estamos detrás de uno: así no nos meten en sus tablas.</summary>
    public bool UdpFirewalled { get; set; } = true;
    public bool TcpFirewalled { get; set; } = true;
    public ushort TcpPort { get; set; }
    /// <summary>Solo para pruebas en local: aceptar contactos con IP privada.</summary>
    public bool AllowPrivate { get; init; }
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(3);
    public int Unsolicited { get; private set; }

    public KadNode(int port = 0, UInt128? id = null, IPAddress? bind = null, bool allowPrivate = false)
    {
        Id = id ?? KadIo.RandomId();
        AllowPrivate = allowPrivate;
        Table = new RoutingTable(Id);
        socket = new KadSocket(port, bind) { DecryptId = Id };
        dispatcher = Task.Run(DispatchAsync);
    }

    public bool Acceptable(KadContact c) =>
        c.Id != Id && c.Version > 1 && c.UdpPort != 0 && (AllowPrivate || c.IsUsable);

    // ---------- peticiones ----------

    public async Task<KadPacket?> RequestAsync(IPEndPoint to, byte opcode, byte[] payload, byte answer, UInt128 tag = default, CancellationToken token = default)
    {
        var key = (KadWire.V4(to), answer, tag);
        var tcs = new TaskCompletionSource<KadPacket>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(key, tcs)) return null; // ya hay una igual en vuelo
        try
        {
            await socket.SendAsync(to, opcode, payload, token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, life.Token);
            timeout.CancelAfter(RequestTimeout);
            try { return await tcs.Task.WaitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        }
        finally { pending.TryRemove(key, out _); }
    }

    /// <summary>KADEMLIA2_BOOTSTRAP_REQ a cada semilla; mete en la tabla a quien conteste y a los contactos que dé.</summary>
    public async Task<IReadOnlyList<BootstrapResponse>> BootstrapAsync(IEnumerable<KadContact> seeds, int parallel = 16, CancellationToken token = default)
    {
        var responses = new ConcurrentBag<BootstrapResponse>();
        await Parallel.ForEachAsync(seeds.DistinctBy(s => s.UdpEndPoint), new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = token }, async (seed, ct) =>
        {
            var packet = await RequestAsync(seed.UdpEndPoint, KadOp.BootstrapReq, [], KadOp.BootstrapRes, token: ct);
            if (packet is null) { Table.Fail(seed.Id); return; }
            BootstrapResponse res;
            try { res = BootstrapResponse.Parse(packet.Payload, seed.UdpEndPoint); }
            catch (Exception e) when (e is EndOfStreamException or InvalidDataException) { return; }
            responses.Add(res);
            if (Acceptable(res.Sender)) Table.Add(res.Sender);
            foreach (var c in res.Contacts.Where(Acceptable)) Table.Add(c);
        });
        return responses.ToList();
    }

    public async Task<KadHello?> HelloAsync(KadContact contact, CancellationToken token = default)
    {
        var mine = KadHello.Mine(Id, TcpPort, UdpFirewalled, TcpFirewalled).Encode();
        var packet = await RequestAsync(contact.UdpEndPoint, KadOp.HelloReq, mine, KadOp.HelloRes, token: token);
        if (packet is null) { Table.Fail(contact.Id); return null; }
        KadHello hello;
        try { hello = KadHello.Parse(packet.Payload); }
        catch (InvalidDataException) { return null; }
        if (!hello.UdpFirewalled)
            Table.Add(contact with { Id = hello.Id, TcpPort = hello.TcpPort, Version = hello.Version, Verified = true });
        return hello;
    }

    /// <summary>PING → PONG, que trae el puerto UDP con el que nos ve el otro (útil para saber si hay NAT).</summary>
    public async Task<ushort?> PingAsync(KadContact contact, CancellationToken token = default)
    {
        var packet = await RequestAsync(contact.UdpEndPoint, KadOp.Ping, [], KadOp.Pong, token: token);
        return packet is { Payload.Length: >= 2 } ? BitConverter.ToUInt16(packet.Payload) : null;
    }

    public async Task<IReadOnlyList<KadContact>?> FindNodeAsync(KadContact contact, UInt128 target, CancellationToken token = default)
    {
        var req = new KadFindRequest(KadFindRequest.FindNode, target, contact.Id).Encode();
        var packet = await RequestAsync(contact.UdpEndPoint, KadOp.Req, req, KadOp.Res, target, token);
        if (packet is null) return null;
        try { return KadFindResponse.Parse(packet.Payload).Contacts.Where(Acceptable).ToList(); }
        catch (InvalidDataException) { return null; }
    }

    /// <summary>
    /// Búsqueda iterativa de Kademlia: mantiene <paramref name="alpha"/> peticiones en vuelo hacia los nodos más cercanos
    /// aún sin preguntar y termina cuando los <paramref name="k"/> más cercanos vivos ya han contestado.
    /// </summary>
    public async Task<KadLookupResult> LookupAsync(UInt128 target, int k = 10, int alpha = 3, int maxQueries = 200, CancellationToken token = default)
    {
        var watch = Stopwatch.StartNew();
        var known = new Dictionary<UInt128, KadContact>();
        foreach (var c in Table.Closest(target, k * 3)) known[c.Id] = c;
        var queried = new HashSet<UInt128>();
        var responded = new HashSet<UInt128>();
        var failed = new HashSet<UInt128>();
        var inflight = new Dictionary<Task<IReadOnlyList<KadContact>?>, KadContact>();
        int learned = 0;

        while (true)
        {
            if (queried.Count < maxQueries)
            {
                var next = known.Values.Where(c => !failed.Contains(c.Id)).OrderBy(c => c.Id ^ target).Take(k)
                    .Where(c => !queried.Contains(c.Id)).Take(alpha - inflight.Count);
                foreach (var c in next)
                {
                    queried.Add(c.Id);
                    inflight[FindNodeAsync(c, target, token)] = c;
                }
            }
            if (inflight.Count == 0) break;

            var done = await Task.WhenAny(inflight.Keys);
            var asked = inflight[done];
            inflight.Remove(done);
            var contacts = await done;
            if (contacts is null)
            {
                failed.Add(asked.Id);
                Table.Fail(asked.Id);
                continue;
            }
            responded.Add(asked.Id);
            Table.Add(asked with { Verified = true }); // contestó desde esa IP a una petición dirigida a su ID
            foreach (var c in contacts)
            {
                if (known.TryAdd(c.Id, c)) learned++;
                Table.Add(c);
            }
        }

        var closest = known.Values.Where(c => responded.Contains(c.Id)).OrderBy(c => c.Id ^ target).Take(k).ToList();
        return new KadLookupResult(target, closest, queried.Count, responded.Count, learned, watch.Elapsed);
    }

    // ---------- búsquedas (fase 3) ----------

    /// <summary>Nodos que pueden guardar un objetivo: los que comparten al menos 8 bits con él (SEARCHTOLERANCE = 2^24).</summary>
    public const int ToleranceBits = 8;

    private readonly ConcurrentDictionary<UInt128, System.Threading.Channels.Channel<(IPEndPoint From, KadSearchResponse Response)>> searches = new();

    /// <summary>Índice local de lo que respondemos a SEARCH_KEY_REQ y SEARCH_SOURCE_REQ (de momento solo lo usan las pruebas).</summary>
    public ConcurrentDictionary<UInt128, List<(UInt128 Answer, IReadOnlyList<KadTag> Tags)>> Index { get; } = new();

    /// <summary>
    /// Búsqueda por palabra: localiza los nodos responsables de la palabra más larga, les manda SEARCH_KEY_REQ
    /// (con el resto de palabras como filtro) y junta los resultados durante <paramref name="collect"/>.
    /// </summary>
    public async Task<(IReadOnlyList<KadFileResult> Files, KadSearchReport Report)> SearchKeywordAsync(string query, TimeSpan collect, int nodes = 12, CancellationToken token = default, Action<KadFileResult>? onFile = null)
    {
        var (keyword, rest) = KadKeyword.Choose(KadKeyword.Words(query));
        var target = KadKeyword.Hash(keyword);
        var request = KadSearchResponse.KeywordRequest(target, KadKeyword.Terms(rest));
        var files = new Dictionary<string, KadFileResult>();
        var report = await RunSearchAsync(keyword, target, KadOp.SearchKeyReq, request, collect, nodes, (answer, tags) =>
        {
            if (KadFileResult.From(answer, tags) is not { } f) return;
            // Filtro local también: un nodo puede ignorar el filtro y mandarnos de todo.
            if (rest.Any(w => !f.Name.Contains(w, StringComparison.OrdinalIgnoreCase)) || !f.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return;
            var merged = files.TryGetValue(f.HashHex, out var seen)
                ? seen with { Sources = Math.Max(seen.Sources, f.Sources), Nodes = seen.Nodes + 1 }
                : f;
            files[f.HashHex] = merged;
            onFile?.Invoke(merged);
        }, token);
        return (files.Values.OrderByDescending(f => f.Sources).ThenByDescending(f => f.Nodes).ToList(), report);
    }

    /// <summary>Fuentes de un archivo: SEARCH_SOURCE_REQ a los nodos responsables de su hash.</summary>
    public async Task<(IReadOnlyList<KadSourceResult> Sources, KadSearchReport Report)> FindSourcesAsync(byte[] fileHash, ulong size, TimeSpan collect, int nodes = 12, CancellationToken token = default)
    {
        var target = KadIo.FromHash(fileHash);
        var sources = new Dictionary<string, KadSourceResult>();
        var report = await RunSearchAsync(Convert.ToHexString(fileHash), target, KadOp.SearchSourceReq, KadSearchResponse.SourceRequest(target, size), collect, nodes, (answer, tags) =>
        {
            if (KadSourceResult.From(answer, tags) is { } s) sources[Convert.ToHexString(s.UserHash) + s.Address] = s;
        }, token);
        return (sources.Values.OrderByDescending(s => s.Direct).ToList(), report);
    }

    private async Task<KadSearchReport> RunSearchAsync(string label, UInt128 target, byte opcode, byte[] request, TimeSpan collect, int nodes,
        Action<UInt128, IReadOnlyList<KadTag>> onEntry, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var inbox = System.Threading.Channels.Channel.CreateUnbounded<(IPEndPoint, KadSearchResponse)>();
        if (!searches.TryAdd(target, inbox)) throw new InvalidOperationException("Ya hay una búsqueda en marcha para ese objetivo.");
        try
        {
            var lookup = await LookupAsync(target, k: Math.Max(nodes, 10), token: token);
            var holders = lookup.Closest.Where(c => RoutingTable.SharedPrefix(c.Id, target) >= ToleranceBits || AllowPrivate).Take(nodes).ToList();
            foreach (var c in holders) await socket.SendAsync(c.UdpEndPoint, opcode, request, token);

            var answered = new HashSet<IPEndPoint>();
            int packets = 0;
            using var window = CancellationTokenSource.CreateLinkedTokenSource(token, life.Token);
            window.CancelAfter(collect);
            try
            {
                while (await inbox.Reader.WaitToReadAsync(window.Token))
                    while (inbox.Reader.TryRead(out var item))
                    {
                        packets++;
                        answered.Add(item.Item1);
                        foreach (var (answer, tags) in item.Item2.Entries) onEntry(answer, tags);
                    }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            return new KadSearchReport(label, target, holders.Count, answered.Count, packets, watch.Elapsed);
        }
        finally { searches.TryRemove(target, out _); }
    }

    // ---------- lo que llega ----------

    private async Task DispatchAsync()
    {
        var reader = socket.Inbox;
        try
        {
            while (await reader.WaitToReadAsync(life.Token))
                while (reader.TryRead(out var item))
                {
                    try { await HandleAsync(item.From, item.Packet); }
                    catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { }
                }
        }
        catch (OperationCanceledException) { }
    }

    private async Task HandleAsync(IPEndPoint from, KadPacket packet)
    {
        UInt128 tag = packet.Opcode == KadOp.Res && packet.Payload.Length >= 16
            ? KadWire.Parse(packet.Payload, r => r.ReadKadId()) : default;
        if (pending.TryGetValue((from, packet.Opcode, tag), out var waiter))
        {
            waiter.TrySetResult(packet);
            return;
        }

        if (packet.Opcode == KadOp.SearchRes)
        {
            var response = KadSearchResponse.Parse(packet.Payload);
            if (searches.TryGetValue(response.Target, out var listener)) listener.Writer.TryWrite((from, response));
            return;
        }

        Unsolicited++;
        switch (packet.Opcode)
        {
            case KadOp.SearchKeyReq or KadOp.SearchSourceReq:
            {
                var target = KadWire.Parse(packet.Payload, r => r.ReadKadId());
                if (!Index.TryGetValue(target, out var entries) || entries.Count == 0) break;
                // SendValidKeywordResult agrupa los resultados en paquetes; para el índice de pruebas basta con uno.
                var res = new KadSearchResponse(Id, target, entries.Take(50).ToList());
                await socket.SendAsync(from, KadOp.SearchRes, res.Encode(), life.Token);
                break;
            }
            case KadOp.Ping:
                await socket.SendAsync(from, KadOp.Pong, KadWire.Pong((ushort)from.Port), life.Token);
                break;
            case KadOp.HelloReq:
            {
                var hello = KadHello.Parse(packet.Payload);
                await socket.SendAsync(from, KadOp.HelloRes, KadHello.Mine(Id, TcpPort, UdpFirewalled, TcpFirewalled).Encode(), life.Token);
                var contact = new KadContact(hello.Id, from.Address, hello.InternalUdpPort ?? (ushort)from.Port, hello.TcpPort, hello.Version);
                if (!hello.UdpFirewalled && Acceptable(contact)) Table.Add(contact);
                break;
            }
            case KadOp.Req:
            {
                var req = KadFindRequest.Parse(packet.Payload);
                if (req.Receiver != Id) break; // nos confunde con otro nodo: aMule tampoco contesta
                var closest = Table.Closest(req.Target, Math.Min((int)req.Type, 32));
                await socket.SendAsync(from, KadOp.Res, new KadFindResponse(req.Target, closest).Encode(), life.Token);
                break;
            }
            case KadOp.BootstrapReq:
            {
                var some = Table.All().OrderBy(_ => Random.Shared.Next()).Take(20).ToList();
                var payload = KadWire.Build(w =>
                {
                    w.WriteKadId(Id);
                    w.Write(TcpPort);
                    w.Write(KadOp.Version);
                    w.Write((ushort)some.Count);
                    foreach (var c in some) KadWire.WriteContact(w, c);
                });
                await socket.SendAsync(from, KadOp.BootstrapRes, payload, life.Token);
                break;
            }
        }
    }

    public void Dispose()
    {
        life.Cancel();
        socket.Dispose();
        try { dispatcher.Wait(TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
        life.Dispose();
    }
}

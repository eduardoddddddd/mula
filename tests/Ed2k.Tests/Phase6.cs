using System.Diagnostics;
using System.Net;
using System.Text;
using Mula.Ed2k;
using Mula.Ed2k.Download;
using Mula.Ed2k.Kad;
using Mula.Ed2k.Share;
using Mula.Ed2k.Tcp;
using Mula.Ed2k.Upload;

/// <summary>Fase 6: subir (mula → mula), cola y huecos, límite de velocidad, partes a medias, known.met y publicación en Kad.</summary>
static class Phase6
{
    public static async Task RunAsync(Action<bool, string> check, string tempRoot, byte[] big, byte[] content)
    {
        string root = Path.Combine(tempRoot, "fase6");
        Directory.CreateDirectory(root);
        string bigPath = Path.Combine(root, "compartida", "grande.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(bigPath)!);
        await File.WriteAllBytesAsync(bigPath, big);
        var bigLink = new Ed2kFileLink("grande.bin", big.Length, Ed2kHash.Compute(big).FileHash);

        // --- Biblioteca: escanear, caché y known.met ---
        var logs = new List<string>();
        var lib = new SharedLibrary { Log = logs.Add };
        string cache = Path.Combine(root, "compartidos.json");
        await lib.ScanAsync([Path.GetDirectoryName(bigPath)!], cache);
        check(lib.Count == 1 && lib.Get(bigLink.Hash) is CompleteFile, "compartidos: el archivo de la carpeta se comparte con su hash");
        check(logs.Any(l => l.Contains("1 calculados")), "compartidos: la primera vez se calcula el hash");
        logs.Clear();
        var lib2 = new SharedLibrary { Log = logs.Add };
        await lib2.ScanAsync([Path.GetDirectoryName(bigPath)!], cache);
        check(lib2.Get(bigLink.Hash) is not null && logs.Any(l => l.Contains("0 calculados")), "compartidos: la segunda vez sale de la caché");

        string metPath = Path.Combine(root, "known.met");
        var bigSet = Ed2kHash.Compute(big);
        long mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(bigPath)).ToUnixTimeSeconds();
        await File.WriteAllBytesAsync(metPath, KadWire.Build(w =>
        {
            w.Write((byte)0x0E);
            w.Write(1u);
            w.Write((uint)mtime);
            w.Write(bigSet.FileHash);
            w.Write((ushort)bigSet.PartHashes.Count);
            foreach (var h in bigSet.PartHashes) w.Write(h);
            w.Write(2u);
            Ed2kTag.String(0x01, "grande.bin").Write(w);
            Ed2kTag.Integer(0x02, (uint)big.Length).Write(w);
        }));
        var known = KnownMet.TryRead(metPath);
        check(known is [{ Name: "grande.bin" }] && known[0].Hashes.FileHash.SequenceEqual(bigSet.FileHash), "known.met: nombre, tamaño y hashset");
        logs.Clear();
        await new SharedLibrary { Log = logs.Add }.ScanAsync([Path.GetDirectoryName(bigPath)!], Path.Combine(root, "otra-cache.json"), metPath);
        check(logs.Any(l => l.Contains("0 calculados, 1 de aMule")), "compartidos: sin caché, el hash sale de known.met de aMule");

        // --- Subida mula → mula, ofuscada ---
        var upHash = UserHash.New();
        var credits = new CreditStore();
        await using (var server = new Ed2kUploadServer(lib, upHash, credits, 0, IPAddress.Loopback))
        {
            server.Start();
            var me = UserHash.New();
            var pf = await PartFile.OpenAsync(bigLink, Path.Combine(root, "baja1"));
            var dl = new Ed2kDownload(pf, me) { ReplyTimeout = TimeSpan.FromSeconds(5), QueueWait = TimeSpan.FromSeconds(5) };
            dl.AddSource(new Ed2kSource(new IPEndPoint(IPAddress.Loopback, server.Port), upHash, 0x01));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            bool done = await dl.RunAsync(cts.Token);
            string final = await pf.FinishAsync(Path.Combine(root, "baja1", "completos"));
            check(done && File.ReadAllBytes(final).SequenceEqual(big), "subida mula → mula: archivo idéntico");
            check(dl.Sources.Single().Detail is not null && server.TotalUploaded >= big.Length, $"subida: {server.TotalUploaded / 1048576.0:0.0} MB servidos");
            var stats = lib.Stats(bigLink);
            check(stats.Requests >= 1 && stats.Uploaded >= big.Length, "compartidos: peticiones y bytes subidos por archivo");
            check(credits.Get(me).Uploaded >= big.Length, "créditos: lo subido queda apuntado al hash del otro");
            await pf.DisposeAsync();
        }

        // --- Límite de subida ---
        string contentPath = Path.Combine(root, "limite", "pequeña.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(contentPath)!);
        await File.WriteAllBytesAsync(contentPath, content);
        var smallLib = new SharedLibrary();
        await smallLib.ScanAsync([Path.GetDirectoryName(contentPath)!], Path.Combine(root, "limite.json"));
        var contentLink = new Ed2kFileLink("pequeña.bin", content.Length, Ed2kHash.Compute(content).FileHash);
        await using (var server = new Ed2kUploadServer(smallLib, UserHash.New(), new CreditStore(), 0, IPAddress.Loopback))
        {
            server.Limiter.BytesPerSecond = 4 * 1024 * 1024;
            server.Start();
            var pf = await PartFile.OpenAsync(contentLink, Path.Combine(root, "limite", "baja"));
            var dl = new Ed2kDownload(pf, UserHash.New()) { ReplyTimeout = TimeSpan.FromSeconds(5), QueueWait = TimeSpan.FromSeconds(5) };
            dl.AddSource(new Ed2kSource(new IPEndPoint(IPAddress.Loopback, server.Port)));
            var clock = Stopwatch.StartNew();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            bool done = await dl.RunAsync(cts.Token);
            double secs = clock.Elapsed.TotalSeconds, expected = content.Length / (4.0 * 1024 * 1024);
            check(done && secs >= expected * 0.85 && secs < expected * 2, $"límite de subida de 4 MiB/s: {content.Length / 1048576.0:0.0} MiB en {secs:0.0} s (≈{expected:0.0} s)");
            await pf.DisposeAsync();
        }

        // --- Partes a medias: se comparten solo las verificadas ---
        await using (var fake = new FakeUploader(big) { Available = [true, false, true, false] })
        {
            var half = await PartFile.OpenAsync(bigLink, Path.Combine(root, "medias"));
            var first = new Ed2kDownload(half, UserHash.New()) { ReplyTimeout = TimeSpan.FromSeconds(5), QueueWait = TimeSpan.FromSeconds(5) };
            first.AddSource(fake.Source());
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
                try { await first.RunAsync(cts.Token); } catch (OperationCanceledException) { }
            check(half.IsPartDone(0) && half.IsPartDone(2) && !half.IsPartDone(1), "a medias: tiene las partes 1 y 3");
            var partialLib = new SharedLibrary();
            partialLib.Add(half);
            await using var server = new Ed2kUploadServer(partialLib, UserHash.New(), new CreditStore(), 0, IPAddress.Loopback);
            server.Start();
            var second = await PartFile.OpenAsync(bigLink, Path.Combine(root, "medias2"));
            var dl = new Ed2kDownload(second, UserHash.New()) { ReplyTimeout = TimeSpan.FromSeconds(5), QueueWait = TimeSpan.FromSeconds(5) };
            dl.AddSource(new Ed2kSource(new IPEndPoint(IPAddress.Loopback, server.Port)));
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
                try { await dl.RunAsync(cts.Token); } catch (OperationCanceledException) { }
            check(second.IsPartDone(0) && second.IsPartDone(2) && !second.IsPartDone(1) && !second.IsPartDone(3),
                $"a medias: quien baja de nosotros recibe solo las partes verificadas ({second.DoneParts}/{second.PartCount})");
            await second.DisposeAsync();
            await half.DisposeAsync();
        }

        // --- Cola con un hueco: dos que bajan a la vez; al agotar su hueco, el otro entra. B nos deja de preguntar y le llamamos. ---
        await using (var server = new Ed2kUploadServer(lib, upHash, new CreditStore(), 0, IPAddress.Loopback)
        { Slots = 1, SessionLimit = 4 * 1024 * 1024, Log = s => { lock (logs) logs.Add(s); } })
        {
            logs.Clear();
            server.Limiter.BytesPerSecond = 4 * 1024 * 1024; // un hueco de 4 MiB dura ~1 s: da tiempo a que B cuelgue
            server.Start();
            var hashA = UserHash.New();
            var hashB = UserHash.New();
            var pfA = await PartFile.OpenAsync(bigLink, Path.Combine(root, "colaA"));
            var pfB = await PartFile.OpenAsync(bigLink, Path.Combine(root, "colaB"));
            // B escucha en su propio puerto: el que sube le llamará cuando le toque.
            await using var listenB = new Ed2kUploadServer(new SharedLibrary(), hashB, new CreditStore(), 0, IPAddress.Loopback);
            var dlA = new Ed2kDownload(pfA, hashA) { ReplyTimeout = TimeSpan.FromSeconds(5), QueueWait = TimeSpan.FromSeconds(3), Reask = TimeSpan.FromSeconds(2) };
            listenB.Start();
            var dlB = new Ed2kDownload(pfB, hashB) { ReplyTimeout = TimeSpan.FromSeconds(5), QueueWait = TimeSpan.FromMilliseconds(200), Reask = TimeSpan.FromMinutes(10), MyTcpPort = (ushort)listenB.Port };
            listenB.OnUploadAccepted = dlB.TryAcceptGrantAsync;
            var source = new Ed2kSource(new IPEndPoint(IPAddress.Loopback, server.Port), upHash, 0x01);
            dlA.AddSource(source);
            dlB.AddSource(source);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var runA = dlA.RunAsync(cts.Token);
            await Task.Delay(300);
            var runB = dlB.RunAsync(cts.Token);
            bool[] both;
            try { both = await Task.WhenAll(runA, runB); } catch (OperationCanceledException) { both = [runA.IsCompletedSuccessfully && runA.Result, runB.IsCompletedSuccessfully && runB.Result]; }
            check(both is [true, true], $"cola de un hueco: los dos terminan ({pfA.DoneParts}/{pfA.PartCount} y {pfB.DoneParts}/{pfB.PartCount})");
            string[] snapshot;
            lock (logs) snapshot = [.. logs];
            if (Environment.GetEnvironmentVariable("MULA_TEST_LOG") is not null) foreach (var l in snapshot) Console.WriteLine("  · " + l);
            check(snapshot.Count(l => l.Contains("agotó su hueco")) >= 2, $"cola: los huecos rotan al llegar al límite de sesión ({snapshot.Count(l => l.Contains("agotó su hueco"))} rotaciones)");
            check(snapshot.Any(l => l.Contains("le llamamos nosotros")), "cola: a quien no está conectado le llamamos para darle el hueco");
            string fa = await pfA.FinishAsync(Path.Combine(root, "colaA", "ok")), fb = await pfB.FinishAsync(Path.Combine(root, "colaB", "ok"));
            check(File.ReadAllBytes(fa).SequenceEqual(big) && File.ReadAllBytes(fb).SequenceEqual(big), "cola: los dos archivos son idénticos");
            await pfA.DisposeAsync();
            await pfB.DisposeAsync();
        }

        // --- Créditos ---
        var cs = new CreditStore();
        var giver = UserHash.New();
        cs.AddDownloaded(giver, 50 * 1048576);
        cs.AddUploaded(giver, 10 * 1048576);
        check(Math.Abs(cs.Modifier(giver) - Math.Sqrt(52)) < 0.01, "créditos: min(2·50/10, √(50+2)) = √52");
        check(cs.Modifier(UserHash.New()) == 1, "créditos: un desconocido tiene modificador 1");

        // --- Rarest first: con una parte que solo tiene una fuente, se empieza por ella ---
        {
            var pf = await PartFile.OpenAsync(bigLink, Path.Combine(root, "raras"));
            check(pf.TrySetHashSet(bigSet.PartHashes), "rareza: hashset aceptado");
            pf.Availability = part => part == 2 ? 1 : 5;
            bool[] all = [true, true, true, true];
            bool alwaysRare = true;
            for (int i = 0; i < 20; i++)
            {
                var b = pf.Reserve(all)!;
                alwaysRare &= b.Part == 2;
                pf.Release(b);
            }
            check(alwaysRare, "rareza: sin partes empezadas, siempre la más rara (la 3, con una fuente)");
            pf.Availability = _ => 3;
            var picked = new HashSet<int>();
            for (int i = 0; i < 40; i++) { var b = pf.Reserve(all)!; picked.Add(b.Part); pf.Release(b); }
            check(picked.Count >= 3, $"rareza: si todas son iguales, al azar ({picked.Count} partes distintas)");
            await pf.DisposeAsync();
        }

        // --- Intercambio de fuentes: formato SX1 v1, v3 y v4, y descarga que descubre una segunda fuente ---
        {
            var src = new Ed2kSource(new IPEndPoint(IPAddress.Parse("80.1.2.3"), 4662), UserHash.New(), 0x03);
            var low = new Ed2kSource(new IPEndPoint(IPAddress.Parse("0.0.1.2"), 4662));
            var (h4, l4) = SourceExchange.Parse(SourceExchange.Answer(bigLink.Hash, [src, low], 4));
            check(h4.SequenceEqual(bigLink.Hash) && l4 is [{ CryptOptions: 0x03 }] && l4[0].EndPoint.Equals(src.EndPoint) && l4[0].UserHash!.SequenceEqual(src.UserHash!),
                "intercambio v4: IP, puerto, hash y cifrado; la LowID se descarta");
            check(SourceExchange.Parse(SourceExchange.Answer(bigLink.Hash, [src], 3)).Sources is [{ CryptOptions: 0 }] l3 && l3[0].EndPoint.Equals(src.EndPoint), "intercambio v3: ID híbrido");
            check(SourceExchange.Parse(SourceExchange.Answer(bigLink.Hash, [src], 1)).Sources is [{ UserHash: null }] l1 && l1[0].EndPoint.Equals(src.EndPoint), "intercambio v1: IP en orden de red");
            var answer = SourceExchange.Answer(bigLink.Hash, [src], 4);
            check(answer.Length == 16 + 2 + 29 && answer[18..22].SequenceEqual(new byte[] { 3, 2, 1, 80 }), "intercambio v4: 29 bytes por fuente e ID = IP en orden de host");

            await using var other = new FakeUploader(big);
            await using var server = new Ed2kUploadServer(lib, UserHash.New(), new CreditStore(), 0, IPAddress.Loopback) { SourcesFor = (_, _) => [other.Source()] };
            server.Limiter.BytesPerSecond = 3 * 1024 * 1024;
            server.Start();
            var pf = await PartFile.OpenAsync(bigLink, Path.Combine(root, "intercambio"));
            var dl = new Ed2kDownload(pf, UserHash.New()) { ReplyTimeout = TimeSpan.FromSeconds(5), QueueWait = TimeSpan.FromSeconds(5) };
            dl.AddSource(new Ed2kSource(new IPEndPoint(IPAddress.Loopback, server.Port)), "enlace");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            bool done = await dl.RunAsync(cts.Token);
            check(done && dl.SourcesFromExchange == 1 && dl.Sources.Any(s => s.Origin == "intercambio"), "intercambio: la primera fuente nos pasa otra");
            check(other.BytesSent > big.Length / 3, $"intercambio: la fuente nueva aporta ({other.BytesSent / 1048576.0:0.0} MB de {big.Length / 1048576.0:0.0})");
            string final = await pf.FinishAsync(Path.Combine(root, "intercambio", "ok"));
            check(File.ReadAllBytes(final).SequenceEqual(big), "intercambio: archivo idéntico");
            await pf.DisposeAsync();
        }

        // --- Compresión al subir: un archivo que se comprime bien viaja en OP_COMPRESSEDPART ---
        {
            var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 400_000).Select(i => $"línea {i % 977} de un registro muy repetitivo\n")));
            string textPath = Path.Combine(root, "texto", "registro.log");
            Directory.CreateDirectory(Path.GetDirectoryName(textPath)!);
            await File.WriteAllBytesAsync(textPath, text);
            var textLib = new SharedLibrary();
            await textLib.ScanAsync([Path.GetDirectoryName(textPath)!], Path.Combine(root, "texto.json"));
            var textLink = new Ed2kFileLink("registro.log", text.Length, Ed2kHash.Compute(text).FileHash);
            await using var server = new Ed2kUploadServer(textLib, UserHash.New(), new CreditStore(), 0, IPAddress.Loopback);
            server.Start();
            var pf = await PartFile.OpenAsync(textLink, Path.Combine(root, "texto", "baja"));
            var dl = new Ed2kDownload(pf, UserHash.New()) { ReplyTimeout = TimeSpan.FromSeconds(5), QueueWait = TimeSpan.FromSeconds(5) };
            dl.AddSource(new Ed2kSource(new IPEndPoint(IPAddress.Loopback, server.Port)));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            bool done = await dl.RunAsync(cts.Token);
            string final = await pf.FinishAsync(Path.Combine(root, "texto", "ok"));
            check(done && File.ReadAllBytes(final).SequenceEqual(text), "compresión: archivo idéntico");
            check(server.TotalUploaded < text.Length / 4 && server.CompressionSaved > text.Length / 2,
                $"compresión: {text.Length / 1048576.0:0.0} MB enviados como {server.TotalUploaded / 1048576.0:0.00} MB");
            check(Ed2kUploadServer.AlreadyCompressed("peli.MKV") && !Ed2kUploadServer.AlreadyCompressed("registro.log"), "compresión: no se intenta con vídeo ni archivadores");
            await pf.DisposeAsync();
        }

        // --- Kad: publicar fuentes y palabras, y prueba de cortafuegos TCP, en una red simulada ---
        var rng = new Random(99);
        UInt128 Id() { var b = new byte[16]; rng.NextBytes(b); return KadIo.FromHash(b); }
        var net = Enumerable.Range(0, 12).Select(_ => new KadNode(0, Id(), IPAddress.Loopback, allowPrivate: true)
        { RequestTimeout = TimeSpan.FromMilliseconds(800), UdpFirewalled = false }).ToList();
        var testers = new List<Ed2kUploadServer>();
        try
        {
            KadContact Me(KadNode n) => new(n.Id, IPAddress.Loopback, (ushort)n.LocalPort, 0, KadOp.Version);
            foreach (var n in net) foreach (var o in net.Where(o => o != n)) n.Table.Add(Me(o));

            var owner = UserHash.New();
            int stored = await net[0].PublishSourceAsync(bigLink.Hash, bigLink.Size, owner, 4662, 0x01);
            check(stored >= 5, $"Kad: fuente publicada en {stored} nodos");
            var (sources, _) = await net[5].FindSourcesAsync(bigLink.Hash, (ulong)bigLink.Size, TimeSpan.FromMilliseconds(600));
            check(sources is [{ Direct: true, TcpPort: 4662, CryptOptions: 0x01 }] && sources[0].UserHash.SequenceEqual(owner) && sources[0].Address!.Equals(IPAddress.Loopback),
                "Kad: otro nodo encuentra la fuente publicada (IP del paquete, puerto y hash)");

            int keyed = await net[0].PublishKeywordAsync("grande", [new KadNode.PublishedFile(bigLink.Hash, "grande.bin", bigLink.Size, 1, "Pro")]);
            check(keyed >= 5, $"Kad: palabra publicada en {keyed} nodos");
            var (files, _) = await net[7].SearchKeywordAsync("grande", TimeSpan.FromMilliseconds(600));
            check(files is [{ Name: "grande.bin" }] && files[0].Hash.SequenceEqual(bigLink.Hash), "Kad: otro nodo encuentra el archivo por la palabra");

            // Cortafuegos: los demás nodos prueban nuestro TCP y confirman por TCP.
            var ours = new Ed2kUploadServer(new SharedLibrary(), owner, new CreditStore(), 0, IPAddress.Loopback);
            testers.Add(ours);
            var ack = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
            ours.OnFirewallAck = ep => ack.TrySetResult(ep);
            ours.Start();
            foreach (var n in net.Skip(1))
            {
                var t = new Ed2kUploadServer(new SharedLibrary(), UserHash.New(), new CreditStore(), 0, IPAddress.Loopback);
                testers.Add(t);
                n.TcpFirewallTester = (ep, hash, opts) => t.FirewallTestAsync(ep, hash ?? [], opts);
            }
            var ips = await net[0].RequestFirewallCheckAsync(owner, (ushort)ours.Port, 0x01, nodes: 3);
            bool acked = await Task.WhenAny(ack.Task, Task.Delay(5000)) == ack.Task;
            check(ips.Count >= 3 && ips.All(i => i.Equals(IPAddress.Loopback)) && net[0].PublicIp!.Equals(IPAddress.Loopback), $"Kad: FIREWALLED_RES con nuestra IP ({ips.Count} nodos)");
            check(acked, "Kad: un nodo conecta a nuestro TCP (ofuscado) y confirma con OP_KAD_FWTCPCHECK_ACK");
        }
        finally
        {
            foreach (var t in testers) await t.DisposeAsync();
            foreach (var n in net) n.Dispose();
        }
    }
}

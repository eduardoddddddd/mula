using System.Net;
using System.Text.Json;
using Mula.Ed2k;
using Mula.Ed2k.Download;
using Mula.Ed2k.Share;
using Mula.Ed2k.Tcp;
using Mula.Ed2k.Upload;

/// <summary>Arreglos tras la fase 6: caché, 64 bits, LowID, archivos de una parte, nombres repetidos y concurrencia de la cola.</summary>
static class Fixes6
{
    public static async Task RunAsync(Action<bool, string> check, string tempRoot, byte[] big, byte[] content)
    {
        string root = Path.Combine(tempRoot, "arreglos6");
        Directory.CreateDirectory(root);
        var bigLink = new Ed2kFileLink("grande.bin", big.Length, Ed2kHash.Compute(big).FileHash);

        // --- 1. Caché de compartidos: cortar el escaneo no borra lo que ya estaba ---
        {
            string folder = Path.Combine(root, "cache");
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(Path.Combine(folder, "a-viejo.bin"), content[..100_000]);
            string cache = Path.Combine(root, "cache.json");
            await new SharedLibrary().ScanAsync([folder], cache);
            for (int i = 1; i <= 7; i++) await File.WriteAllBytesAsync(Path.Combine(folder, $"n{i}.bin"), content[(i * 1000)..(i * 1000 + 50_000)]);
            using var cts = new CancellationTokenSource();
            int hashed = 0;
            var lib = new SharedLibrary { Log = l => { if (l.Contains("hash de") && ++hashed == 5) cts.Cancel(); } };
            bool cancelled = false;
            try { await lib.ScanAsync([folder], cache, token: cts.Token); } catch (OperationCanceledException) { cancelled = true; }
            var saved = JsonSerializer.Deserialize<List<JsonElement>>(File.ReadAllText(cache))!.Select(e => Path.GetFileName(e.GetProperty("Path").GetString())).ToHashSet();
            check(cancelled && saved.Contains("a-viejo.bin") && saved.Count == 6, $"caché: escaneo cortado tras 5 hashes nuevos; se guardan el viejo y los 5 ({saved.Count})");
            var logs = new List<string>();
            await new SharedLibrary { Log = logs.Add }.ScanAsync([folder], cache);
            check(logs.Any(l => l.Contains("8 archivos (2 calculados")), "caché: al repetir solo se calculan los 2 que faltaban");
        }

        // --- 2. Más de 4 GiB: el formato de 64 bits depende de los offsets ---
        {
            var hash = bigLink.Hash;
            var low = Ed2kSourceSession.BuildRequest(hash, [new BlockRange(1L << 31, (1L << 31) + 184_320)]);
            check(low.Opcode == Ed2kOp.RequestParts && low.Protocol == Ed2kOp.EdonkeyProt && low.Payload.Length == 16 + 24,
                "REQUESTPARTS de 32 bits para bloques por debajo de 4 GiB, aunque el archivo sea mayor");
            var high = Ed2kSourceSession.BuildRequest(hash, [new BlockRange(uint.MaxValue - 100_000, (long)uint.MaxValue + 84_320)]);
            check(high.Opcode == Ed2kOp.RequestPartsI64 && high.Protocol == Ed2kOp.EmuleProt && high.Payload.Length == 16 + 48, "REQUESTPARTS_I64 si algún offset pasa de 32 bits");
            check(Ed2kSourceSession.BuildRequest(hash, [new BlockRange(uint.MaxValue - 9, 1L << 32)]).Opcode == Ed2kOp.RequestPartsI64, "fin exclusivo justo en 4 GiB: ya no cabe en 32 bits");
            check(!Ed2kUploadServer.IsLargeRange(4_000_000_000, uint.MaxValue) && Ed2kUploadServer.IsLargeRange(uint.MaxValue - 10, 1L << 32), "subida: SENDINGPART_I64 solo para trozos más allá de 4 GiB");
            long fiveGiB = 5L << 30;
            var limited = Ed2kSourceSession.Within32Bits(Enumerable.Repeat(true, (int)(fiveGiB / Ed2kHash.PartSize + 1)).ToArray(), fiveGiB);
            check(limited[440] && !limited[441] && !limited[^1], "sin archivos grandes en el otro: no se le piden partes más allá de 4 GiB (de la 442 en adelante)");
        }

        // --- 3. LowID: sin puerto accesible, ID 1 y puerto 0; se consulta en cada sesión ---
        {
            var me = UserHash.New();
            check(Ed2kHello.Mine(me, "m").ClientId == 1 && Ed2kHello.Mine(me, "m", 4662).ClientId == 0, "saludo: ID 1 (LowID) sin puerto, ID 0 con puerto");
            await using var first = new FakeUploader(content) { DelayPerPacket = TimeSpan.FromMilliseconds(3) };
            await using var second = new FakeUploader(content);
            bool open = false;
            var pf = await PartFile.OpenAsync(new Ed2kFileLink("prueba.bin", content.Length, Ed2kHash.Compute(content).FileHash), Path.Combine(root, "lowid"));
            var dl = new Ed2kDownload(pf, me) { ReplyTimeout = TimeSpan.FromSeconds(5), QueueWait = TimeSpan.FromSeconds(5), MyTcpPort = 1, AdvertisedTcpPort = () => open ? (ushort)4662 : (ushort)0 };
            dl.AddSource(first.Source());
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var run = dl.RunAsync(cts.Token);
            for (int i = 0; i < 100 && first.LastHello is null; i++) await Task.Delay(50);
            open = true;
            dl.AddSource(second.Source());
            await run;
            check(first.LastHello is { ClientId: 1, Port: 0 }, "cerrado: la primera sesión saluda como LowID sin puerto");
            check(second.LastHello is { ClientId: 0, Port: 4662 }, "abierto: la siguiente sesión ya anuncia el puerto");
            await pf.DisposeAsync();
        }

        // --- 3b. Una descarga sin ninguna parte verificada no se ofrece ---
        {
            var empty = await PartFile.OpenAsync(bigLink, Path.Combine(root, "vacia"));
            empty.TrySetHashSet(Ed2kHash.Compute(big).PartHashes);
            var lib = new SharedLibrary();
            lib.Add(empty);
            await using var server = new Ed2kUploadServer(lib, UserHash.New(), new CreditStore(), 0, IPAddress.Loopback);
            server.Start();
            var other = await PartFile.OpenAsync(bigLink, Path.Combine(root, "vacia-otra"));
            var session = new Ed2kSourceSession(UserHash.New(), other, new Ed2kSource(new IPEndPoint(IPAddress.Loopback, server.Port))) { ReplyTimeout = TimeSpan.FromSeconds(5) };
            var res = await session.RunAsync(TimeSpan.FromSeconds(3));
            check(res.Outcome == SourceOutcome.NoFile && !Ed2kUploadServer.Servable(empty), $"parcial sin partes: «no tengo el archivo» ({res.Outcome})");
            await other.DisposeAsync();
            await empty.DisposeAsync();
        }

        // --- 4. Archivos de una parte: sin SETREQFILEID ---
        {
            var small = content[..600_000];
            await using var fake = new FakeUploader(small);
            var pf = await PartFile.OpenAsync(fake.Link, Path.Combine(root, "unaparte"));
            var res = await new Ed2kSourceSession(UserHash.New(), pf, fake.Source()) { ReplyTimeout = TimeSpan.FromSeconds(5) }.RunAsync(TimeSpan.FromSeconds(5));
            check(res.Outcome == SourceOutcome.FileComplete && fake.SetReqFileIdCount == 0, $"una parte: completa sin mandar SETREQFILEID ({res.Outcome}, {fake.SetReqFileIdCount})");
            await pf.DisposeAsync();
            check(Ed2kSourceSession.DataParts(Ed2kHash.PartSize) == 1 && Ed2kSourceSession.DataParts(Ed2kHash.PartSize + 1) == 2, "partes con datos: PARTSIZE exacto es una");

            string folder = Path.Combine(root, "unaparte-comp");
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(Path.Combine(folder, "pequeño.bin"), small);
            var lib = new SharedLibrary();
            await lib.ScanAsync([folder], Path.Combine(root, "unaparte.json"));
            await using var server = new Ed2kUploadServer(lib, UserHash.New(), new CreditStore(), 0, IPAddress.Loopback);
            server.Start();
            var pf2 = await PartFile.OpenAsync(new Ed2kFileLink("pequeño.bin", small.Length, fake.Link.Hash), Path.Combine(root, "unaparte2"));
            var res2 = await new Ed2kSourceSession(UserHash.New(), pf2, new Ed2kSource(new IPEndPoint(IPAddress.Loopback, server.Port))) { ReplyTimeout = TimeSpan.FromSeconds(5) }.RunAsync(TimeSpan.FromSeconds(5));
            check(res2.Outcome == SourceOutcome.FileComplete, "una parte: nuestro subidor la sirve sin SETREQFILEID");
            await pf2.DisposeAsync();
        }

        // --- 5a. PartFile: dos enlaces con el mismo nombre no se pisan; un estado que no cuadra no deja el .part bloqueado ---
        {
            string dir = Path.Combine(root, "nombres");
            var a = new Ed2kFileLink("igual.iso", 1000, Md4.Hash([1]));
            var b = new Ed2kFileLink("igual.iso", 2000, Md4.Hash([2]));
            var pa = await PartFile.OpenAsync(a, dir);
            pa.Save();
            var pb = await PartFile.OpenAsync(b, dir);
            pb.Save();
            check(pa.DataPath != pb.DataPath && Path.GetFileName(pa.DataPath) == "igual.iso.part" && Path.GetFileName(pb.DataPath).StartsWith("igual.iso." + b.HashHex[..8]),
                $"mismo nombre, otro hash: {Path.GetFileName(pa.DataPath)} y {Path.GetFileName(pb.DataPath)}");
            await pa.DisposeAsync();
            await pb.DisposeAsync();
            var again = await PartFile.OpenAsync(b, dir);
            check(again.DataPath == pb.DataPath, "al reanudar, cada uno vuelve a su archivo");
            await again.DisposeAsync();

            bool threw = false;
            try { await PartFile.OpenAsync(a with { Size = 999 }, dir); } catch (InvalidDataException) { threw = true; }
            bool unlocked;
            try { using (File.Open(Path.Combine(dir, "igual.iso.part"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) unlocked = true; }
            catch (IOException) { unlocked = false; }
            check(threw && unlocked, "estado de otro tamaño: se rechaza y el .part queda libre");
        }

        // --- 5b. Gestor: sin RunAsync en marcha no se aceptan huecos entrantes ---
        {
            var pf = await PartFile.OpenAsync(bigLink, Path.Combine(root, "sin-run"));
            var dl = new Ed2kDownload(pf, UserHash.New());
            check(!await dl.TryAcceptGrantAsync(null!, Ed2kHello.Mine(UserHash.New(), "x"), CancellationToken.None), "hueco entrante sin RunAsync en marcha: se rechaza");
            await pf.DisposeAsync();
        }

        // --- 5c. Subidor: eDonkey recibe OP_QUEUERANK de 32 bits; salir de la cola dos veces no deja contadores negativos ---
        {
            string folder = Path.Combine(root, "cola");
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(Path.Combine(folder, "grande.bin"), big);
            var lib = new SharedLibrary();
            await lib.ScanAsync([folder], Path.Combine(root, "cola.json"));
            var serverHash = UserHash.New();
            await using var server = new Ed2kUploadServer(lib, serverHash, new CreditStore(), 0, IPAddress.Loopback) { Slots = 0 };
            server.Start();

            async Task<Ed2kPacket> Ask(bool mule)
            {
                var conn = await Ed2kConnection.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.Port), null, TimeSpan.FromSeconds(5));
                var hello = mule ? Ed2kHello.Mine(UserHash.New(), "mula")
                    : new Ed2kHello(UserHash.New(), 0, 4662, [Ed2kTag.String(Ed2kClientTag.Name, "edonkey"), Ed2kTag.Integer(Ed2kClientTag.Version, 0x3C)], 0, 0);
                await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.Hello, hello.Encode(isHello: true));
                await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.StartUploadReq, bigLink.Hash);
                await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.StartUploadReq, bigLink.Hash); // repetido: no cuenta dos veces
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                Ed2kPacket p;
                do p = await conn.ReceiveAsync(limit.Token);
                while (p.Opcode is Ed2kOp.HelloAnswer && !p.IsEmule);
                check(lib.Stats(bigLink).Queued == 1, $"cola: un cliente cuenta una vez ({lib.Stats(bigLink).Queued})");
                await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.CancelTransfer, []);
                await conn.SendAsync(Ed2kOp.EdonkeyProt, Ed2kOp.CancelTransfer, []);
                await Task.Delay(300);
                await conn.DisposeAsync();
                await Task.Delay(300);
                return p;
            }
            var ed = await Ask(mule: false);
            check(!ed.IsEmule && ed.Opcode == Ed2kOp.QueueRank && ed.Payload.Length == 4 && BitConverter.ToUInt32(ed.Payload) == 1, "eDonkey: OP_QUEUERANK con uint32");
            var em = await Ask(mule: true);
            check(em.IsEmule && em.Opcode == Ed2kOp.QueueRanking && em.Payload.Length == 12, "eMule/aMule: OP_QUEUERANKING");
            check(lib.Stats(bigLink).Queued == 0, $"cola: tras salir dos veces y cortar, el contador vuelve a 0 ({lib.Stats(bigLink).Queued})");
        }
    }
}

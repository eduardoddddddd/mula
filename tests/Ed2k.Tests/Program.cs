using System.IO.Compression;
using System.Net;
using System.Text;
using Mula.Ed2k;
using Mula.Ed2k.Kad;

// Pruebas sin dependencias: cada Check imprime un fallo y el proceso sale con 1 si alguno falla.
int failures = 0, passed = 0;
void Check(bool ok, string what)
{
    if (ok) passed++;
    else { failures++; Console.WriteLine("FALLO: " + what); }
}
static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

// --- MD4: vectores de RFC 1320 ---
(string In, string Out)[] md4Vectors =
[
    ("", "31d6cfe0d16ae931b73c59d7e0c089c0"),
    ("a", "bde52cb31de33e46245e05fbdbd6fb24"),
    ("abc", "a448017aaf21d8525fc10ae87aa6729d"),
    ("message digest", "d9130a8164549fe818874806e1c7014b"),
    ("abcdefghijklmnopqrstuvwxyz", "d79e1c308aa5bbcdeea8ed63df412da9"),
    ("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", "043f8582f241db351ce627e153e7f0e4"),
    ("12345678901234567890123456789012345678901234567890123456789012345678901234567890", "e33b4ddc9c38f2199c3e7b164fcc0536"),
];
foreach (var (input, expected) in md4Vectors)
    Check(Hex(Md4.Hash(Encoding.ASCII.GetBytes(input))) == expected, $"MD4(\"{input}\")");

// El mismo resultado troceando la entrada de formas raras.
var long80 = Encoding.ASCII.GetBytes(md4Vectors[^1].In);
foreach (int step in new[] { 1, 3, 63, 64, 65 })
{
    var m = new Md4();
    for (int i = 0; i < long80.Length; i += step) m.Append(long80.AsSpan(i, Math.Min(step, long80.Length - i)));
    Check(Hex(m.Finish()) == md4Vectors[^1].Out, $"MD4 incremental en trozos de {step}");
}

// --- Hash ed2k ---
var empty = Ed2kHash.Compute([]);
Check(empty.PartHashes.Count == 1 && Hex(empty.FileHash) == "31d6cfe0d16ae931b73c59d7e0c089c0", "ed2k de archivo vacío = MD4 vacío");
Check(empty.WireHashSet.Count == 0, "archivo de una parte: hashset vacío");

var small = Ed2kHash.Compute(Encoding.ASCII.GetBytes("abc"));
Check(Hex(small.FileHash) == "a448017aaf21d8525fc10ae87aa6729d", "ed2k de archivo pequeño = MD4 del contenido");

var exact = new byte[Ed2kHash.PartSize];
var exactSet = Ed2kHash.Compute(exact);
var part0 = Md4.Hash(exact);
Check(exactSet.PartHashes.Count == 2, "múltiplo exacto de PARTSIZE: 2 partes");
Check(Hex(exactSet.PartHashes[1]) == "31d6cfe0d16ae931b73c59d7e0c089c0", "la parte extra es el MD4 vacío");
Check(Hex(exactSet.FileHash) == Hex(Md4.Hash([.. part0, .. Md4.Hash([])])), "hash = MD4(partes concatenadas)");
Check(exactSet.WireHashSet.Count == 2 && exactSet.Size == Ed2kHash.PartSize, "hashset y tamaño del múltiplo exacto");

var plusOne = new byte[Ed2kHash.PartSize + 1];
plusOne[^1] = 7;
var plusOneSet = Ed2kHash.Compute(plusOne);
Check(plusOneSet.PartHashes.Count == 2 && Hex(plusOneSet.PartHashes[1]) == Hex(Md4.Hash([7])), "PARTSIZE+1: segunda parte de un byte");

// --- Enlaces ---
var link = (Ed2kFileLink)Ed2kLink.Parse("ed2k://|file|debian%2013.iso|123456789|0123456789ABCDEF0123456789ABCDEF|h=ABCDEF|/|sources,1.2.3.4:4662|/");
Check(link.Name == "debian 13.iso" && link.Size == 123456789 && link.HashHex == "0123456789ABCDEF0123456789ABCDEF", "enlace de archivo: campos");
Check(link.AichHash == "ABCDEF" && link.Sources is [{ Port: 4662 }], "enlace de archivo: AICH y fuentes");
var again = (Ed2kFileLink)Ed2kLink.Parse(link.ToString());
Check(again.Name == link.Name && again.Size == link.Size && again.HashHex == link.HashHex, "enlace: ida y vuelta");
Check(Ed2kLink.Parse("ed2k://|server|176.123.5.89|4725|/") is Ed2kServerLink { Port: 4725 }, "enlace de servidor");
bool threw = false;
try { Ed2kLink.Parse("ed2k://|file|x|0|00|/"); } catch (FormatException) { threw = true; }
Check(threw, "enlace inválido lanza FormatException");

// --- Formato Kad ---
UInt128 id = new(0x0011223344556677, 0x8899AABBCCDDEEFF);
var ms = new MemoryStream();
using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true)) { w.WriteKadId(id); w.WriteKadIp(IPAddress.Parse("1.2.3.4")); }
var bytes = ms.ToArray();
Check(Hex(bytes[..4]) == "33221100", "UInt128: la palabra alta va primero y en little-endian");
Check(Hex(bytes[16..]) == "04030201", "IP Kad: a.b.c.d como uint32 de host en little-endian");
using (var r = new BinaryReader(new MemoryStream(bytes)))
    Check(r.ReadKadId() == id && r.ReadKadIp().ToString() == "1.2.3.4", "UInt128 e IP: ida y vuelta");

// nodes.dat versión 2 sintético con dos contactos.
var nodes = new MemoryStream();
using (var w = new BinaryWriter(nodes, Encoding.UTF8, leaveOpen: true))
{
    w.Write(0u); w.Write(2u); w.Write(2u);
    foreach (var (ip, ver, verified) in new[] { ("85.1.2.3", (byte)8, true), ("192.168.1.5", (byte)8, false) })
    {
        w.WriteKadId(id); w.WriteKadIp(IPAddress.Parse(ip)); w.Write((ushort)4672); w.Write((ushort)4662); w.Write(ver);
        w.Write(0xDEADBEEFUL); w.Write((byte)(verified ? 1 : 0));
    }
}
var parsed = NodesDat.Read(nodes.ToArray());
Check(parsed.Version == 2 && parsed.Contacts.Count == 2, "nodes.dat v2: versión y número de contactos");
Check(parsed.Contacts[0] is { UdpPort: 4672, TcpPort: 4662, Version: 8, Verified: true, IsUsable: true }, "nodes.dat v2: primer contacto");
Check(!parsed.Contacts[1].IsUsable, "IP privada no utilizable");

// Paquete comprimido (0xE5) y respuesta de bootstrap.
var payload = new MemoryStream();
using (var w = new BinaryWriter(payload, Encoding.UTF8, leaveOpen: true))
{
    w.WriteKadId(id); w.Write((ushort)4662); w.Write((byte)8); w.Write((ushort)1);
    w.WriteKadId(~id); w.WriteKadIp(IPAddress.Parse("80.80.80.80")); w.Write((ushort)5000); w.Write((ushort)5001); w.Write((byte)9);
}
var zipped = new MemoryStream();
using (var z = new ZLibStream(zipped, CompressionLevel.Optimal, leaveOpen: true)) z.Write(payload.ToArray());
var packed = KadPacket.TryDecode([KadOp.PackedHeader, KadOp.BootstrapRes, .. zipped.ToArray()]);
Check(packed is { Opcode: KadOp.BootstrapRes } && packed.Payload.SequenceEqual(payload.ToArray()), "paquete Kad comprimido con zlib");
var res = BootstrapResponse.Parse(packed!.Payload, new IPEndPoint(IPAddress.Parse("9.9.9.9"), 4672));
Check(res.Sender.Id == id && res.Sender.Version == 8 && res.Contacts is [{ UdpPort: 5000, Version: 9 }], "BOOTSTRAP_RES");
Check(res.Contacts[0].Address.ToString() == "80.80.80.80" && res.Contacts[0].Id == ~id, "BOOTSTRAP_RES: contacto");
Check(KadPacket.TryDecode([0x12, 0x34, 0x56]) is null, "datagrama ofuscado: se ignora");
Check(new KadPacket(KadOp.BootstrapReq, []).Encode() is [0xE4, 0x01], "BOOTSTRAP_REQ en claro: E4 01");

// ===================== Fase 2 =====================

// Etiquetas Kad: nombre de un byte en Latin-1 y entero con el tipo más pequeño.
var tagBytes = KadWire.Build(w => KadTag.Integer(KadTagName.KadMiscOptions, 3).Write(w));
Check(Hex(tagBytes) == "090100f203", "etiqueta KADMISCOPTIONS = 09 0100 F2 03");
var tagList = KadWire.Build(w => KadTag.WriteList(w, [KadTag.Integer("ü", 70000), new KadTag("\u0001", "ñandú"), KadTag.Integer("x", 1UL << 40)]));
var tagsBack = KadWire.Parse(tagList, KadTag.ReadList);
Check(tagList[1] == KadTag.TypeUInt32 && tagsBack[0].Int == 70000, "entero de 70000 como UINT32");
Check(tagsBack[1].Text == "ñandú" && tagsBack[2].Int == 1UL << 40, "cadena UTF-8 y UINT64");

// HELLO: el nuestro avisa de cortafuegos.
var hello = KadHello.Parse(KadHello.Mine(id, 4662, udpFirewalled: true, tcpFirewalled: true).Encode());
Check(hello.Id == id && hello.TcpPort == 4662 && hello.Version == KadOp.Version, "HELLO: ID, puerto y versión");
Check(hello.UdpFirewalled && hello.TcpFirewalled && !hello.WantsAck, "HELLO: banderas de cortafuegos");
Check(KadHello.Mine(id, 1, false, false).Tags.Count == 0, "HELLO sin cortafuegos: sin etiquetas");

// KADEMLIA2_REQ / RES.
var req = KadFindRequest.Parse(new KadFindRequest(0xEB, id, ~id).Encode());
Check(req.Type == 0x0B && req.Target == id && req.Receiver == ~id, "KADEMLIA2_REQ: tipo (5 bits), objetivo y receptor");
var findRes = new KadFindResponse(id, [res.Contacts[0], res.Contacts[0] with { Id = id }]).Encode();
Check(findRes.Length == 17 + 50 && KadFindResponse.Parse(findRes).Contacts.Count == 2, "KADEMLIA2_RES: 17 + 25 por contacto");
threw = false;
try { KadFindResponse.Parse(findRes[..^1]); } catch (InvalidDataException) { threw = true; }
Check(threw, "KADEMLIA2_RES truncado se rechaza");

// Tabla de enrutamiento.
var table = new RoutingTable(0, k: 3);
Check(RoutingTable.BucketIndex(1) == 0 && RoutingTable.BucketIndex(UInt128.MaxValue) == 127 && RoutingTable.BucketIndex(0) == -1, "índice de cubo por bit más alto");
var far = Enumerable.Range(1, 5).Select(i => new KadContact(((UInt128)1 << 127) | (UInt128)i, IPAddress.Parse($"8.8.8.{i}"), 4672, 4662, 8)).ToList();
Check(far.Select(table.Add).Count(x => x) == 3 && table.Count == 3, "cubo lleno: K = 3");
table.Fail(far[0].Id); table.Fail(far[0].Id);
Check(table.Count == 2 && table.Add(far[3]), "dos fallos sacan al contacto y deja sitio");
Check(!table.Add(far[1] with { Address = IPAddress.Parse("6.6.6.6") }), "mismo ID con otra IP sin verificar: rechazado");
table.Add(new KadContact(2, IPAddress.Parse("9.9.9.9"), 1, 1, 8));
Check(table.Closest(3, 1)[0].Id == 2, "Closest ordena por XOR");

// nodes.dat: escribir y volver a leer.
string nodesFile = Path.Combine(Path.GetTempPath(), $"mula-test-{Guid.NewGuid():N}.dat");
NodesDat.Write(nodesFile, [far[0] with { Verified = true, UdpKey = 42 }, far[1]]);
var reread = NodesDat.Read(nodesFile);
File.Delete(nodesFile);
Check(reread.Version == 2 && reread.Contacts.Count == 2 && reread.Contacts[0] is { Verified: true, UdpKey: 42, UdpPort: 4672 }, "nodes.dat: ida y vuelta");

// ===================== Fase 3 =====================
Check(KadKeyword.Words("The.Matrix (1999) [DVD]-Rip ab ñu") is ["the", "matrix", "1999", "dvd", "rip", "ñu"], "palabras: separadores, mínimo 3 bytes UTF-8 («ñu» sí, «ab» no)");
Check(KadKeyword.Choose(["the", "matrix", "1999"]) is ("matrix", ["the", "1999"]), "clave = la palabra más larga");
var hashDebian = Md4.Hash(Encoding.UTF8.GetBytes("debian"));
Check(KadKeyword.Hash("debian") == KadIo.FromHash(hashDebian) && KadIo.ToHash(KadIo.FromHash(hashDebian)).SequenceEqual(hashDebian), "hash de palabra = MD4 big-endian, ida y vuelta");
var targetWire = KadWire.Build(w => w.WriteKadId(KadIo.FromHash(hashDebian)));
Check(targetWire[..4].SequenceEqual(hashDebian[..4].Reverse()) && targetWire[12..].SequenceEqual(hashDebian[12..].Reverse()), "en el cable, cada palabra de 32 bits del hash va invertida");
Check(Hex(KadKeyword.Terms(["iso", "13"])) == "0106006973" + "6f2031" + "33" || Hex(KadKeyword.Terms(["iso", "13"])) == Hex([1, 6, 0, .. Encoding.UTF8.GetBytes("iso 13")]), "filtro: tipo 1 + uint16 + UTF-8");
var keyReq = KadSearchResponse.KeywordRequest(id, KadKeyword.Terms(["iso"]));
Check(keyReq.Length == 16 + 2 + 6 && keyReq[16] == 0x00 && keyReq[17] == 0x80, "SEARCH_KEY_REQ con filtro: posición 0x8000");
Check(KadSearchResponse.KeywordRequest(id, []).Length == 18, "SEARCH_KEY_REQ sin filtro");
Check(KadSearchResponse.SourceRequest(id, 123).Length == 26, "SEARCH_SOURCE_REQ: objetivo, posición y tamaño");
var sres = KadSearchResponse.Parse(new KadSearchResponse(~id, id, [(id, [new KadTag(KadTagId.FileName, "a.iso"), KadTag.Integer(KadTagId.FileSize, 1UL << 33)])]).Encode());
Check(sres.Sender == ~id && sres.Target == id && sres.Entries.Count == 1, "SEARCH_RES: ida y vuelta");
Check(KadFileResult.From(id, sres.Entries[0].Tags) is { Name: "a.iso", Size: 1UL << 33 }, "resultado con tamaño de 64 bits");
Check(KadFileResult.From(id, [new KadTag(KadTagId.FileName, "x")]) is null, "sin tamaño se descarta");
Check(KadSourceResult.From(id, [KadTag.Integer(KadTagId.SourceType, 2)]) is null, "fuente tipo 2 se descarta");
Check(KadSourceResult.From(id, [KadTag.Integer(KadTagId.SourceType, 3), KadTag.Integer(KadTagId.ServerIp, KadIo.AddressToKadIp(IPAddress.Parse("5.6.7.8")))]) is { Firewalled: true, Direct: false, BuddyAddress: not null }, "fuente con buddy");

// Ofuscación UDP de Kad: ida y vuelta con nuestro ID; con otro ID no se descifra.
var plainHello = new KadPacket(KadOp.HelloRes, KadHello.Mine(~id, 4662, false, false).Encode()).Encode();
var crypted = KadCrypt.Encrypt(plainHello, id, 0x11223344, 0xAABBCCDD);
Check(crypted.Length == plainHello.Length + 16 && !KadCrypt.LooksPlain(crypted[0]) && (crypted[0] & 0x03) == 0, "cifrado: 16 bytes de cabecera y marcador Kad");
var dec = KadCrypt.TryDecrypt(crypted, id);
Check(dec is not null && dec.Packet.SequenceEqual(plainHello) && dec.ReceiverVerifyKey == 0x11223344 && dec.SenderVerifyKey == 0xAABBCCDD, "descifrado con nuestro ID");
Check(KadCrypt.TryDecrypt(crypted, ~id) is null, "con otro ID no se descifra");
Check(KadCrypt.TryDecrypt(plainHello, id) is null, "un paquete en claro no se toma por cifrado");

// Red Kad simulada en 127.0.0.1: 40 nodos, cada uno conoce 10 al azar. La búsqueda debe encontrar los de verdad más cercanos.
var rng = new Random(1234);
UInt128 RngId() { var b = new byte[16]; rng.NextBytes(b); return KadIo.FromHash(b); }
var net = Enumerable.Range(0, 40).Select(_ => new KadNode(0, RngId(), IPAddress.Loopback, allowPrivate: true) { RequestTimeout = TimeSpan.FromMilliseconds(800) }).ToList();
try
{
    KadContact Me(KadNode n) => new(n.Id, IPAddress.Loopback, (ushort)n.LocalPort, 0, KadOp.Version);
    foreach (var n in net)
        // Como en Kademlia: cada nodo conoce a sus 5 vecinos más cercanos y a 5 al azar.
        foreach (var other in net.Where(o => o != n).OrderBy(o => o.Id ^ n.Id).Take(5)
                     .Concat(net.Where(o => o != n).OrderBy(_ => rng.Next()).Take(5)))
            n.Table.Add(Me(other));
    UInt128 goal = RngId();
    var truth = net.Skip(1).Select(n => n.Id).OrderBy(x => x ^ goal).Take(10).ToHashSet();
    var found = await net[0].LookupAsync(goal);
    int hit = found.Closest.Count(c => truth.Contains(c.Id));
    Check(found.Closest.Count == 10 && hit >= 9, $"búsqueda iterativa en red simulada: {hit}/10 de los más cercanos reales");
    Check(found.Closest.Select(c => c.Id ^ goal).SequenceEqual(found.Closest.Select(c => c.Id ^ goal).Order()), "resultado ordenado por distancia");

    var someone = net[25];
    var direct = await net[0].LookupAsync(someone.Id);
    Check(direct.Closest.FirstOrDefault()?.Id == someone.Id, "buscar el ID de un nodo lo encuentra a él primero");

    // Búsqueda por palabra y de fuentes: los 3 nodos más cercanos al objetivo «indexan» un archivo y sus fuentes.
    UInt128 kw = KadKeyword.Hash("netinst");
    var fileHash = Md4.Hash(Encoding.ASCII.GetBytes("archivo de prueba"));
    IReadOnlyList<KadTag> fileTags = [new KadTag(KadTagId.FileName, "debian-13-netinst.iso"), KadTag.Integer(KadTagId.FileSize, 700_000_000), KadTag.Integer(KadTagId.Sources, 42)];
    IReadOnlyList<KadTag> otherTags = [new KadTag(KadTagId.FileName, "ubuntu netinst.iso"), KadTag.Integer(KadTagId.FileSize, 5)];
    IReadOnlyList<KadTag> srcTags = [KadTag.Integer(KadTagId.SourceType, 1), KadTag.Integer(KadTagId.SourceIp, KadIo.AddressToKadIp(IPAddress.Parse("80.1.2.3"))), KadTag.Integer(KadTagId.SourcePort, 4662)];
    foreach (var holder in net.Skip(1).OrderBy(n => n.Id ^ kw).Take(3))
        holder.Index[kw] = [(KadIo.FromHash(fileHash), fileTags), (KadIo.FromHash(Md4.Hash([1])), otherTags)];
    foreach (var holder in net.Skip(1).OrderBy(n => n.Id ^ KadIo.FromHash(fileHash)).Take(3))
        holder.Index[KadIo.FromHash(fileHash)] = [(KadIo.FromHash(Md4.Hash([9])), srcTags)];
    var (files, rep) = await net[0].SearchKeywordAsync("Debian netinst", TimeSpan.FromMilliseconds(600));
    Check(rep.Keyword == "netinst" && rep.NodesAnswered >= 2, $"búsqueda: palabra más larga y nodos que contestan ({rep.NodesAnswered})");
    Check(files is [{ Name: "debian-13-netinst.iso", Size: 700_000_000, Sources: 42 }] && files[0].Hash.SequenceEqual(fileHash), "búsqueda: filtra por el resto de palabras y agrega");
    Check(files[0].Nodes >= 2, "el mismo archivo desde varios nodos se cuenta una vez");
    var (srcs, _) = await net[0].FindSourcesAsync(fileHash, 700_000_000, TimeSpan.FromMilliseconds(600));
    Check(srcs is [{ Direct: true, TcpPort: 4662 }] && srcs[0].Address!.ToString() == "80.1.2.3", "fuentes: tipo 1 con IP y puerto");

    var pong = await net[0].PingAsync(Me(net[1]));
    Check(pong == net[0].LocalPort, "PONG devuelve nuestro puerto visto desde fuera");
    var hres = await net[0].HelloAsync(Me(net[2]));
    Check(hres is { UdpFirewalled: true } && hres.Id == net[2].Id, "HELLO_REQ → HELLO_RES con datos del otro nodo");
    var boot = await net[3].BootstrapAsync([Me(net[4])]);
    Check(boot is [{ Contacts.Count: > 0 }], "BOOTSTRAP_REQ → BOOTSTRAP_RES entre nodos propios");
}
finally { foreach (var n in net) n.Dispose(); }

// ===================== Fase 4 =====================

// Etiquetas eD2k: formato clásico al escribir; compacto y STRn al leer.
var tagOut = KadWire.Build(w => Mula.Ed2k.Tcp.Ed2kTag.Integer(0x11, 0x3C).Write(w));
Check(Hex(tagOut) == "030100113c000000", "etiqueta eD2k entera: UINT32, uint16 1, ID y valor");
var strTag = KadWire.Parse([0x80 | 0x14, 0x01, (byte)'h', (byte)'o', (byte)'l', (byte)'a'], Mula.Ed2k.Tcp.Ed2kTag.Read);
Check(strTag is { Id: 0x01, Text: "hola" }, "etiqueta compacta STR4");
var u8Tag = KadWire.Parse([0x80 | 0x09, 0xFB, 7], Mula.Ed2k.Tcp.Ed2kTag.Read);
Check(u8Tag is { Id: 0xFB, Int: 7 }, "etiqueta compacta UINT8");

// Saludo: ida y vuelta, y versión legible.
var me = Mula.Ed2k.Tcp.UserHash.New();
Check(me[5] == 14 && me[14] == 111, "hash de usuario con las marcas de eMule");
var helloBytes = Mula.Ed2k.Tcp.Ed2kHello.Mine(me, "mula").Encode(isHello: true);
var helloBack = Mula.Ed2k.Tcp.Ed2kHello.Parse(helloBytes, isHello: true);
Check(helloBytes[0] == 16 && helloBack.UserHash.SequenceEqual(me) && helloBack.Nick == "mula" && helloBack.Mod == "mula", "HELLO: ida y vuelta");
Check(helloBack.Software == "aMule 3.0.1" && helloBack.SupportsCrypt && !helloBack.RequiresCrypt && helloBack.SupportsLargeFiles, "HELLO: versión y banderas");

// FILESTATUS.
Check(Mula.Ed2k.Tcp.Ed2kSourceSession.ParseStatus([.. new byte[16], 0, 0], 5).All(x => x), "FILESTATUS con 0 partes = completo");
Check(Mula.Ed2k.Tcp.Ed2kSourceSession.ParseStatus([.. new byte[16], 10, 0, 0b0000_0101, 0b10], 10) is [true, false, true, false, false, false, false, false, false, true], "FILESTATUS: un bit por parte");

// Una fuente, en claro y ofuscada: sesión directa sobre un PartFile.
var content = new byte[Ed2kHash.PartSize + 777_777];
new Random(7).NextBytes(content);
string tempRoot = Path.Combine(Path.GetTempPath(), $"mula-test-{Guid.NewGuid():N}");
try
{
    foreach (bool obfuscate in new[] { false, true })
    {
        string mode = obfuscate ? "ofuscada" : "en claro";
        await using var fake = new FakeUploader(content) { RequireObfuscation = obfuscate };
        await using var pf = await Mula.Ed2k.Download.PartFile.OpenAsync(fake.Link, Path.Combine(tempRoot, mode));
        var session = new Mula.Ed2k.Tcp.Ed2kSourceSession(me, pf, fake.Source(obfuscate)) { ReplyTimeout = TimeSpan.FromSeconds(5) };
        var sres1 = await session.RunAsync(TimeSpan.FromSeconds(5));
        Check(sres1 is { Outcome: Mula.Ed2k.Tcp.SourceOutcome.FileComplete, PartsVerified: 2, PartsCorrupt: 0 } && sres1.Obfuscated == obfuscate && fake.SawObfuscation == obfuscate,
            $"sesión {mode}: 2 partes verificadas ({sres1.Outcome}: {sres1.Detail})");
        string final = await pf.FinishAsync(Path.Combine(tempRoot, mode, "completos"));
        Check(File.ReadAllBytes(final).SequenceEqual(content) && !File.Exists(pf.StatePath), $"sesión {mode}: archivo final idéntico y sin estado");
    }

    // ===================== Fase 5 =====================
    var big = new byte[3 * Ed2kHash.PartSize + 123_456];
    new Random(11).NextBytes(big);

    async Task<(bool Done, Mula.Ed2k.Download.Ed2kDownload Dl, Mula.Ed2k.Download.PartFile Pf)> Run(string name, TimeSpan limit, params Mula.Ed2k.Tcp.Ed2kSource[] srcs)
    {
        var pf = await Mula.Ed2k.Download.PartFile.OpenAsync(new Ed2kFileLink("prueba.bin", big.Length, Ed2kHash.Compute(big).FileHash), Path.Combine(tempRoot, name));
        var dl = new Mula.Ed2k.Download.Ed2kDownload(pf, me) { ReplyTimeout = TimeSpan.FromSeconds(5), QueueWait = TimeSpan.FromSeconds(5) };
        foreach (var s in srcs) dl.AddSource(s);
        using var cts = new CancellationTokenSource(limit);
        try { return (await dl.RunAsync(cts.Token), dl, pf); }
        catch (OperationCanceledException) { return (false, dl, pf); }
    }

    // Varias fuentes a la vez: una solo tiene la parte 1; la otra, todo y comprimido. Las dos deben aportar.
    {
        await using var onlyFirst = new FakeUploader(big) { Available = [true, false, false, false], DelayPerPacket = TimeSpan.FromMilliseconds(2) };
        await using var all = new FakeUploader(big) { Compress = true, DelayPerPacket = TimeSpan.FromMilliseconds(2) };
        var (done, dl, pf) = await Run("varias", TimeSpan.FromSeconds(60), onlyFirst.Source(), all.Source(obfuscate: true));
        Check(done && pf.IsComplete, "varias fuentes: completa");
        Check(onlyFirst.BytesSent > 0 && all.BytesSent > 0, $"varias fuentes: aportan las dos ({onlyFirst.BytesSent / 1024} KiB y {all.BytesSent / 1024} KiB)");
        Check(all.BytesSent + onlyFirst.BytesSent < big.Length * 1.1, "varias fuentes: sin bajar dos veces lo mismo");
        string final = await pf.FinishAsync(Path.Combine(tempRoot, "varias", "completos"));
        Check(File.ReadAllBytes(final).SequenceEqual(big), "varias fuentes con compresión: bytes idénticos");
        await pf.DisposeAsync();
    }

    // Modo final: una fuente muy lenta no debe retrasar el final si la rápida ya no tiene nada libre.
    {
        await using var fast = new FakeUploader(big);
        await using var slow = new FakeUploader(big) { DelayPerPacket = TimeSpan.FromMilliseconds(400) };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (done, _, pf) = await Run("final", TimeSpan.FromSeconds(60), slow.Source(), fast.Source());
        Check(done && clock.Elapsed < TimeSpan.FromSeconds(20), $"modo final: termina sin esperar a la lenta ({clock.Elapsed.TotalSeconds:0.0} s, lenta {slow.BytesSent / 1024} KiB)");
        string final = await pf.FinishAsync(Path.Combine(tempRoot, "final", "completos"));
        Check(File.ReadAllBytes(final).SequenceEqual(big), "modo final: archivo correcto");
        await pf.DisposeAsync();
    }

    // Parte corrupta: se detecta con MD4, se descarta y se vuelve a pedir.
    {
        await using var liar = new FakeUploader(big) { CorruptPart = 2 };
        var (done, _, pf) = await Run("corrupta", TimeSpan.FromSeconds(60), liar.Source());
        Check(done && pf.CorruptedBytes == Ed2kHash.PartSize, $"parte corrupta detectada y repetida ({pf.CorruptedBytes} bytes descartados)");
        string final = await pf.FinishAsync(Path.Combine(tempRoot, "corrupta", "completos"));
        Check(File.ReadAllBytes(final).SequenceEqual(big), "tras la parte corrupta, archivo correcto");
        await pf.DisposeAsync();
    }

    // Reanudar: se corta a medias, se vuelve a abrir y termina pidiendo solo lo que falta.
    {
        await using var slow = new FakeUploader(big) { DelayPerPacket = TimeSpan.FromMilliseconds(8) };
        var (first, _, pf1) = await Run("reanudar", TimeSpan.FromSeconds(4), slow.Source());
        long before = pf1.BytesDone;
        await pf1.DisposeAsync();
        long sentFirst = slow.BytesSent;
        Check(!first && before > 0 && before < big.Length, $"reanudar: primera tanda a medias ({before * 100 / big.Length}%)");
        await using var fast = new FakeUploader(big);
        var (second, _, pf2) = await Run("reanudar", TimeSpan.FromSeconds(60), fast.Source());
        Check(second && fast.BytesSent <= big.Length - before + 3 * Mula.Ed2k.Tcp.Ed2kOp.BlockSize, $"reanudar: la segunda tanda solo pide lo que falta ({fast.BytesSent / 1024} KiB)");
        string final = await pf2.FinishAsync(Path.Combine(tempRoot, "reanudar", "completos"));
        Check(File.ReadAllBytes(final).SequenceEqual(big), "reanudar: archivo correcto");
        await pf2.DisposeAsync();
    }

    // ===================== Fase 6 =====================
    await Phase6.RunAsync(Check, tempRoot, big, content);
    await Fixes6.RunAsync(Check, tempRoot, big, content);
    await Block1.RunAsync(Check, tempRoot, content);
    await Block3.RunAsync(Check, tempRoot, big, content);
    await Block4.RunAsync(Check, tempRoot);
}
finally
{
    try { Directory.Delete(tempRoot, recursive: true); } catch (IOException) { }
}

Console.WriteLine(failures == 0 ? $"OK: {passed} comprobaciones." : $"{failures} fallo(s), {passed} bien.");
return failures == 0 ? 0 : 1;

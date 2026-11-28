using System.Net;
using System.Net.Sockets;
using System.Text;
using Mula.Ed2k;
using Mula.Ed2k.Download;
using Mula.Ed2k.Kad;
using Mula.Ed2k.Share;
using Mula.Ed2k.Tcp;

/// <summary>Bloque 3: escudo anti-fakes, modo secuencial y vista previa por HTTP con Range.</summary>
static class Block3
{
    public static async Task RunAsync(Action<bool, string> check, string tempRoot, byte[] big, byte[] content)
    {
        string root = Path.Combine(tempRoot, "bloque3");
        Directory.CreateDirectory(root);

        // --- Resultados sospechosos ---
        KadTag Len(ulong s) => KadTag.Integer(KadTagId.MediaLength, s);
        check(FakeCheck.SuspiciousResult("Peli 2026 1080p.mkv.exe", 900_000_000, [], 5, 3, 0) is { } a && a.Contains("camuflado"), "fake: .mkv.exe es un ejecutable camuflado");
        check(FakeCheck.SuspiciousResult("Temporada 1 capitulo 2.exe", 5_000_000, [], 5, 3, 0) is not null, "fake: ejecutable con nombre de serie");
        check(FakeCheck.SuspiciousResult("foto.scr", 100_000, [], 5, 3, 0) is not null && FakeCheck.SuspiciousResult("setup-programa.exe", 50_000_000, [], 5, 3, 0) is null,
            "fake: .scr siempre; un instalador normal, no");
        check(FakeCheck.SuspiciousResult("estreno.avi", 1_400_000_000, [Len(30)], 5, 3, 0) is { } d && d.Contains("30 s")
              && FakeCheck.SuspiciousResult("estreno.avi", 1_400_000_000, [Len(6000)], 5, 3, 0) is null, "fake: vídeo de 1,4 GB que dice durar 30 s");
        check(FakeCheck.SuspiciousResult("x.iso", 700_000_000, [], 2000, 1, 0) is not null && FakeCheck.SuspiciousResult("x.iso", 700_000_000, [], 2000, 6, 0) is null,
            "fake: 2000 fuentes según un solo nodo");
        check(FakeCheck.SuspiciousResult("x.iso", 700_000_000, [], 5, 3, 25u << 24) is not null, "fake: el mismo hash con 25 nombres distintos");

        // --- Firmas de cabecera ---
        byte[] Pad(params byte[] head) => [.. head, .. new byte[16]];
        check(FakeCheck.MagicMismatch("a.mkv", Pad(0x1A, 0x45, 0xDF, 0xA3)) is null && FakeCheck.MagicMismatch("a.mp4", Pad(0, 0, 0, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p')) is null
              && FakeCheck.MagicMismatch("a.avi", Pad([.. "RIFF"u8, 1, 2, 3, 4, .. "AVI "u8])) is null && FakeCheck.MagicMismatch("a.mp3", Pad([.. "ID3"u8])) is null
              && FakeCheck.MagicMismatch("a.flac", Pad([.. "fLaC"u8])) is null && FakeCheck.MagicMismatch("a.pdf", Pad([.. "%PDF"u8])) is null
              && FakeCheck.MagicMismatch("a.epub", Pad((byte)'P', (byte)'K', 3, 4)) is null && FakeCheck.MagicMismatch("a.rar", Pad([.. "Rar!"u8])) is null
              && FakeCheck.MagicMismatch("a.7z", Pad(0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C)) is null, "firmas: MKV, MP4, AVI, MP3, FLAC, PDF, EPUB, RAR y 7z se reconocen");
        check(FakeCheck.MagicMismatch("peli.mkv", Pad((byte)'M', (byte)'Z', 0x90)) is { } exe && exe.Contains("ejecutable")
              && FakeCheck.MagicMismatch("x.iso", Pad(1, 2, 3)) is null, "firmas: un .mkv que empieza por MZ es un ejecutable; extensiones sin firma no se juzgan");
        check(FakeCheck.NameMismatch("Película estreno 2026.mkv", ["prueba.bin", "prueba.bin", "pelicula estreno 2026.mkv"]) is { } nm && nm.Contains("2 de 3")
              && FakeCheck.NameMismatch("Película estreno 2026.mkv", ["Película.Estreno.2026.1080p.mkv", "pelicula estreno 2026.mkv", "otro.bin"]) is null,
            "nombres: avisa si la mayoría lo llama distinto, no por uno");

        // --- En la descarga: cabecera y nombres de las fuentes ---
        await using (var f1 = new FakeUploader(content))
        await using (var f2 = new FakeUploader(content))
        await using (var f3 = new FakeUploader(content))
        {
            var link = f1.Link with { Name = "Pelicula estreno 2026.mkv" };
            var pf = await PartFile.OpenAsync(link, Path.Combine(root, "falso"));
            var dl = new Ed2kDownload(pf, UserHash.New()) { ReplyTimeout = TimeSpan.FromSeconds(5), QueueWait = TimeSpan.FromSeconds(5) };
            foreach (var f in new[] { f1, f2, f3 }) dl.AddSource(f.Source());
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await dl.RunAsync(cts.Token);
            await Task.Delay(200);
            check(dl.ReportedNames.Count == 3 && dl.Warning is { } w && w.Contains("cabecera"), $"descarga: la cabecera de un .mkv con bytes al azar no cuadra ({dl.Warning})");
            check(FakeCheck.NameMismatch(link.Name, dl.ReportedNames) is { } names && names.Contains("3 de 3"), "descarga: las 3 fuentes lo llaman «prueba.bin»");
            await pf.DisposeAsync();
        }

        // --- Modo secuencial: primero el bloque inicial y el final, luego en orden ---
        var bigLink = new Ed2kFileLink("vídeo.mkv", big.Length, Ed2kHash.Compute(big).FileHash);
        {
            var pf = await PartFile.OpenAsync(bigLink, Path.Combine(root, "secuencial"));
            pf.TrySetHashSet(Ed2kHash.Compute(big).PartHashes);
            pf.Sequential = true;
            pf.Availability = p => p == 2 ? 1 : 9; // sin modo secuencial ganaría la parte 3, la más rara
            bool[] all = [true, true, true, true];
            var b1 = pf.Reserve(all)!; var b2 = pf.Reserve(all)!; var b3 = pf.Reserve(all)!; var b4 = pf.Reserve(all)!;
            long lastBlockStart = 3 * Ed2kHash.PartSize + (big.Length - 3 * Ed2kHash.PartSize - 1) / Ed2kOp.BlockSize * Ed2kOp.BlockSize;
            check(b1.Start == 0 && b2.Start == lastBlockStart && b3.Start == Ed2kOp.BlockSize && b4.Start == 2 * Ed2kOp.BlockSize,
                $"secuencial: bloque 0, último bloque y luego 1, 2… ({b1.Start}, {b2.Start}, {b3.Start}, {b4.Start})");

            // AvailableFrom: lo escrito de seguido.
            await pf.WriteAsync(0, big.AsMemory(0, (int)Ed2kOp.BlockSize));
            await pf.CompleteBlockAsync(b1);
            check(pf.AvailableFrom(0) == Ed2kOp.BlockSize && pf.AvailableFrom(1000) == Ed2kOp.BlockSize - 1000 && pf.AvailableFrom(Ed2kOp.BlockSize) == 0,
                "secuencial: AvailableFrom cuenta solo lo escrito de seguido");

            // Vista previa por HTTP con Range.
            await using var server = new PreviewServer(h => h == bigLink.HashHex ? pf : null, IPAddress.Loopback, 0) { WaitForData = TimeSpan.FromSeconds(2) };
            server.Start();
            var (status, headers, body) = await Http(server.Port, $"/preview/{bigLink.HashHex}", "bytes=100-199");
            check(status == 206 && headers.Contains($"Content-Range: bytes 100-199/{big.Length}") && body.AsSpan().SequenceEqual(big.AsSpan(100, 100)) && headers.Contains("video/x-matroska"),
                "vista previa: Range 100-199 devuelve esos bytes (206, Content-Range y tipo MKV)");
            var (head, headHeaders, headBody) = await Http(server.Port, $"/preview/{bigLink.HashHex}", null, "HEAD");
            check(head == 200 && headHeaders.Contains($"Content-Length: {big.Length}") && headHeaders.Contains("Accept-Ranges: bytes") && headBody.Length == 0, "vista previa: HEAD anuncia el tamaño total y Range");
            var (cut, _, partial) = await Http(server.Port, $"/preview/{bigLink.HashHex}", $"bytes={Ed2kOp.BlockSize - 10}-{Ed2kOp.BlockSize + 10}");
            check(cut == 206 && partial.Length == 10, $"vista previa: sirve lo que hay y corta tras esperar lo que falta ({partial.Length} bytes)");
            check((await Http(server.Port, "/preview/" + new string('0', 32), null)).Status == 404 && (await Http(server.Port, "/otra", null)).Status == 404, "vista previa: hash desconocido o ruta rara, 404");
            check((await Http(server.Port, $"/preview/{bigLink.HashHex}", $"bytes={big.Length}-")).Status == 416, "vista previa: rango fuera del archivo, 416");
            await pf.DisposeAsync();
        }
    }

    private static async Task<(int Status, string Headers, byte[] Body)> Http(int port, string path, string? range, string method = "GET")
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var s = tcp.GetStream();
        await s.WriteAsync(Encoding.ASCII.GetBytes($"{method} {path} HTTP/1.1\r\nHost: x\r\n{(range is null ? "" : $"Range: {range}\r\n")}\r\n"));
        var all = new MemoryStream();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await s.CopyToAsync(all, limit.Token); } catch (Exception e) when (e is IOException or OperationCanceledException) { }
        var bytes = all.ToArray();
        int split = bytes.AsSpan().IndexOf("\r\n\r\n"u8);
        string headers = Encoding.ASCII.GetString(bytes, 0, split);
        int status = int.Parse(headers.Split(' ')[1]);
        return (status, headers, bytes[(split + 4)..]);
    }
}

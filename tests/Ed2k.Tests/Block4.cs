using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using Mula.Ed2k;
using Mula.Ed2k.Kad;
using Mula.Ed2k.Share;

/// <summary>Bloque 4: tamaños y filtro, vigiladas, post-procesado (tipos y zip de audio) y corte anticipado de búsquedas.</summary>
static class Block4
{
    public static async Task RunAsync(Action<bool, string> check, string tempRoot)
    {
        string root = Path.Combine(tempRoot, "bloque4");
        Directory.CreateDirectory(root);

        check(SizeText.Parse("700m") == 700L << 20 && SizeText.Parse("4G") == 4L << 30 && SizeText.Parse("1,5g") == (long)(1.5 * (1L << 30))
              && SizeText.Parse("900kb") == 900L << 10 && SizeText.Parse("123") == 123 && SizeText.Parse("x") is null, "tamaños: 700m, 4G, 1,5g, 900kb, bytes");

        var f = TextFilter.Parse("pelicula !cam >700m <4g")!;
        check(f.Matches("Película 2026 1080p.mkv", 2L << 30) && !f.Matches("Pelicula CAM.mkv", 2L << 30) && !f.Matches("pelicula.mkv", 100L << 20) && !f.Matches("pelicula.mkv", 5L << 30),
            "filtro: palabra sin tildes, !excluir, >mín y <máx");
        check(TextFilter.Parse("   ") is null, "filtro vacío: sin filtro");

        var w = new Watch(1, "debian netinst", 100L << 20, 2L << 30, ["iso"]);
        check(w.Matches("debian-13.7.0-amd64-netinst.iso", 700L << 20) && !w.Matches("debian-13.7.0-amd64-netinst.iso", 50L << 20)
              && !w.Matches("debian-13-netinst.zip", 700L << 20) && !w.Matches("ubuntu-netinst.iso", 700L << 20), "vigilada: palabras, tamaño y extensión");

        check(PostProcess.KindOf("a.mkv") == MediaKind.Video && PostProcess.KindOf("a.FLAC") == MediaKind.Audio && PostProcess.KindOf("a.epub") == MediaKind.Book
              && PostProcess.KindOf("a.gba") == MediaKind.Rom && PostProcess.KindOf("a.iso") == MediaKind.Other, "tipos: vídeo, audio, libro, ROM y otros");

        // Zip de solo audio (con portada y .cue): se extrae; con un .exe dentro, no; con una ruta que se sale, error.
        string Zip(string name, params (string Path, string Text)[] entries)
        {
            string path = Path.Combine(root, name);
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            foreach (var (p, t) in entries) using (var s = zip.CreateEntry(p).Open()) s.Write(Encoding.UTF8.GetBytes(t));
            return path;
        }
        string audioDir = Path.Combine(root, "musica");
        var album = Zip("Disco 1999.zip", ("01 - Uno.mp3", "ID3 uno"), ("02 - Dos.mp3", "ID3 dos"), ("cover.jpg", "jpg"), ("disco.cue", "cue"));
        var created = PostProcess.ExtractAudioZip(album, audioDir);
        check(created is { Count: 4 } && File.Exists(Path.Combine(audioDir, "Disco 1999", "01 - Uno.mp3")) && File.Exists(album), "zip de audio: se extrae en su carpeta y el zip se queda");
        check(PostProcess.ExtractAudioZip(album, audioDir) is { Count: 4 } && Directory.Exists(Path.Combine(audioDir, "Disco 1999 (1)")), "zip de audio otra vez: carpeta nueva, sin sobrescribir");
        var mixed = Zip("mezcla.zip", ("01.mp3", "a"), ("setup.exe", "MZ"));
        check(PostProcess.ExtractAudioZip(mixed, audioDir) is null && !Directory.Exists(Path.Combine(audioDir, "mezcla")), "zip con un .exe: no se toca");
        var evil = Zip("malo.zip", ("../../fuera.mp3", "a"));
        bool blocked = false;
        try { PostProcess.ExtractAudioZip(evil, audioDir); } catch (InvalidDataException) { blocked = true; }
        check(blocked && !File.Exists(Path.Combine(root, "fuera.mp3")), "zip-slip: una ruta que se sale de la carpeta se rechaza");

        // Mapa de partes del inspector: verificada, en vuelo, a medias y sin nada.
        {
            var data = new byte[3 * Ed2kHash.PartSize + 1000];
            new Random(3).NextBytes(data);
            var set = Ed2kHash.Compute(data);
            var pf = await Mula.Ed2k.Download.PartFile.OpenAsync(new Ed2kFileLink("mapa.bin", data.Length, set.FileHash), Path.Combine(root, "mapa"));
            pf.TrySetHashSet(set.PartHashes);
            foreach (var b in Enumerable.Range(0, (int)Math.Ceiling(Ed2kHash.PartSize / (double)Mula.Ed2k.Tcp.Ed2kOp.BlockSize)))
            {
                long start = b * (long)Mula.Ed2k.Tcp.Ed2kOp.BlockSize, end = Math.Min(start + Mula.Ed2k.Tcp.Ed2kOp.BlockSize, Ed2kHash.PartSize);
                await pf.WriteAsync(start, data.AsMemory((int)start, (int)(end - start)));
                await pf.CompleteBlockAsync(new Mula.Ed2k.Download.BlockRange(start, end));
            }
            var partial = new Mula.Ed2k.Download.BlockRange(Ed2kHash.PartSize, Ed2kHash.PartSize + Mula.Ed2k.Tcp.Ed2kOp.BlockSize);
            await pf.WriteAsync(partial.Start, data.AsMemory((int)partial.Start, (int)partial.Length));
            await pf.CompleteBlockAsync(partial);
            pf.Sequential = true;
            var flying = pf.Reserve([false, false, true, false])!;
            check(new string(pf.PartMap().Select(x => "-PFV"[x]).ToArray()) == "VPF-" && pf.InFlightBlocks == 1 && flying.Part == 2,
                $"inspector: mapa de partes V/P/F/- ({new string(pf.PartMap().Select(x => "-PFV"[x]).ToArray())})");
            await pf.DisposeAsync();
        }

        // Búsqueda Kad: termina en cuanto contestan los nodos consultados, sin agotar la ventana.
        var rng = new Random(77);
        UInt128 Id() { var b = new byte[16]; rng.NextBytes(b); return KadIo.FromHash(b); }
        var net = Enumerable.Range(0, 12).Select(_ => new KadNode(0, Id(), IPAddress.Loopback, allowPrivate: true)
        { RequestTimeout = TimeSpan.FromMilliseconds(800), QuietAfterAll = TimeSpan.FromMilliseconds(500) }).ToList();
        try
        {
            KadContact Me(KadNode n) => new(n.Id, IPAddress.Loopback, (ushort)n.LocalPort, 0, KadOp.Version);
            foreach (var n in net) foreach (var o in net.Where(o => o != n)) n.Table.Add(Me(o));
            var kw = KadKeyword.Hash("rapida");
            foreach (var n in net.Skip(1)) n.Index[kw] = [(KadIo.FromHash(Md4.Hash([5])), [new KadTag(KadTagId.FileName, "rapida.iso"), KadTag.Integer(KadTagId.FileSize, 5)])];
            var clock = Stopwatch.StartNew();
            var (files, report) = await net[0].SearchKeywordAsync("rapida", TimeSpan.FromSeconds(15), nodes: 6);
            check(files.Count == 1 && report.NodesAnswered == report.NodesAsked && clock.Elapsed < TimeSpan.FromSeconds(5),
                $"búsqueda: corta al contestar todos ({report.NodesAnswered}/{report.NodesAsked}) en {clock.Elapsed.TotalSeconds:0.0} s de una ventana de 15");
        }
        finally { foreach (var n in net) n.Dispose(); }
    }
}

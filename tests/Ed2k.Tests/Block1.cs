using Mula.Ed2k;
using Mula.Ed2k.Download;
using Mula.Ed2k.Tcp;

/// <summary>Bloque 1: mover entre volúmenes, disco lleno y fuentes guardadas en el .part.json.</summary>
static class Block1
{
    public static async Task RunAsync(Action<bool, string> check, string tempRoot, byte[] content)
    {
        string root = Path.Combine(tempRoot, "bloque1");
        Directory.CreateDirectory(root);

        // Mover «entre volúmenes»: copia a .tmp, renombra y borra el original.
        string src = Path.Combine(root, "origen.part"), dst = Path.Combine(root, "destino", "final.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        await File.WriteAllBytesAsync(src, content[..300_000]);
        PartFile.MoveFile(src, dst, forceCopy: true);
        check(!File.Exists(src) && File.ReadAllBytes(dst).SequenceEqual(content[..300_000]) && !File.Exists(dst + ".tmp"), "mover entre volúmenes: copia, renombra y borra el original");
        // Si la copia falla (aquí, el destino es una carpeta), el original queda y no hay .tmp.
        await File.WriteAllBytesAsync(src, content[..1000]);
        Directory.CreateDirectory(Path.Combine(root, "ocupado"));
        bool failed = false;
        try { PartFile.MoveFile(src, Path.Combine(root, "ocupado"), forceCopy: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed = true; }
        check(failed && File.Exists(src) && !File.Exists(Path.Combine(root, "ocupado.tmp")), "si la copia falla, el original sigue y se borra el .tmp");

        check(PartFile.IsDiskFull(new IOException("lleno", unchecked((int)0x80070070))) && PartFile.IsDiskFull(new IOException("lleno", unchecked((int)0x80070027)))
              && !PartFile.IsDiskFull(new IOException("otro", unchecked((int)0x80070005))), "disco lleno: ERROR_DISK_FULL y ERROR_HANDLE_DISK_FULL, no otros");

        // Fuentes buenas: se guardan en el .part.json y se retoman al reabrir, sin Kad.
        await using (var fake = new FakeUploader(content) { DelayPerPacket = TimeSpan.FromMilliseconds(4) })
        {
            var pf = await PartFile.OpenAsync(fake.Link, Path.Combine(root, "fuentes"));
            var dl = new Ed2kDownload(pf, UserHash.New()) { ReplyTimeout = TimeSpan.FromSeconds(5), QueueWait = TimeSpan.FromSeconds(5) };
            dl.AddSource(fake.Source(obfuscate: true), "enlace");
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                try { await dl.RunAsync(cts.Token); } catch (OperationCanceledException) { }
            check(pf.SavedSources.Count == 1 && pf.SavedSources[0].StartsWith($"127.0.0.1:{fake.Port}|{Convert.ToHexString(fake.UserHash)}"),
                $"fuentes buenas: se apuntan con su hash ({string.Join(", ", pf.SavedSources)})");
            await pf.DisposeAsync();

            var again = await PartFile.OpenAsync(fake.Link, Path.Combine(root, "fuentes"));
            check(again.SavedSources.Count == 1, "fuentes buenas: vuelven con el .part.json");
            var dl2 = new Ed2kDownload(again, UserHash.New()) { ReplyTimeout = TimeSpan.FromSeconds(5), QueueWait = TimeSpan.FromSeconds(5) };
            bool finished;
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                try { finished = await dl2.RunAsync(cts.Token); } catch (OperationCanceledException) { finished = false; }
            check(finished && dl2.Sources.Single().Origin == "guardada", "fuentes guardadas: termina sin Kad ni enlace");
            await again.DisposeAsync();
        }
        check(Ed2kDownload.ParseSaved("1.2.3.4:4662||0") is { CryptOptions: 0, UserHash: null } && Ed2kDownload.ParseSaved("basura") is null, "fuente guardada sin hash y texto inválido");
    }
}

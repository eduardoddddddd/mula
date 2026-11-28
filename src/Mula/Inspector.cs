using AmuleModern.Amule;

namespace Mula;

/// <summary>
/// Inspector del motor propio: Alt+I (o /inspector) sobre una descarga abre su mapa de partes, la salud del archivo (1) y la
/// tabla de fuentes en vivo (2); la pestaña Red (o Alt+I en Compartidos) muestra huecos de subida, cola y Kad.
/// </summary>
sealed partial class App
{
    private string? inspectHash;
    private int inspectTab = 1, inspectScroll;
    private DownloadInspect? inspect;
    private NetInspect? netInspect;

    private static readonly string Green = Ansi.Fg(110, 190, 120), Blue = Ansi.Fg(90, 150, 240), Amber = Ansi.Fg(230, 180, 80), Red = Ansi.Fg(235, 90, 90);

    private void OpenInspector()
    {
        if (!engine.IsOwn) { Say("El inspector es del motor propio de mula.", Tone.Warn); return; }
        if (view == View.Compartidos || view == View.Red) { ShowView(View.Red); return; }
        if (view != View.Descargas || Selected(View.Descargas) is not (>= 0 and var i)) { Say("Selecciona una descarga en Descargas (o usa la pestaña Red).", Tone.Warn); return; }
        inspectHash = downloads[i].Hash;
        inspect = null;
        inspectScroll = 0;
        ShowView(View.Inspector);
    }

    private async Task RefreshInspectorAsync(EcClient client)
    {
        if (view == View.Inspector && inspectHash is { } hash)
        {
            var reply = await client.RequestAsync(new(0xF4, new EcTag(0x300, 9, Convert.FromHexString(hash))), life.Token);
            inspect = reply.Operation == 0xF4 ? TelemetryJson.Read<DownloadInspect>(reply.Find(0)?.String) : null;
        }
        if (view == View.Red)
        {
            var reply = await client.RequestAsync(new(0xF5), life.Token);
            netInspect = reply.Operation == 0xF5 ? TelemetryJson.Read<NetInspect>(reply.Find(0)?.String) : null;
        }
    }

    private static string Bytes(double b) => DownloadItem.FormatBytes((ulong)Math.Max(0, b));
    private static string Speed(double b) => b < 1 ? "—" : Bytes(b) + "/s";
    private static string Clock(double seconds) => DownloadItem.FormatEta(seconds);

    private List<Line> InspectorBody(int w, int height)
    {
        var lines = new List<Line>();
        if (inspect is not { } x) { lines.Add(new Line().Add("   Cargando el inspector…", Theme.Muted)); return lines; }
        double pct = x.Size == 0 ? 0 : 100.0 * x.Done / x.Size;
        lines.Add(new Line().Add(" " + TextWidth.Fit(TextWidth.Clean(x.Name), Math.Max(10, w - 40)).TrimEnd(), Theme.Strong)
            .Add($"  {Bytes(x.Done)} de {Bytes(x.Size)} · {pct:0.0} %", Theme.Muted));
        var tabs = new Line().Add(" ");
        foreach (var (n, label) in new[] { (1, "1 Mapa y archivo"), (2, $"2 Fuentes ({x.Sources.Length})") })
            tabs.Add(label, n == inspectTab ? Theme.AccentBold + Ansi.Underline : Theme.Muted).Add("   ");
        lines.Add(tabs.Add("Esc vuelve a Descargas", Theme.Muted));
        lines.Add(new Line());
        var body = inspectTab == 2 ? SourcesPanel(x, w) : MapPanel(x, w, height - 3);
        inspectScroll = Math.Clamp(inspectScroll, 0, Math.Max(0, body.Count - (height - 3)));
        lines.AddRange(body.Skip(inspectScroll).Take(height - 3));
        return lines;
    }

    private List<Line> MapPanel(DownloadInspect x, int w, int height)
    {
        var lines = new List<Line>();
        int cols = Math.Max(10, w - 6);
        int maxRows = Math.Max(2, Math.Min(10, height - 14));
        int parts = x.Map.Length;
        int perCell = Math.Max(1, (int)Math.Ceiling(parts / (double)(cols * maxRows)));
        int cells = (parts + perCell - 1) / perCell;
        var row = new Line().Add("   ");
        for (int c = 0; c < cells; c++)
        {
            // Varias partes por celda en archivos enormes: manda la peor (lo que falta y nadie tiene).
            var range = Enumerable.Range(c * perCell, Math.Min(perCell, parts - c * perCell)).ToList();
            char state = range.Select(i => x.Map[i]).OrderBy(ch => "-PFV".IndexOf(ch)).First();
            int avail = range.Min(i => i < x.Availability.Length ? x.Availability[i] : 0);
            (string glyph, string color) = state switch
            {
                'V' => ("█", Green),
                'F' => ("▓", Blue),
                'P' => ("▒", Amber),
                _ when avail == 0 && x.Availability.Length > 0 => ("!", Red),
                _ => ("░", Ansi.Fg(Math.Min(210, 70 + 35 * avail), Math.Min(210, 70 + 35 * avail), Math.Min(210, 70 + 35 * avail))),
            };
            row.Add(glyph, color);
            if ((c + 1) % cols == 0) { lines.Add(row); row = new Line().Add("   "); }
        }
        if (row.Width > 3) lines.Add(row);
        lines.Add(new Line().Add("   █", Green).Add(" verificada  ", Theme.Muted).Add("▓", Blue).Add(" en vuelo  ", Theme.Muted).Add("▒", Amber).Add(" a medias  ", Theme.Muted)
            .Add("░", Theme.Muted).Add(" falta (más claro = más fuentes)  ", Theme.Muted).Add("!", Red).Add(" ninguna fuente la tiene", Theme.Muted)
            .Add(perCell > 1 ? $"  · {perCell} partes por celda" : "", Theme.Muted));
        lines.Add(new Line());
        Line Field(string label, string value, string style = "") => new Line().Add("   " + label.PadRight(13), Theme.Muted).Add(TextWidth.Fit(value, Math.Max(4, w - 17)).TrimEnd(), style);
        int verified = x.Map.Count(c => c == 'V'), zero = x.Map.Select((c, i) => (c, i)).Count(p => p.c != 'V' && p.i < x.Availability.Length && x.Availability[p.i] == 0);
        lines.Add(Field("Partes", $"{verified}/{x.Map.Length} verificadas · {x.InFlight} bloques en vuelo · {Bytes(x.Corrupted)} corruptos descartados" + (zero > 0 && x.Availability.Length > 0 ? $" · {zero} sin ninguna fuente" : ""), zero > 0 ? Theme.Warn : ""));
        lines.Add(Field("Velocidad", $"ahora {Speed(x.Speed)} · media {Speed(x.Average)} · pico {Speed(x.Peak)} · restante {(x.Eta is { } eta ? Clock(eta) : "—")}"));
        lines.Add(Field("HashSet", x.NeedsHashSet ? "pendiente: se pide a la primera fuente que lo tenga" : "completo (cada parte se verifica con MD4)", x.NeedsHashSet ? Theme.Warn : Theme.Ok));
        if (x.Warning is { } warn) lines.Add(Field("Aviso", "⚠ " + warn, Theme.Warn));
        if (x.Names.Length > 0) lines.Add(Field("Nombres", string.Join(" · ", x.Names.Take(4).Select(TextWidth.Clean)) + (x.Names.Length > 4 ? $" (+{x.Names.Length - 4})" : ""), x.Names.Length > 1 ? Theme.Warn : Theme.Muted));
        lines.Add(Field("Temporal", x.TempPath, Theme.Muted));
        lines.Add(Field("Destino", x.FinalDir + (x.FreeBytes is { } free ? $" · {Bytes(free)} libres" : ""), x.FreeBytes is { } f && f < x.Size - x.Done ? Theme.Error : Theme.Muted));
        lines.Add(Field("Subido", Bytes(x.Uploaded) + (x.Sequential ? " · modo secuencial" : "")));
        if (x.Preview is { } url) lines.Add(Field("Vista previa", url, Theme.Info));
        return lines;
    }

    private List<Line> SourcesPanel(DownloadInspect x, int w)
    {
        var lines = new List<Line>();
        int flex = Math.Max(12, w - 3 - 22 - 4 - 12 - 30 - 9 - 6);
        lines.Add(new Line().Add("   ").Cell("Cliente", flex, Theme.Muted).Add(" ").Cell("IP:puerto", 22, Theme.Muted).Add(" ").Cell("", 4, Theme.Muted).Add(" ")
            .Cell("Origen", 12, Theme.Muted).Add(" ").Cell("Estado", 30, Theme.Muted).Add(" ").Cell("Aportado", 9, Theme.Muted, right: true));
        if (x.Sources.Length == 0) lines.Add(new Line().Add("   Aún no hay fuentes: se buscan en Kad cada 15 min (o al quedarse sin ninguna).", Theme.Muted));
        foreach (var s in x.Sources)
        {
            string flags = (s.Obfuscated ? "O" : "·") + (s.Compressed ? "Z" : "·");
            (string state, string color) = s.State switch
            {
                "Downloading" => ($"↓ {Speed(s.Speed)}{(s.Block is { } b ? $" · bloque en {b / 1048576.0:0.0} MB" : "")}", Theme.Info),
                "Queued" => ($"en cola #{s.Rank?.ToString() ?? "?"}{Delta(s)}{(s.ReaskSeconds is { } r ? $" · reask {Clock(r)}" : "")}", Theme.Plain),
                "Connecting" => ("conectando…", Theme.Muted),
                "NothingNeeded" => ("no tiene nada que nos falte", Theme.Muted),
                "Dead" => ($"descartada: {s.Detail}", Theme.Error),
                _ => ($"{(s.ReaskSeconds is { } r2 ? $"reintento {Clock(r2)}" : "en espera")}{(s.Detail is { Length: > 0 } d ? " · " + d : "")}", Theme.Muted),
            };
            lines.Add(new Line().Add("   ").Cell(TextWidth.Clean(s.Peer), flex).Add(" ").Cell(s.Endpoint, 22, Theme.Muted).Add(" ").Cell(flags, 4, Theme.Muted).Add(" ")
                .Cell(s.Origin, 12, Theme.Muted).Add(" ").Cell(state, 30, color).Add(" ").Cell(Bytes(s.Bytes), 9, s.Bytes > 0 ? Theme.Ok : Theme.Muted, right: true));
        }
        lines.Add(new Line());
        lines.Add(new Line().Add("   O = ofuscada · Z = nos manda bloques comprimidos · reask = cuándo se vuelve a preguntar", Theme.Muted));
        return lines;

        static string Delta(SourceRow s) => s is { Rank: { } now, PreviousRank: { } before } && before != now ? (now < before ? $" ▲{before - now}" : $" ▼{now - before}") : "";
    }

    private List<Line> NetBody(int w, int height)
    {
        var lines = new List<Line>();
        if (netInspect is not { } n) { lines.Add(new Line().Add("   Cargando…", Theme.Muted)); return lines; }
        Line Field(string label, string value, string style = "") => new Line().Add("   " + label.PadRight(13), Theme.Muted).Add(TextWidth.Fit(value, Math.Max(4, w - 17)).TrimEnd(), style);

        lines.Add(new Line().Add($" Subidas {n.Uploads.Length}/{n.Slots}", Theme.AccentBold)
            .Add($"  ↑ {Speed(n.UpSpeed)} · {Bytes(n.TotalUploaded)} subidos · zlib ahorró {Bytes(n.CompressionSaved)}", Theme.Muted));
        if (n.Uploads.Length == 0) lines.Add(new Line().Add(n.HighId ? "   Nadie bajando de ti ahora mismo." : "   Nadie bajando de ti: como LowID, de fuera no pueden conectarte.", Theme.Muted));
        int flex = Math.Max(10, (w - 3 - 11 - 18 - 9 - 6 - 6) / 2);
        foreach (var u in n.Uploads)
        {
            var line = new Line().Add("   ").Cell(TextWidth.Clean(u.Peer), flex).Add(" ").Cell(TextWidth.Clean(u.File), flex, Theme.Muted).Add(" ").Cell(Speed(u.Speed), 11, Theme.Info, right: true).Add(" ");
            Bar(line, u.Slot * 100, 12, Theme.Accent);
            line.Cell($" {u.Slot * 100:0}%", 6, Theme.Muted).Add(" ").Cell($"×{u.Modifier:0.0}", 6, u.Modifier > 1 ? Theme.Ok : Theme.Muted, right: true)
                .Add(" ").Cell(u.Saved > 0 ? "z−" + Bytes(u.Saved) : "", 10, Theme.Muted);
            lines.Add(line);
        }
        lines.Add(new Line());
        lines.Add(new Line().Add($" Cola {n.Queue.Length}", Theme.AccentBold).Add("  orden = espera × créditos", Theme.Muted));
        foreach (var q in n.Queue.Take(Math.Max(3, height / 3)))
            lines.Add(new Line().Add("   ").Cell(TextWidth.Clean(q.Peer), flex).Add(" ").Cell(TextWidth.Clean(q.File), flex, Theme.Muted).Add(" ")
                .Cell($"{q.WaitMinutes:0} min", 9, Theme.Muted, right: true).Add(" ").Cell($"×{q.Modifier:0.0}", 6, q.Modifier > 1 ? Theme.Ok : Theme.Muted, right: true)
                .Add(" ").Cell($"{q.Score:0}", 10, Theme.Muted, right: true));
        lines.Add(new Line());
        lines.Add(new Line().Add(" Kad y puertos", Theme.AccentBold));
        lines.Add(Field("ID Kad", n.KadId ?? "arrancando…", Theme.Muted));
        lines.Add(Field("IP pública", n.PublicIp ?? "aún sin prueba de cortafuegos"));
        lines.Add(Field("Puertos", $"TCP {n.TcpPort} {(n.HighId ? "accesible (HighID)" : "cerrado (LowID)")} · UDP {n.UdpPort} · {n.Upnp}", n.HighId ? Theme.Ok : Theme.Warn));
        int max = Math.Max(1, n.Buckets.Max());
        int first = Array.FindIndex(n.Buckets, c => c > 0), last = Array.FindLastIndex(n.Buckets, c => c > 0);
        string spark = first < 0 ? "—" : new string(n.Buckets[first..(last + 1)].Select(c => " ▁▂▃▄▅▆▇█"[(int)Math.Round(8.0 * c / max)]).ToArray());
        lines.Add(Field("Contactos", $"{n.Contacts} vivos · cubos {first}–{last}: {spark}"));
        lines.Add(Field("Compartidos", $"{n.Shared}{(n.Hashing ? " · calculando hashes…" : "")}"));
        lines.Add(Field("Publicación", n.LastPublish is { } at ? $"{n.PublishedSources} fuentes y {n.PublishedKeywords} palabras · última {at.ToLocalTime():HH:mm}" : n.HighId ? "pendiente" : "no se publica: hace falta ser HighID",
            n.HighId ? "" : Theme.Muted));
        lines.Add(Field("Cortafuegos", n.LastFirewallCheck is { } fc ? $"última prueba {fc.ToLocalTime():HH:mm} (se repite cada hora)" : "aún sin prueba", Theme.Muted));
        inspectScroll = Math.Clamp(inspectScroll, 0, Math.Max(0, lines.Count - height));
        return [.. lines.Skip(inspectScroll).Take(height)];
    }
}

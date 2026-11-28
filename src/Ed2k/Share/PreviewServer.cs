using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Mula.Ed2k.Share;

/// <summary>
/// Vista previa por HTTP (solo GET y HEAD, una petición por conexión): <c>/preview/&lt;hash&gt;</c> sirve lo ya descargado de un
/// archivo con <c>Range</c>, para abrirlo en un reproductor al 2-3 % en modo secuencial. Si piden un trozo que aún no ha
/// llegado, espera hasta <see cref="WaitForData"/> y corta. Por defecto escucha solo en 127.0.0.1.
/// </summary>
public sealed class PreviewServer : IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly Func<string, IShareable?> resolve;
    private readonly CancellationTokenSource life = new();
    private Task? loop;

    public PreviewServer(Func<string, IShareable?> resolve, IPAddress bind, int port)
    {
        this.resolve = resolve;
        listener = new TcpListener(bind, port);
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public IPAddress Address => ((IPEndPoint)listener.LocalEndpoint).Address;
    public TimeSpan WaitForData { get; init; } = TimeSpan.FromSeconds(60);
    public string UrlFor(Ed2kFileLink link) => $"http://{(Address.Equals(IPAddress.Any) ? IPAddress.Loopback : Address)}:{Port}/preview/{link.HashHex}";

    public void Start()
    {
        listener.Start();
        loop = Task.Run(async () =>
        {
            try
            {
                while (!life.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(life.Token);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
        });
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            using var headerLimit = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
            headerLimit.CancelAfter(TimeSpan.FromSeconds(10));
            var head = await ReadHeadAsync(stream, headerLimit.Token);
            if (head is null) return;
            var lines = head.Split("\r\n");
            var request = lines[0].Split(' ');
            if (request.Length < 2 || request[0] is not ("GET" or "HEAD")) { await SimpleAsync(stream, 405, "Method Not Allowed"); return; }
            string path = request[1].Split('?')[0];
            if (!path.StartsWith("/preview/", StringComparison.Ordinal) || path.Length != "/preview/".Length + 32 || resolve(path[^32..].ToUpperInvariant()) is not { } file)
            {
                await SimpleAsync(stream, 404, "Not Found");
                return;
            }
            long size = file.Link.Size, start = 0, end = size - 1;
            bool partial = false;
            string? range = lines.Skip(1).FirstOrDefault(l => l.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))?[6..].Trim();
            if (range is not null && range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) && !range.Contains(','))
            {
                var spec = range[6..].Split('-');
                if (spec[0].Length == 0 && long.TryParse(spec[1], out long suffix)) { start = Math.Max(0, size - suffix); }
                else if (long.TryParse(spec[0], out long a))
                {
                    start = a;
                    if (spec.Length > 1 && long.TryParse(spec[1], out long b)) end = Math.Min(b, size - 1);
                }
                if (start >= size || start > end)
                {
                    await WriteAsync(stream, $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{size}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    return;
                }
                partial = true;
            }
            long length = end - start + 1;
            var sb = new StringBuilder(partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
            sb.Append($"Content-Type: {ContentType(file.Link.Name)}\r\nAccept-Ranges: bytes\r\nContent-Length: {length}\r\nConnection: close\r\nCache-Control: no-store\r\n");
            if (partial) sb.Append($"Content-Range: bytes {start}-{end}/{size}\r\n");
            sb.Append("\r\n");
            await WriteAsync(stream, sb.ToString());
            if (request[0] == "HEAD") return;

            var buffer = new byte[256 * 1024];
            long at = start;
            var waiting = System.Diagnostics.Stopwatch.StartNew();
            while (at <= end && !life.IsCancellationRequested)
            {
                long ready = Math.Min(file.AvailableFrom(at), end - at + 1);
                if (ready <= 0)
                {
                    // Aún no está: el modo secuencial lo traerá. Si tarda demasiado, se corta (el reproductor reintenta).
                    if (waiting.Elapsed > WaitForData) return;
                    await Task.Delay(500, life.Token);
                    continue;
                }
                int n = (int)Math.Min(ready, buffer.Length);
                await file.ReadAsync(at, buffer.AsMemory(0, n), life.Token);
                await stream.WriteAsync(buffer.AsMemory(0, n), life.Token);
                at += n;
                waiting.Restart();
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException or EndOfStreamException) { }
    }

    private static async Task<string?> ReadHeadAsync(NetworkStream stream, CancellationToken token)
    {
        var data = new List<byte>(1024);
        var one = new byte[1];
        while (data.Count < 16384)
        {
            if (await stream.ReadAsync(one, token) == 0) return null;
            data.Add(one[0]);
            int c = data.Count;
            if (c >= 4 && data[c - 4] == '\r' && data[c - 3] == '\n' && data[c - 2] == '\r' && data[c - 1] == '\n')
                return Encoding.ASCII.GetString(data.ToArray(), 0, c - 4);
        }
        return null;
    }

    private static Task SimpleAsync(NetworkStream s, int code, string text) =>
        WriteAsync(s, $"HTTP/1.1 {code.ToString(CultureInfo.InvariantCulture)} {text}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

    private static async Task WriteAsync(NetworkStream s, string text) => await s.WriteAsync(Encoding.ASCII.GetBytes(text));

    private static string ContentType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".mkv" => "video/x-matroska", ".webm" => "video/webm", ".mp4" or ".m4v" => "video/mp4", ".mov" => "video/quicktime",
        ".avi" or ".divx" => "video/x-msvideo", ".mpg" or ".mpeg" => "video/mpeg", ".ts" => "video/mp2t", ".wmv" => "video/x-ms-wmv",
        ".mp3" => "audio/mpeg", ".flac" => "audio/flac", ".ogg" or ".opus" => "audio/ogg", ".m4a" => "audio/mp4", ".wav" => "audio/wav",
        ".pdf" => "application/pdf", ".epub" => "application/epub+zip",
        _ => "application/octet-stream",
    };

    public async ValueTask DisposeAsync()
    {
        life.Cancel();
        listener.Stop();
        if (loop is not null) { try { await loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { } }
    }
}

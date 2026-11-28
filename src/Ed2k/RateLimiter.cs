using System.Diagnostics;

namespace Mula.Ed2k;

/// <summary>
/// Cubo de fichas compartido por varias conexiones: <see cref="BytesPerSecond"/> = 0 es sin límite. Se permite deuda de un paquete
/// (un trozo de 10 KiB pasa aunque solo quede 1 ficha) y el siguiente espera lo que haga falta; la media sale exacta.
/// </summary>
public sealed class RateLimiter
{
    private readonly Lock gate = new();
    private double tokens;
    private long last = Stopwatch.GetTimestamp();

    public long BytesPerSecond { get; set; }

    public async ValueTask TakeAsync(int bytes, CancellationToken token = default)
    {
        while (true)
        {
            long rate = BytesPerSecond;
            if (rate <= 0) return;
            double wait;
            lock (gate)
            {
                long now = Stopwatch.GetTimestamp();
                tokens = Math.Min(tokens + Stopwatch.GetElapsedTime(last, now).TotalSeconds * rate, rate / 4.0); // ráfaga máx. 250 ms
                last = now;
                if (tokens > 0)
                {
                    tokens -= bytes;
                    return;
                }
                wait = (-tokens + 1) / rate;
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(wait, 0.001, 1)), token);
        }
    }
}

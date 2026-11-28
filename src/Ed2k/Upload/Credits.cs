using System.Collections.Concurrent;
using System.Text.Json;

namespace Mula.Ed2k.Upload;

/// <summary>
/// Créditos por hash de usuario, como clientcredits.met de eMule: quien nos ha dado datos sube en nuestra cola.
/// Modificador = min(2·bajado/subido, √(bajado en MB + 2)), entre 1 y 10; con menos de 1 MB bajado, 1.
/// Sin SecureIdent (no lo implementamos): un hash se podría suplantar, pero solo da prioridad en la cola.
/// </summary>
public sealed class CreditStore(string? path = null)
{
    public sealed class Credit
    {
        public long Uploaded { get; set; }   // lo que le hemos subido
        public long Downloaded { get; set; } // lo que nos ha dado
        public DateTime LastSeen { get; set; }
    }

    private readonly ConcurrentDictionary<string, Credit> credits = Load(path);

    public Credit Get(byte[] userHash) => credits.GetOrAdd(Convert.ToHexString(userHash), _ => new Credit());

    public void AddUploaded(byte[] userHash, long bytes)
    {
        var c = Get(userHash);
        lock (c) { c.Uploaded += bytes; c.LastSeen = DateTime.UtcNow; }
    }

    public void AddDownloaded(byte[] userHash, long bytes)
    {
        var c = Get(userHash);
        lock (c) { c.Downloaded += bytes; c.LastSeen = DateTime.UtcNow; }
    }

    public double Modifier(byte[] userHash)
    {
        if (!credits.TryGetValue(Convert.ToHexString(userHash), out var c) || c.Downloaded < 1_000_000) return 1;
        double byRatio = c.Uploaded == 0 ? 10 : c.Downloaded * 2.0 / c.Uploaded;
        double bySize = Math.Sqrt(c.Downloaded / 1048576.0 + 2);
        return Math.Clamp(Math.Min(byRatio, bySize), 1, 10);
    }

    public void Save()
    {
        if (path is null) return;
        // Como eMule: se olvida a quien no vemos en 5 meses.
        var keep = credits.Where(kv => DateTime.UtcNow - kv.Value.LastSeen < TimeSpan.FromDays(150)).ToDictionary();
        try
        {
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(keep));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (IOException) { }
    }

    private static ConcurrentDictionary<string, Credit> Load(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path) && JsonSerializer.Deserialize<Dictionary<string, Credit>>(File.ReadAllText(path)) is { } saved)
                return new(saved);
        }
        catch (Exception e) when (e is JsonException or IOException) { }
        return new();
    }
}

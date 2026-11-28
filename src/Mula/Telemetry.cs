using System.Text.Json;

namespace Mula;

// Telemetría del inspector (motor propio → interfaz), en JSON dentro de una etiqueta EC (operaciones propias 0xF4 y 0xF5).

/// <summary>Una fuente de una descarga, tal como la ve el gestor.</summary>
sealed record SourceRow(string Peer, string Endpoint, string Origin, string State, bool Obfuscated, bool Compressed, double Speed, long Bytes,
    long? Block, uint? Rank, uint? PreviousRank, double? ReaskSeconds, string? Detail);

/// <summary>
/// Inspector de una descarga. <see cref="Map"/> lleva una letra por parte: V verificada, F con bloques en vuelo, P escrita a
/// medias, - sin nada; <see cref="Availability"/>, cuántas fuentes tienen cada parte.
/// </summary>
sealed record DownloadInspect(string Name, string Hash, long Size, long Done, string Map, int[] Availability, int InFlight, long Corrupted,
    double Speed, double Average, double Peak, double? Eta, bool NeedsHashSet, string[] Names, string? Warning, string TempPath, string FinalDir,
    long? FreeBytes, long Uploaded, bool Sequential, string? Preview, SourceRow[] Sources);

sealed record UploadRow(string Peer, string File, string State, double Speed, long Session, double Slot, long Saved, double Modifier, double Score,
    double WaitMinutes, long Total);

/// <summary>Subidas, cola y Kad.</summary>
sealed record NetInspect(string? KadId, string? PublicIp, int TcpPort, int UdpPort, bool HighId, int Contacts, int[] Buckets, int Slots,
    double UpSpeed, long TotalUploaded, long CompressionSaved, UploadRow[] Uploads, UploadRow[] Queue, int Shared, bool Hashing,
    int PublishedSources, int PublishedKeywords, DateTime? LastPublish, DateTime? LastFirewallCheck, string Upnp);

static class TelemetryJson
{
    public static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T? Read<T>(string? json) => json is null ? default : JsonSerializer.Deserialize<T>(json, Options);
}

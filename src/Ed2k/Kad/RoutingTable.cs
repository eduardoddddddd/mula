namespace Mula.Ed2k.Kad;

/// <summary>
/// Tabla Kademlia con 128 cubos por distancia XOR (cubo i: distancias con el bit i como más alto), K contactos por cubo.
/// aMule usa un árbol de zonas que se parte de forma dinámica; para un cliente el resultado práctico es el mismo:
/// muchos vecinos cercanos y pocos lejanos.
/// </summary>
public sealed class RoutingTable(UInt128 self, int k = 10)
{
    private sealed class Entry(KadContact contact)
    {
        public KadContact Contact = contact;
        public DateTime LastSeen = DateTime.UtcNow;
        public int Failures;
    }

    private readonly List<Entry>[] buckets = Enumerable.Range(0, 128).Select(_ => new List<Entry>()).ToArray();
    private readonly Lock gate = new();

    public UInt128 Self { get; } = self;
    public int K { get; } = k;

    public int Count { get { lock (gate) return buckets.Sum(b => b.Count); } }

    public static int BucketIndex(UInt128 distance) => distance == 0 ? -1 : 127 - (int)UInt128.LeadingZeroCount(distance);

    /// <summary>Bits iniciales que comparten dos ID: cuanto más alto, más cerca.</summary>
    public static int SharedPrefix(UInt128 a, UInt128 b) => (int)UInt128.LeadingZeroCount(a ^ b);

    /// <summary>Añade o refresca. Con el cubo lleno, sustituye al peor contacto si tiene fallos; si no, descarta el nuevo.</summary>
    public bool Add(KadContact contact)
    {
        int index = BucketIndex(contact.Id ^ Self);
        if (index < 0) return false;
        lock (gate)
        {
            var bucket = buckets[index];
            int at = bucket.FindIndex(e => e.Contact.Id == contact.Id);
            if (at >= 0)
            {
                var e = bucket[at];
                // Un ID ya conocido con otra IP solo se acepta si llega verificado (evita secuestros baratos).
                if (!e.Contact.Address.Equals(contact.Address) && !contact.Verified) return false;
                e.Contact = contact with { Verified = contact.Verified || e.Contact.Verified };
                e.LastSeen = DateTime.UtcNow;
                e.Failures = 0;
                bucket.RemoveAt(at);
                bucket.Add(e);
                return true;
            }
            if (bucket.Count >= K)
            {
                var worst = bucket.Where(e => e.Failures > 0).OrderByDescending(e => e.Failures).FirstOrDefault();
                if (worst is null) return false;
                bucket.Remove(worst);
            }
            bucket.Add(new Entry(contact));
            return true;
        }
    }

    public void Fail(UInt128 id, int dropAfter = 2)
    {
        int index = BucketIndex(id ^ Self);
        if (index < 0) return;
        lock (gate)
        {
            var bucket = buckets[index];
            var e = bucket.Find(x => x.Contact.Id == id);
            if (e is null) return;
            if (++e.Failures >= dropAfter) bucket.Remove(e);
        }
    }

    public IReadOnlyList<KadContact> Closest(UInt128 target, int count)
    {
        lock (gate)
            return buckets.SelectMany(b => b).Select(e => e.Contact)
                .OrderBy(c => c.Id ^ target).Take(count).ToList();
    }

    public IReadOnlyList<KadContact> All()
    {
        lock (gate) return buckets.SelectMany(b => b).Select(e => e.Contact).ToList();
    }

    /// <summary>Cuántos contactos hay por cubo no vacío, del más lejano (127) al más cercano.</summary>
    public IReadOnlyList<(int Bucket, int Count)> Histogram()
    {
        lock (gate)
            return buckets.Select((b, i) => (i, b.Count)).Where(x => x.Count > 0).OrderByDescending(x => x.i).ToList();
    }
}

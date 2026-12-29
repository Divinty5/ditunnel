using System.Net;
using System.Text;

namespace DiTunnel.Infrastructure.Xray;

/// <summary>Reads country CIDRs from Xray's local GeoIPList protobuf database.</summary>
public sealed class GeoIpDatabase
{
    // The UI holds this read-only index for its entire lifetime. Keep compact
    // value arrays, with one country string per protobuf group, not per CIDR.
    private readonly List<string> countries = [];
    private readonly List<(uint Network, int Country)>?[] ipv4 = new List<(uint, int)>?[33];
    // For IPv6 /0 through /64, all lower bits of a normalized network are zero.
    private readonly List<(ulong Network, int Country)>?[] ipv6High = new List<(ulong, int)>?[65];
    private readonly List<(UInt128 Network, int Country)>?[] ipv6Full = new List<(UInt128, int)>?[129];

    public static GeoIpDatabase Load(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > 64 * 1024 * 1024) throw new FormatException("GeoIP database is too large.");
        var database = new GeoIpDatabase();
        var list = new Reader(bytes);
        while (list.More)
        {
            var tag = list.Varint();
            if (tag == 10) database.ReadCountry(list.Bytes()); else list.Skip(tag);
        }
        // Tuple order includes the group ordinal so the last rule wins on ties.
        Sort(database.ipv4);
        Sort(database.ipv6High);
        Sort(database.ipv6Full);
        return database;
    }

    private static void Sort<T>(List<T>?[] buckets)
    {
        foreach (var bucket in buckets)
        {
            if (bucket is null) continue;
            bucket.Sort();
            bucket.TrimExcess();
        }
    }

    private void ReadCountry(ReadOnlySpan<byte> message)
    {
        var reader = new Reader(message);
        string? code = null;
        var reverse = false;
        // Read metadata before CIDRs: protobuf field order is not significant.
        while (reader.More)
        {
            var tag = reader.Varint();
            if (tag == 10) code = Encoding.ASCII.GetString(reader.Bytes()).ToUpperInvariant();
            else if (tag == 24) reverse = reader.Varint() != 0;
            else reader.Skip(tag);
        }
        if (reverse || code is not { Length: 2 } || !code.All(c => c is >= 'A' and <= 'Z') || code is "EU" or "AP" or "ZZ") return;
        var country = countries.Count;
        countries.Add(code);
        reader = new Reader(message);
        while (reader.More)
        {
            var tag = reader.Varint();
            if (tag != 18) { reader.Skip(tag); continue; }
            var cidr = new Reader(reader.Bytes());
            ReadOnlySpan<byte> address = default;
            uint prefix = 0;
            while (cidr.More)
            {
                var field = cidr.Varint();
                if (field == 10) address = cidr.Bytes();
                else if (field == 16) prefix = cidr.Varint();
                else cidr.Skip(field);
            }
            if (address.Length is not (4 or 16) || prefix > address.Length * 8) throw new FormatException("Invalid GeoIP CIDR.");
            var network = Network(Number(address), (int)prefix, address.Length * 8);
            if (address.Length == 4) (ipv4[prefix] ??= []).Add(((uint)network, country));
            else if (prefix <= 64) (ipv6High[prefix] ??= []).Add(((ulong)(network >> 64), country));
            else (ipv6Full[prefix] ??= []).Add((network, country));
        }
    }

    public string? FindCountry(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        var number = Number(bytes);
        if (bytes.Length == 4)
        {
            for (var prefix = 32; prefix >= 0; prefix--)
                if (ipv4[prefix] is { } bucket && Lookup(bucket, (uint)Network(number, prefix, 32)) is { } code)
                    return code;
        }
        else
        {
            for (var prefix = 128; prefix > 64; prefix--)
                if (ipv6Full[prefix] is { } bucket && Lookup(bucket, Network(number, prefix, 128)) is { } code)
                    return code;
            var high = number >> 64;
            for (var prefix = 64; prefix >= 0; prefix--)
                if (ipv6High[prefix] is { } bucket && Lookup(bucket, (ulong)Network(high, prefix, 64)) is { } code)
                    return code;
        }
        return null;
    }

    private string? Lookup<T>(List<(T Network, int Country)> bucket, T network) where T : struct, IComparable<T>, IEquatable<T>
    {
        // No real group has index int.MaxValue. Its insertion point is just
        // after every duplicate of this network, if present.
        var index = ~bucket.BinarySearch((network, int.MaxValue)) - 1;
        if (index < 0 || !bucket[index].Network.Equals(network)) return null;
        return countries[bucket[index].Country];
    }

    private static UInt128 Number(ReadOnlySpan<byte> bytes)
    {
        UInt128 number = 0;
        foreach (var b in bytes) number = (number << 8) | b;
        return number;
    }
    private static UInt128 Network(UInt128 number, int prefix, int bits) => prefix == 0 ? 0 : number >> (bits - prefix) << (bits - prefix);

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> remaining = data;
        public bool More => !remaining.IsEmpty;
        public uint Varint()
        {
            uint value = 0;
            for (var shift = 0; shift <= 28; shift += 7)
            {
                if (remaining.IsEmpty) throw new FormatException("Truncated GeoIP data.");
                var b = remaining[0]; remaining = remaining[1..];
                if (shift == 28 && b > 15) throw new FormatException("Invalid GeoIP integer.");
                value |= (uint)(b & 127) << shift;
                if (b < 128) return value;
            }
            throw new FormatException("Invalid GeoIP integer.");
        }
        public ReadOnlySpan<byte> Bytes()
        {
            var length = Varint();
            if (length > remaining.Length) throw new FormatException("Truncated GeoIP field.");
            var result = remaining[..(int)length]; remaining = remaining[(int)length..]; return result;
        }
        public void Skip(uint tag)
        {
            switch (tag & 7)
            {
                case 0: Varint(); break;
                case 2: Bytes(); break;
                case 1: Fixed(8); break;
                case 5: Fixed(4); break;
                default: throw new FormatException("Unsupported GeoIP field.");
            }
        }
        private void Fixed(int length)
        {
            if (remaining.Length < length) throw new FormatException("Truncated GeoIP field.");
            remaining = remaining[length..];
        }
    }
}

using System.Net;
using System.Text;

namespace DiTunnel.Infrastructure.Xray.Tests;

public sealed class GeoIpDatabaseTests
{
    private static byte[] Field(byte tag, byte[] payload) => [tag, .. Varint((uint)payload.Length), .. payload];
    private static byte[] Varint(uint value)
    {
        var bytes = new List<byte>();
        do { var next = (byte)(value & 127); value >>= 7; bytes.Add((byte)(next | (value > 0 ? 128 : 0))); } while (value > 0);
        return bytes.ToArray();
    }
    private static byte[] Country(string code, string ip, byte prefix, bool reverse = false)
        => Field(10, [.. Field(18, [.. Field(10, IPAddress.Parse(ip).GetAddressBytes()), 16, .. Varint(prefix)]), .. Field(10, Encoding.ASCII.GetBytes(code)), 24, (byte)(reverse ? 1 : 0)]);

    [Fact] public void MatchesBoundariesLongestPrefixAndBothAddressFamilies()
    {
        var db = GeoIpDatabase.Load([.. Country("SE", "192.0.2.0", 24), .. Country("US", "192.0.2.128", 25), .. Country("DE", "2001:db8::", 32)]);
        Assert.Equal("SE", db.FindCountry(IPAddress.Parse("192.0.2.0")));
        Assert.Equal("SE", db.FindCountry(IPAddress.Parse("192.0.2.127")));
        Assert.Equal("US", db.FindCountry(IPAddress.Parse("192.0.2.255")));
        Assert.Equal("US", db.FindCountry(IPAddress.Parse("::ffff:192.0.2.255")));
        Assert.Null(db.FindCountry(IPAddress.Parse("192.0.3.0")));
        Assert.Equal("DE", db.FindCountry(IPAddress.Parse("2001:db8:ffff::1")));
        Assert.Null(db.FindCountry(IPAddress.Parse("2001:db9::1")));
    }
    [Fact] public void KeepsLastDuplicateInUnsortedGroupsAndDoesNotMatchThePrecedingNetwork()
    {
        var db = GeoIpDatabase.Load([
            .. Country("FR", "203.0.113.1", 24), .. Country("US", "192.0.2.0", 24),
            .. Country("SE", "203.0.113.231", 24), .. Country("DE", "198.51.100.0", 24),
            .. Country("GB", "203.0.113.127", 32), .. Country("ZZ", "203.0.113.0", 24)]);
        Assert.Equal("SE", db.FindCountry(IPAddress.Parse("203.0.113.0")));
        Assert.Equal("GB", db.FindCountry(IPAddress.Parse("::ffff:203.0.113.127")));
        Assert.Equal("SE", db.FindCountry(IPAddress.Parse("203.0.113.255")));
        Assert.Null(db.FindCountry(IPAddress.Parse("192.0.1.1")));
        Assert.Null(db.FindCountry(IPAddress.Parse("198.51.101.1")));
        Assert.Null(db.FindCountry(IPAddress.Parse("255.255.255.255")));
    }

    [Fact] public void LongestPrefixAcrossBothHalvesOfIpv6AndDefaultRoutes()
    {
        var db = GeoIpDatabase.Load([
            .. Country("US", "0.0.0.0", 0), .. Country("DE", "::", 0),
            .. Country("FR", "2001:db8:0:1::1", 64), .. Country("NL", "2001:db8:0:1:8000::", 65),
            .. Country("SE", "2001:db8:0:1:8000::1", 128), .. Country("CA", "2001:db8:0:1:ffff::", 64),
            .. Country("jp", "2001:db8:0:1:8000::1", 128)]);
        Assert.Equal("US", db.FindCountry(IPAddress.Parse("192.0.2.99")));
        Assert.Equal("DE", db.FindCountry(IPAddress.Parse("2001:db8:0:2::")));
        Assert.Equal("CA", db.FindCountry(IPAddress.Parse("2001:db8:0:1:7fff:ffff:ffff:ffff")));
        Assert.Equal("NL", db.FindCountry(IPAddress.Parse("2001:db8:0:1:8000::")));
        Assert.Equal("JP", db.FindCountry(IPAddress.Parse("2001:db8:0:1:8000::1")));
        Assert.Equal("NL", db.FindCountry(IPAddress.Parse("2001:db8:0:1:ffff:ffff:ffff:ffff")));
    }

    [Fact] public void SkipsNonCountryAndReverseRules()
    {
        var db = GeoIpDatabase.Load([.. Country("PRIVATE", "10.0.0.0", 8), .. Country("US", "192.0.2.0", 24, true)]);
        Assert.Null(db.FindCountry(IPAddress.Parse("10.1.2.3")));
        Assert.Null(db.FindCountry(IPAddress.Parse("192.0.2.1")));
    }
    [Fact] public void RejectsTruncatedAndInvalidFields()
    {
        Assert.Throws<FormatException>(() => GeoIpDatabase.Load([10, 100, 1]));
        Assert.Throws<FormatException>(() => GeoIpDatabase.Load([0xff, 0xff, 0xff, 0xff, 0xff]));
        Assert.Throws<FormatException>(() => GeoIpDatabase.Load(Country("SE", "192.0.2.0", 33)));
    }
}

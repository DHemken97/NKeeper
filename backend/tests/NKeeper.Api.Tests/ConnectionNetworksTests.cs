using NKeeper.Api.Inventory.Scanning;

namespace NKeeper.Api.Tests;

/// <summary>Which connections scans record: the networks set in Settings ▸ Limits.</summary>
public sealed class ConnectionNetworksTests
{
    [Fact]
    public void No_networks_records_everything()
    {
        Assert.True(ConnectionNetworks.TryParse("  ", out var networks, out var error));
        Assert.Null(error);
        Assert.Empty(networks);
        Assert.True(ConnectionNetworks.Includes(networks, "8.8.8.8"));
        Assert.Null(ConnectionNetworks.Format(networks));
    }

    [Fact]
    public void Only_addresses_inside_the_networks_are_recorded()
    {
        Assert.True(ConnectionNetworks.TryParse("10.0.0.0/8, 192.168.1.0/24\nfd00::/8", out var networks, out _));

        Assert.True(ConnectionNetworks.Includes(networks, "10.200.3.4"));
        Assert.True(ConnectionNetworks.Includes(networks, "192.168.1.250"));
        Assert.True(ConnectionNetworks.Includes(networks, "::ffff:10.0.0.9"));
        Assert.True(ConnectionNetworks.Includes(networks, "fd12::1"));
        Assert.False(ConnectionNetworks.Includes(networks, "192.168.2.1"));
        Assert.False(ConnectionNetworks.Includes(networks, "8.8.8.8"));
        Assert.False(ConnectionNetworks.Includes(networks, "2001:db8::1"));
        Assert.False(ConnectionNetworks.Includes(networks, "not an address"));
    }

    [Fact]
    public void Entries_are_tidied_host_bits_cleared_and_duplicates_dropped()
    {
        Assert.True(ConnectionNetworks.TryParse("10.1.2.3/8; 10.0.0.0/8 172.16.5.1 ,192.168.0.0/16", out var networks, out _));

        Assert.Equal("10.0.0.0/8, 172.16.5.1/32, 192.168.0.0/16", ConnectionNetworks.Format(networks));
        Assert.Equal(networks, ConnectionNetworks.Parse(ConnectionNetworks.Format(networks)));
    }

    [Theory]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0/8")]
    [InlineData("10.0.0.0/")]
    [InlineData("10.0.0.0/-1")]
    [InlineData("example.com")]
    [InlineData("10.0.0.0/8, internet")]
    public void Anything_else_is_refused_naming_the_entry(string text)
    {
        Assert.False(ConnectionNetworks.TryParse(text, out _, out var error));
        Assert.Contains("isn't a network", error, StringComparison.Ordinal);
    }

    [Fact]
    public void At_most_so_many_networks()
    {
        var many = string.Join(", ", Enumerable.Range(0, ConnectionNetworks.MaxNetworks + 1).Select(i => $"10.{i}.0.0/16"));

        Assert.False(ConnectionNetworks.TryParse(many, out _, out var error));
        Assert.Contains("at most 64", error, StringComparison.Ordinal);
    }
}

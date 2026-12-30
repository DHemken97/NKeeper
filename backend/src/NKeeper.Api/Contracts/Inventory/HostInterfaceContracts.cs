using System.ComponentModel.DataAnnotations;
using NKeeper.Api.Inventory;
using NKeeper.Infrastructure.Inventory;

namespace NKeeper.Api.Contracts.Inventory;

/// <summary>A network interface of a host. One with nothing filled in is ignored.</summary>
public sealed record HostInterfaceRequest : IValidatableObject
{
    [StringLength(HostInterface.NameMaxLength, ErrorMessage = "Interface names can be at most 128 characters.")]
    public string? Name { get; init; }

    [StringLength(32)]
    public string? MacAddress { get; init; }

    [StringLength(HostInterface.NetworkNameMaxLength, ErrorMessage = "Network names can be at most 100 characters.")]
    public string? NetworkName { get; init; }

    [Range(1, 4094, ErrorMessage = "A VLAN is a number from 1 to 4094.")]
    public int? VlanId { get; init; }

    /// <summary>The network's gateway, as scans find it; ignored when it isn't a MAC address.</summary>
    [StringLength(32)]
    public string? GatewayMac { get; init; }

    [MaxLength(HostInterface.MaxAddresses, ErrorMessage = "An interface can have at most 50 IP addresses.")]
    public HostInterfaceAddressRequest[] Addresses { get; init; } = [];

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.IsNullOrWhiteSpace(MacAddress) && !NetworkAddress.TryNormalizeMac(MacAddress, out _))
        {
            yield return new ValidationResult("Enter a MAC address like AA:BB:CC:DD:EE:FF.", ["macAddress"]);
        }
    }
}

/// <summary>An IP address of an interface. One with nothing filled in is ignored.</summary>
public sealed record HostInterfaceAddressRequest : IValidatableObject
{
    /// <summary>With or without its prefix length: "10.0.0.5" or "10.0.0.5/24".</summary>
    [StringLength(49)]
    public string? Address { get; init; }

    /// <summary>The address it's reached on from elsewhere, through NAT.</summary>
    [StringLength(45)]
    public string? NatAddress { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var hasNat = !string.IsNullOrWhiteSpace(NatAddress);
        if (string.IsNullOrWhiteSpace(Address))
        {
            if (hasNat)
            {
                yield return new ValidationResult("Enter the IP address the NAT address leads to.", ["address"]);
            }
        }
        else if (!NetworkAddress.TryNormalizeInterfaceAddress(Address, out _))
        {
            yield return new ValidationResult("Enter a valid IP address, e.g. 10.0.0.5 or 10.0.0.5/24.", ["address"]);
        }

        if (hasNat && !NetworkAddress.TryNormalizeIp(NatAddress!, out _))
        {
            yield return new ValidationResult("Enter a valid IPv4 or IPv6 address.", ["natAddress"]);
        }
    }
}

/// <param name="Name">What the system calls it, e.g. "eth0".</param>
/// <param name="NetworkName">The network it's on, as the users call it.</param>
/// <param name="VlanId">Its VLAN tag, when it has one.</param>
/// <param name="GatewayMac">The MAC address of the network's default gateway, found by scans.</param>
public sealed record HostInterfaceResponse(
    string? Name, string? MacAddress, string? NetworkName, int? VlanId, IReadOnlyList<HostInterfaceAddressResponse> Addresses, string? GatewayMac = null);

/// <param name="Address">With its prefix length when known: "10.0.0.5/24".</param>
/// <param name="NatAddress">The address it's reached on from elsewhere, through NAT.</param>
public sealed record HostInterfaceAddressResponse(string Address, string? NatAddress = null);

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using NKeeper.Api.RemoteSessions;

namespace NKeeper.Api.Migration;

/// <summary>What a network card is plugged in to on the host.</summary>
/// <param name="Kind">"bridge" (a Linux or Open vSwitch bridge), "network" (a libvirt network) or "direct" (a host interface used straight, macvtap).</param>
internal sealed record VmInterface(string Kind, string Name, string? Mac);

/// <summary>A drive with a file or device behind it.</summary>
/// <param name="Target">The drive as the VM knows it, e.g. <c>vda</c> or <c>hda</c>.</param>
/// <param name="Device">"disk", "lun", "cdrom" or "floppy".</param>
internal sealed record VmDrive(string Target, string Device, string Path);

/// <summary>What a libvirt VM's definition needs from the host it starts on.</summary>
/// <param name="PciDevices">Host PCI devices passed through to it, as <c>0000:01:00.0</c>.</param>
internal sealed record VmNeeds(
    string? Arch,
    string? Machine,
    string? Emulator,
    long MemoryKiB,
    IReadOnlyList<VmInterface> Interfaces,
    IReadOnlyList<VmDrive> Drives,
    IReadOnlyList<string> Pools,
    IReadOnlyList<string> PciDevices)
{
    /// <summary>Everything this definition or another needs (the saved one, and the one it runs with); this one's machine wins.</summary>
    public VmNeeds With(VmNeeds other) => new(
        Arch ?? other.Arch,
        Machine ?? other.Machine,
        Emulator ?? other.Emulator,
        Math.Max(MemoryKiB, other.MemoryKiB),
        [.. Interfaces.Concat(other.Interfaces).Distinct()],
        [.. Drives.Concat(other.Drives).Distinct()],
        [.. Pools.Concat(other.Pools).Distinct(StringComparer.Ordinal)],
        [.. PciDevices.Concat(other.PciDevices).Distinct(StringComparer.Ordinal)]);
}

/// <summary>
/// Checks, before a libvirt VM moves, that the new host has everything its definition refers to:
/// the bridges, libvirt networks and host interfaces its network cards use, its storage pools, the
/// ISO in its CD drive, PCI devices passed through, its QEMU binary and machine type. libvirt checks
/// these only when the VM starts, which during a migration is after it was stopped and moved.
/// </summary>
internal static partial class LibvirtDefinition
{
    /// <summary>Reads a definition (<c>virsh dumpxml</c>).</summary>
    public static VmNeeds Parse(string xml)
    {
        XElement domain;
        try
        {
            domain = XDocument.Parse(xml).Root ?? throw new XmlException("It's empty.");
        }
        catch (XmlException ex)
        {
            throw new SessionException(SessionErrorCodes.ConnectionFailed, $"NKeeper couldn't read the VM's libvirt definition: {ex.Message}");
        }

        var type = domain.Element("os")?.Element("type");
        var devices = domain.Element("devices");
        var interfaces = new List<VmInterface>();
        foreach (var nic in devices?.Elements("interface") ?? [])
        {
            var source = nic.Element("source");
            var name = (string?)nic.Attribute("type") switch
            {
                "bridge" => (string?)source?.Attribute("bridge"),
                "network" => (string?)source?.Attribute("network"),
                "direct" => (string?)source?.Attribute("dev"),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(name))
            {
                interfaces.Add(new VmInterface((string)nic.Attribute("type")!, name.Trim(), (string?)nic.Element("mac")?.Attribute("address")));
            }
        }

        var drives = new List<VmDrive>();
        var pools = new List<string>();
        foreach (var disk in devices?.Elements("disk") ?? [])
        {
            var source = disk.Element("source");
            var target = (string?)disk.Element("target")?.Attribute("dev") ?? "?";
            var device = (string?)disk.Attribute("device") ?? "disk";
            var path = (string?)disk.Attribute("type") switch
            {
                "file" => (string?)source?.Attribute("file"),
                "block" => (string?)source?.Attribute("dev"),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(path))
            {
                drives.Add(new VmDrive(target, device, path));
            }
            else if ((string?)disk.Attribute("type") == "volume" && (string?)source?.Attribute("pool") is { Length: > 0 } pool)
            {
                pools.Add(pool);
            }
        }

        var pci = (devices?.Elements("hostdev") ?? [])
            .Where(h => (string?)h.Attribute("type") == "pci" && ((string?)h.Attribute("mode") ?? "subsystem") == "subsystem")
            .Select(h => PciAddress(h.Element("source")?.Element("address")))
            .OfType<string>()
            .ToList();

        return new VmNeeds(
            (string?)type?.Attribute("arch"),
            (string?)type?.Attribute("machine"),
            devices?.Element("emulator")?.Value.Trim() is { Length: > 0 } emulator ? emulator : null,
            MemoryKiB(domain.Element("memory")),
            interfaces,
            drives,
            [.. pools.Distinct(StringComparer.Ordinal)],
            pci);
    }

    /// <summary>
    /// The disks the move would leave behind: a disk in the saved definition (what an offline move
    /// defines on the new host) that the VM doesn't run with (what NKeeper plans from) blocks it, as the
    /// VM wouldn't start there. One it runs with that isn't saved (attached until it stops) is a note.
    /// </summary>
    public static void CheckDrives(VmNeeds saved, VmNeeds running, IReadOnlyList<GuestDisk> planned, string vm, string target, List<string> blockers, List<string> notes)
    {
        var moving = planned.Select(d => d.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var drive in saved.Drives.Where(d => d.Device is "disk" or "lun" && !moving.Contains(d.Path)))
        {
            blockers.Add(
                $"Disk {drive.Target} ({drive.Path}) is in “{vm}”'s saved definition, but “{vm}” isn't running with it (it was added for its next start). " +
                $"NKeeper moves the disks it runs with, so it wouldn't start on {target}. Restart “{vm}” so it runs with its saved definition, then check again.");
        }

        var kept = saved.Drives.Select(d => d.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var drive in running.Drives.Where(d => d.Device is "disk" or "lun" && !kept.Contains(d.Path)))
        {
            notes.Add($"Disk {drive.Target} ({drive.Path}) is attached to “{vm}” only until it stops (it isn't in its saved definition), so after a move that stops it, it isn't attached on {target}.");
        }
    }

    /// <summary>A script for the new host that answers, section by section, whether it has what <paramref name="needs"/> lists.</summary>
    /// <param name="virsh">How to run virsh there.</param>
    public static string CheckScript(VmNeeds needs, string virsh)
    {
        var script = new StringBuilder();
        void Add(FormattableString line) => script.Append(line.ToString(CultureInfo.InvariantCulture));

        Add($"echo '@@caps'; {virsh} capabilities 2>/dev/null; echo '@@mem'; awk '/^MemAvailable:/ {{ print $2 }}' /proc/meminfo; ");
        foreach (var (kind, name) in needs.Interfaces.Select(n => (n.Kind, n.Name)).Distinct().Where(n => Checkable(n.Kind, n.Name)))
        {
            if (kind == "network")
            {
                Add($"echo '@@network {name}'; {virsh} net-info '{name}' 2>&1; ");
            }
            else
            {
                Add($"echo '@@{kind} {name}'; [ -e '/sys/class/net/{name}' ] && echo found; ");
            }
        }

        foreach (var pool in needs.Pools.Where(p => LibvirtName().IsMatch(p)))
        {
            Add($"echo '@@pool {pool}'; {virsh} pool-info '{pool}' 2>&1; ");
        }

        foreach (var path in Media(needs).Select(d => d.Path).Distinct(StringComparer.Ordinal).Where(p => StorageTrace.IsSafePath(p)))
        {
            Add($"echo '@@file {path}'; [ -e '{path}' ] && echo found; ");
        }

        foreach (var address in needs.PciDevices)
        {
            Add($"echo '@@pci {address}'; [ -e '/sys/bus/pci/devices/{address}' ] && echo found; ");
        }

        if (needs.Emulator is { } emulator && StorageTrace.IsSafePath(emulator))
        {
            Add($"echo '@@emulator'; [ -x '{emulator}' ] && echo found; ");
        }

        return script.Append("exit 0").ToString();
    }

    /// <summary>What the new host lacks, from <see cref="CheckScript"/>'s output.</summary>
    /// <param name="movesWithVm">Whether a file is on storage that moves with the VM (so it can't be on the new host yet).</param>
    public static void CheckHost(VmNeeds needs, string output, string vm, string target, Func<string, bool> movesWithVm, List<string> blockers, List<string> notes)
    {
        var sections = LibvirtMover.Sections(output);
        bool Found(string key) => sections.GetValueOrDefault(key)?.Contains("found") == true;

        foreach (var cards in needs.Interfaces.GroupBy(n => (n.Kind, n.Name)))
        {
            var (kind, name) = cards.Key;
            var plugged = $"“{vm}” plugs {Cards(cards)} in to";
            if (!Checkable(kind, name))
            {
                notes.Add($"NKeeper couldn't check {target} has the {(kind == "network" ? "libvirt network" : "interface")} “{name}” that “{vm}” uses: the name has characters it doesn't put in a command.");
                continue;
            }

            switch (kind)
            {
                case "bridge" when !Found($"bridge {name}"):
                    blockers.Add($"{plugged} bridge {name}, which {target} doesn't have. Create the bridge on {target}, on the same network, first.");
                    break;
                case "direct" when !Found($"direct {name}"):
                    blockers.Add($"{plugged} the host's interface {name} directly (macvtap), and {target} has no interface {name}.");
                    break;
                case "network":
                    var active = Field(sections, $"network {name}", "Active");
                    if (active is null)
                    {
                        blockers.Add($"{plugged} libvirt network {name}, which isn't defined on {target}. Define it there first (virsh net-define).");
                    }
                    else if (active != "yes")
                    {
                        blockers.Add($"{plugged} libvirt network {name}, which isn't started on {target}. Start it there first (virsh net-start {name}, and virsh net-autostart {name} so it starts with the host).");
                    }

                    break;
            }
        }

        foreach (var pool in needs.Pools)
        {
            if (!LibvirtName().IsMatch(pool))
            {
                notes.Add($"NKeeper couldn't check {target} has the storage pool “{pool}” that “{vm}” uses: the name has characters it doesn't put in a command.");
                continue;
            }

            var state = Field(sections, $"pool {pool}", "State");
            if (state is null)
            {
                blockers.Add($"“{vm}” has a disk in libvirt storage pool {pool}, which isn't defined on {target}. Define it there first (virsh pool-define).");
            }
            else if (state != "running")
            {
                blockers.Add($"“{vm}” has a disk in libvirt storage pool {pool}, which isn't started on {target}. Start it there first (virsh pool-start {pool}, and virsh pool-autostart {pool}).");
            }
        }

        foreach (var drive in Media(needs).DistinctBy(d => d.Path))
        {
            if (!StorageTrace.IsSafePath(drive.Path))
            {
                notes.Add($"NKeeper couldn't check {target} has {drive.Path}, in “{vm}”'s {drive.Device} drive: the path has characters it doesn't put in a command.");
            }
            else if (!movesWithVm(drive.Path) && !Found($"file {drive.Path}"))
            {
                blockers.Add($"“{vm}”'s {drive.Device} drive {drive.Target} holds {drive.Path}, which isn't on {target}. Eject it, or copy it to the same path on {target}, first.");
            }
        }

        foreach (var address in needs.PciDevices)
        {
            if (!Found($"pci {address}"))
            {
                blockers.Add($"“{vm}” is given the host's PCI device {address} (passthrough), and {target} has no device at {address}.");
            }
            else
            {
                notes.Add($"“{vm}” is given the host's PCI device {address} (passthrough). {target} has a device there: check it's the same kind of device, and that nothing else on {target} uses it.");
            }
        }

        var arch = CapabilitiesArch(sections, needs.Arch);
        if (needs.Emulator is { } emulator && StorageTrace.IsSafePath(emulator) && !Found("emulator"))
        {
            var theirs = arch?.Element("emulator")?.Value.Trim();
            blockers.Add(
                $"“{vm}”'s definition starts it with {emulator}, which {target} doesn't have{(string.IsNullOrEmpty(theirs) ? "" : $" (its QEMU is {theirs})")}. " +
                $"Install it on {target}, or change the definition's emulator to a QEMU both hosts have, first.");
        }

        CheckMachine(sections, arch, needs, vm, target, blockers);

        if (sections.GetValueOrDefault("mem")?.FirstOrDefault() is { } line && long.TryParse(line, out var available) && needs.MemoryKiB > available)
        {
            notes.Add($"{target} has {MigrationPlanner.Size(available * 1024)} of memory free, and “{vm}” is given {MigrationPlanner.Size(needs.MemoryKiB * 1024)}: it may not start there, or crowd out what already runs there.");
        }
    }

    /// <summary>The new host's QEMU can run the VM's architecture, and offers its machine type (e.g. <c>pc-i440fx-rhel7.0.0</c>, which newer QEMUs drop).</summary>
    private static void CheckMachine(Dictionary<string, List<string>> sections, XElement? arch, VmNeeds needs, string vm, string target, List<string> blockers)
    {
        if (needs.Arch is null || sections.GetValueOrDefault("caps") is not { Count: > 0 })
        {
            return; // The capabilities couldn't be read: libvirt checks when it starts.
        }

        if (arch is null)
        {
            if (Capabilities(sections) is not null)
            {
                blockers.Add($"{target}'s QEMU can't run {needs.Arch} VMs, and “{vm}” is one.");
            }

            return;
        }

        var machines = arch.Descendants("machine")
            .SelectMany(m => new[] { m.Value.Trim(), (string?)m.Attribute("canonical") })
            .Where(m => !string.IsNullOrEmpty(m))
            .Select(m => m!)
            .ToHashSet(StringComparer.Ordinal);
        if (needs.Machine is not { } machine || machines.Count == 0 || machines.Contains(machine))
        {
            return;
        }

        var family = machine.Split('-') is { Length: >= 3 } parts ? $"{parts[0]}-{parts[1]}-" : null;
        var offered = family is null ? [] : machines.Where(m => m.StartsWith(family, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        blockers.Add(
            $"“{vm}” uses machine type {machine}, which {target}'s QEMU doesn't offer{(offered.Count > 0 ? $" (it has {string.Join(", ", offered.TakeLast(6))})" : "")}. " +
            "Change the VM's machine type to one both hosts have first.");
    }

    private static XElement? CapabilitiesArch(Dictionary<string, List<string>> sections, string? arch) =>
        arch is null
            ? null
            : Capabilities(sections)?.Elements("guest").Select(g => g.Element("arch")).FirstOrDefault(a => (string?)a?.Attribute("name") == arch);

    private static XElement? Capabilities(Dictionary<string, List<string>> sections)
    {
        try
        {
            return sections.GetValueOrDefault("caps") is { Count: > 0 } lines ? XDocument.Parse(string.Join('\n', lines)).Root : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>A <c>Name: value</c> line of virsh's <c>net-info</c> or <c>pool-info</c>, or null when it said there's no such thing.</summary>
    private static string? Field(Dictionary<string, List<string>> sections, string key, string field) =>
        (sections.GetValueOrDefault(key) ?? [])
            .Select(l => l.Split(':', 2))
            .FirstOrDefault(p => p.Length == 2 && p[0].Trim() == field)?[1].Trim();

    private static IEnumerable<VmDrive> Media(VmNeeds needs) => needs.Drives.Where(d => d.Device is "cdrom" or "floppy");

    private static bool Checkable(string kind, string name) => (kind == "network" ? LibvirtName() : InterfaceName()).IsMatch(name);

    private static string Cards(IEnumerable<VmInterface> cards)
    {
        var macs = cards.Select(c => c.Mac).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return macs.Count switch
        {
            0 => "a network card",
            1 => $"its network card {macs[0]}",
            _ => $"its network cards {string.Join(", ", macs)}",
        };
    }

    /// <summary>A hostdev's PCI address, as sysfs names it (<c>0000:01:00.0</c>).</summary>
    private static string? PciAddress(XElement? address)
    {
        int? Part(string name) =>
            (string?)address?.Attribute(name) is { } value && int.TryParse(value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value[2..] : value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n) ? n : null;

        return address is null || Part("bus") is not { } bus || Part("slot") is not { } slot || Part("function") is not { } function
            ? null
            : string.Create(CultureInfo.InvariantCulture, $"{Part("domain") ?? 0:x4}:{bus:x2}:{slot:x2}.{function:x1}");
    }

    /// <summary>libvirt's <c>memory</c> element in KiB, whatever its unit.</summary>
    private static long MemoryKiB(XElement? memory)
    {
        if (memory is null || !long.TryParse(memory.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return 0;
        }

        double bytes = ((string?)memory.Attribute("unit") ?? "KiB") switch
        {
            "b" or "bytes" => value,
            "KB" => value * 1e3,
            "MB" => value * 1e6,
            "M" or "MiB" => value * 1024d * 1024,
            "GB" => value * 1e9,
            "G" or "GiB" => value * 1024d * 1024 * 1024,
            "TB" => value * 1e12,
            "T" or "TiB" => value * 1024d * 1024 * 1024 * 1024,
            _ => value * 1024d,
        };
        return (long)(bytes / 1024);
    }

    /// <summary>A network interface's name (at most 15 characters).</summary>
    [GeneratedRegex(@"^[A-Za-z0-9_.:@+-]{1,15}$")]
    private static partial Regex InterfaceName();

    /// <summary>A libvirt network or storage pool name NKeeper puts in single quotes.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9_.+-]{1,100}$")]
    private static partial Regex LibvirtName();
}

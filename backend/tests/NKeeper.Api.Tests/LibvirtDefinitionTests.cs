using NKeeper.Api.Migration;
using NKeeper.Api.Storage;

namespace NKeeper.Api.Tests;

/// <summary>
/// Before a libvirt VM moves, the new host is checked for what its definition refers to: bridges,
/// libvirt networks, host interfaces, storage pools, the ISO in its CD drive, PCI devices, QEMU and
/// its machine type; and the saved definition is checked for disks the move would leave behind.
/// </summary>
public sealed class LibvirtDefinitionTests
{
    private const string Virsh = "virsh";

    /// <summary>Like a real VM's: three bridges, two image files, an empty CD drive.</summary>
    private const string Proxy = """
        <domain type='kvm' id='4'>
          <name>proxy</name>
          <memory unit='KiB'>4194304</memory>
          <os>
            <type arch='x86_64' machine='pc-i440fx-rhel7.0.0'>hvm</type>
          </os>
          <devices>
            <emulator>/usr/libexec/qemu-kvm</emulator>
            <disk type='file' device='disk'>
              <source file='/vmimages/proxy/proxy_os.img' index='3'/>
              <target dev='vda' bus='virtio'/>
            </disk>
            <disk type='file' device='disk'>
              <source file='/vmimages/proxy/proxy_swap.img' index='2'/>
              <target dev='vdb' bus='virtio'/>
            </disk>
            <disk type='file' device='cdrom'>
              <target dev='hda' bus='ide'/>
              <readonly/>
            </disk>
            <interface type='bridge'>
              <mac address='52:54:00:a2:7f:49'/>
              <source bridge='brLan'/>
            </interface>
            <interface type='bridge'>
              <mac address='52:54:00:1f:f4:d5'/>
              <source bridge='brPub'/>
            </interface>
            <interface type='bridge'>
              <mac address='52:54:00:7d:db:ee'/>
              <source bridge='brDmz'/>
            </interface>
          </devices>
        </domain>
        """;

    /// <summary>What <c>virsh capabilities</c> says about x86_64, trimmed.</summary>
    private const string Capabilities = """
        @@caps
        <capabilities>
          <guest>
            <os_type>hvm</os_type>
            <arch name='x86_64'>
              <emulator>/usr/libexec/qemu-kvm</emulator>
              <machine maxCpus='240'>pc-i440fx-rhel7.6.0</machine>
              <machine canonical='pc-i440fx-rhel7.6.0' maxCpus='240'>pc</machine>
              <machine maxCpus='710'>pc-q35-rhel9.6.0</machine>
              <machine canonical='pc-q35-rhel9.6.0' maxCpus='4096'>q35</machine>
              <domain type='kvm'/>
            </arch>
          </guest>
        </capabilities>

        """;

    private static readonly IReadOnlyList<GuestDisk> ProxyDisks =
    [
        new("vda", "/vmimages/proxy/proxy_os.img", DiskLayouts.Local, null, []),
        new("vdb", "/vmimages/proxy/proxy_swap.img", DiskLayouts.Local, null, []),
    ];

    private static (List<string> Blockers, List<string> Notes) Check(VmNeeds needs, string output, Func<string, bool>? movesWithVm = null)
    {
        var (blockers, notes) = (new List<string>(), new List<string>());
        LibvirtDefinition.CheckHost(needs, output, "proxy", "kvm-b", movesWithVm ?? (_ => false), blockers, notes);
        return (blockers, notes);
    }

    private static string Found(params string[] keys) => string.Concat(keys.Select(k => $"@@{k}\nfound\n"));

    private static VmNeeds Needs(string devices, string os = "<type arch='x86_64' machine='pc-q35-rhel9.6.0'>hvm</type>") =>
        LibvirtDefinition.Parse($"<domain><memory unit='GiB'>2</memory><os>{os}</os><devices>{devices}</devices></domain>");

    [Fact]
    public void Parse_ReadsTheNetworkCards_Drives_Qemu_AndMemory()
    {
        var needs = LibvirtDefinition.Parse(Proxy);

        Assert.Equal(
            [new VmInterface("bridge", "brLan", "52:54:00:a2:7f:49"), new VmInterface("bridge", "brPub", "52:54:00:1f:f4:d5"), new VmInterface("bridge", "brDmz", "52:54:00:7d:db:ee")],
            needs.Interfaces);
        Assert.Equal([new VmDrive("vda", "disk", "/vmimages/proxy/proxy_os.img"), new VmDrive("vdb", "disk", "/vmimages/proxy/proxy_swap.img")], needs.Drives);
        Assert.Equal(("x86_64", "pc-i440fx-rhel7.0.0", "/usr/libexec/qemu-kvm", 4194304L), (needs.Arch, needs.Machine, needs.Emulator, needs.MemoryKiB));
        Assert.Empty(needs.Pools);
        Assert.Empty(needs.PciDevices);
    }

    [Fact]
    public void Parse_ReadsNetworks_DirectInterfaces_Pools_Isos_AndPciPassthrough()
    {
        var needs = Needs("""
            <interface type='network'><mac address='52:54:00:00:00:01'/><source network='default'/></interface>
            <interface type='direct'><source dev='eno2' mode='bridge'/></interface>
            <interface type='user'/>
            <disk type='volume' device='disk'><source pool='fast' volume='web.qcow2'/><target dev='vda'/></disk>
            <disk type='block' device='lun'><source dev='/dev/disk/by-id/wwn-0x5000'/><target dev='sda'/></disk>
            <disk type='file' device='cdrom'><source file='/isos/rhel9.iso'/><target dev='hda'/></disk>
            <hostdev mode='subsystem' type='pci' managed='yes'><source><address domain='0x0000' bus='0x3b' slot='0x00' function='0x1'/></source></hostdev>
            <hostdev mode='subsystem' type='usb'><source><vendor id='0x1234'/><product id='0x5678'/></source></hostdev>
            """);

        Assert.Equal([new VmInterface("network", "default", "52:54:00:00:00:01"), new VmInterface("direct", "eno2", null)], needs.Interfaces);
        Assert.Equal([new VmDrive("sda", "lun", "/dev/disk/by-id/wwn-0x5000"), new VmDrive("hda", "cdrom", "/isos/rhel9.iso")], needs.Drives);
        Assert.Equal(["fast"], needs.Pools);
        Assert.Equal(["0000:3b:00.1"], needs.PciDevices);
        Assert.Equal(2L * 1024 * 1024, needs.MemoryKiB);
    }

    [Fact]
    public void ABridgeTheNewHostLacks_BlocksTheMove_NamingTheNetworkCard()
    {
        var needs = LibvirtDefinition.Parse(Proxy);

        var (blockers, _) = Check(needs, Capabilities.Replace("pc-i440fx-rhel7.6.0</machine>", "pc-i440fx-rhel7.6.0</machine><machine>pc-i440fx-rhel7.0.0</machine>", StringComparison.Ordinal)
            + Found("bridge brLan", "bridge brPub", "emulator"));

        var blocker = Assert.Single(blockers);
        Assert.Equal("“proxy” plugs its network card 52:54:00:7d:db:ee in to bridge brDmz, which kvm-b doesn't have. Create the bridge on kvm-b, on the same network, first.", blocker);
    }

    [Fact]
    public void TwoCardsOnAMissingBridge_AreOneBlocker()
    {
        var needs = Needs("""
            <interface type='bridge'><mac address='52:54:00:00:00:01'/><source bridge='br0'/></interface>
            <interface type='bridge'><mac address='52:54:00:00:00:02'/><source bridge='br0'/></interface>
            """);

        var (blockers, _) = Check(needs, "");

        Assert.Equal(["“proxy” plugs its network cards 52:54:00:00:00:01, 52:54:00:00:00:02 in to bridge br0, which kvm-b doesn't have. Create the bridge on kvm-b, on the same network, first."], blockers);
    }

    [Fact]
    public void ALibvirtNetwork_MustBeDefinedAndStarted_AndAHostInterfaceThere()
    {
        var needs = Needs("""
            <interface type='network'><source network='default'/></interface>
            <interface type='network'><source network='isolated'/></interface>
            <interface type='network'><source network='lab'/></interface>
            <interface type='direct'><source dev='eno2'/></interface>
            """);

        var (blockers, _) = Check(needs, """
            @@network default
            Name:           default
            Active:         yes
            @@network isolated
            Name:           isolated
            Active:         no
            @@network lab
            error: failed to get network 'lab'
            error: Network not found: no network with matching name 'lab'
            @@direct eno2
            """);

        Assert.Equal(
            [
                "“proxy” plugs a network card in to libvirt network isolated, which isn't started on kvm-b. Start it there first (virsh net-start isolated, and virsh net-autostart isolated so it starts with the host).",
                "“proxy” plugs a network card in to libvirt network lab, which isn't defined on kvm-b. Define it there first (virsh net-define).",
                "“proxy” plugs a network card in to the host's interface eno2 directly (macvtap), and kvm-b has no interface eno2.",
            ],
            blockers);
    }

    [Fact]
    public void AStoragePool_MustBeDefinedAndRunning()
    {
        var needs = Needs("""
            <disk type='volume' device='disk'><source pool='fast' volume='a'/><target dev='vda'/></disk>
            <disk type='volume' device='disk'><source pool='slow' volume='b'/><target dev='vdb'/></disk>
            <disk type='volume' device='disk'><source pool='gone' volume='c'/><target dev='vdc'/></disk>
            """);

        var (blockers, _) = Check(needs, """
            @@pool fast
            Name:           fast
            State:          running
            @@pool slow
            Name:           slow
            State:          inactive
            @@pool gone
            error: failed to get pool 'gone'
            """);

        Assert.Equal(
            [
                "“proxy” has a disk in libvirt storage pool slow, which isn't started on kvm-b. Start it there first (virsh pool-start slow, and virsh pool-autostart slow).",
                "“proxy” has a disk in libvirt storage pool gone, which isn't defined on kvm-b. Define it there first (virsh pool-define).",
            ],
            blockers);
    }

    [Fact]
    public void AnIsoInTheCdDrive_MustBeOnTheNewHost_UnlessItMovesWithTheVm()
    {
        var needs = Needs("""
            <disk type='file' device='cdrom'><source file='/isos/rhel9.iso'/><target dev='hda'/></disk>
            <disk type='file' device='cdrom'><source file='/srv/vms/tools.iso'/><target dev='hdb'/></disk>
            <disk type='file' device='floppy'><source file='/isos/drivers.img'/><target dev='fda'/></disk>
            """);

        var (blockers, _) = Check(needs, Found("file /isos/drivers.img"), path => path.StartsWith("/srv/vms/", StringComparison.Ordinal));

        Assert.Equal(["“proxy”'s cdrom drive hda holds /isos/rhel9.iso, which isn't on kvm-b. Eject it, or copy it to the same path on kvm-b, first."], blockers);
    }

    [Fact]
    public void AMachineTypeTheNewQemuDropped_BlocksTheMove_NamingTheOnesItHas()
    {
        var needs = LibvirtDefinition.Parse(Proxy);

        var (blockers, _) = Check(needs, Capabilities + Found("bridge brLan", "bridge brPub", "bridge brDmz", "emulator"));

        Assert.Equal(
            ["“proxy” uses machine type pc-i440fx-rhel7.0.0, which kvm-b's QEMU doesn't offer (it has pc-i440fx-rhel7.6.0). Change the VM's machine type to one both hosts have first."],
            blockers);
    }

    [Fact]
    public void AMachineTypeByAlias_OrAnUnreadableCapabilities_IsFine()
    {
        var byAlias = Needs("", "<type arch='x86_64' machine='q35'>hvm</type>");

        Assert.Empty(Check(byAlias, Capabilities).Blockers);
        Assert.Empty(Check(LibvirtDefinition.Parse(Proxy), "@@caps\n" + Found("bridge brLan", "bridge brPub", "bridge brDmz", "emulator")).Blockers);
    }

    [Fact]
    public void AnArchitectureTheNewQemuCantRun_BlocksTheMove()
    {
        var needs = Needs("", "<type arch='aarch64' machine='virt'>hvm</type>");

        Assert.Equal(["kvm-b's QEMU can't run aarch64 VMs, and “proxy” is one."], Check(needs, Capabilities).Blockers);
    }

    [Fact]
    public void AnEmulatorTheNewHostLacks_BlocksTheMove_NamingItsQemu()
    {
        var needs = Needs("<emulator>/usr/bin/qemu-system-x86_64</emulator>");

        Assert.Equal(
            ["“proxy”'s definition starts it with /usr/bin/qemu-system-x86_64, which kvm-b doesn't have (its QEMU is /usr/libexec/qemu-kvm). Install it on kvm-b, or change the definition's emulator to a QEMU both hosts have, first."],
            Check(needs, Capabilities).Blockers);
    }

    [Fact]
    public void PciPassthrough_NeedsADeviceThere_AndIsAlwaysANote()
    {
        var needs = Needs("""
            <hostdev mode='subsystem' type='pci'><source><address domain='0x0000' bus='0x3b' slot='0x00' function='0x0'/></source></hostdev>
            <hostdev mode='subsystem' type='pci'><source><address domain='0x0000' bus='0x5e' slot='0x00' function='0x0'/></source></hostdev>
            """);

        var (blockers, notes) = Check(needs, Found("pci 0000:3b:00.0"));

        Assert.Equal(["“proxy” is given the host's PCI device 0000:5e:00.0 (passthrough), and kvm-b has no device at 0000:5e:00.0."], blockers);
        Assert.Contains(notes, n => n.StartsWith("“proxy” is given the host's PCI device 0000:3b:00.0 (passthrough). kvm-b has a device there", StringComparison.Ordinal));
    }

    [Fact]
    public void LessMemoryFreeThanTheVmIsGiven_IsANote()
    {
        var (blockers, notes) = Check(Needs(""), "@@mem\n1048576\n");

        Assert.Empty(blockers);
        Assert.Equal(["kvm-b has 1 GiB of memory free, and “proxy” is given 2 GiB: it may not start there, or crowd out what already runs there."], notes);
    }

    [Fact]
    public void CheckScript_AsksForEachThing_AndLeavesOutNamesItCantQuote()
    {
        var needs = Needs("""
            <emulator>/usr/libexec/qemu-kvm</emulator>
            <interface type='bridge'><source bridge='br0'/></interface>
            <interface type='bridge'><source bridge='br0'/></interface>
            <interface type='bridge'><source bridge="br';reboot"/></interface>
            <interface type='network'><source network='default'/></interface>
            <disk type='volume' device='disk'><source pool='fast' volume='a'/><target dev='vda'/></disk>
            <disk type='file' device='cdrom'><source file='/isos/a.iso'/><target dev='hda'/></disk>
            <hostdev mode='subsystem' type='pci'><source><address domain='0x0000' bus='0x3b' slot='0x00' function='0x0'/></source></hostdev>
            """);

        var script = LibvirtDefinition.CheckScript(needs, Virsh);

        Assert.Equal(
            "echo '@@caps'; virsh capabilities 2>/dev/null; echo '@@mem'; awk '/^MemAvailable:/ { print $2 }' /proc/meminfo; "
            + "echo '@@bridge br0'; [ -e '/sys/class/net/br0' ] && echo found; "
            + "echo '@@network default'; virsh net-info 'default' 2>&1; "
            + "echo '@@pool fast'; virsh pool-info 'fast' 2>&1; "
            + "echo '@@file /isos/a.iso'; [ -e '/isos/a.iso' ] && echo found; "
            + "echo '@@pci 0000:3b:00.0'; [ -e '/sys/bus/pci/devices/0000:3b:00.0' ] && echo found; "
            + "echo '@@emulator'; [ -x '/usr/libexec/qemu-kvm' ] && echo found; exit 0",
            script);
        Assert.Contains(Check(needs, "").Notes, n => n.Contains("“br';reboot”", StringComparison.Ordinal));
    }

    [Fact]
    public void ADiskOnlyInTheSavedDefinition_BlocksTheMove()
    {
        var saved = LibvirtDefinition.Parse(Proxy);
        var running = saved with { Drives = [saved.Drives[0]] };
        var (blockers, notes) = (new List<string>(), new List<string>());

        LibvirtDefinition.CheckDrives(saved, running, [ProxyDisks[0]], "proxy", "kvm-b", blockers, notes);

        Assert.Equal(
            ["Disk vdb (/vmimages/proxy/proxy_swap.img) is in “proxy”'s saved definition, but “proxy” isn't running with it (it was added for its next start). NKeeper moves the disks it runs with, so it wouldn't start on kvm-b. Restart “proxy” so it runs with its saved definition, then check again."],
            blockers);
        Assert.Empty(notes);
    }

    [Fact]
    public void ADiskAttachedOnlyUntilTheVmStops_IsANote()
    {
        var running = LibvirtDefinition.Parse(Proxy);
        var saved = running with { Drives = [running.Drives[0]] };
        var (blockers, notes) = (new List<string>(), new List<string>());

        LibvirtDefinition.CheckDrives(saved, running, ProxyDisks, "proxy", "kvm-b", blockers, notes);

        Assert.Empty(blockers);
        Assert.Equal(["Disk vdb (/vmimages/proxy/proxy_swap.img) is attached to “proxy” only until it stops (it isn't in its saved definition), so after a move that stops it, it isn't attached on kvm-b."], notes);
    }

    [Fact]
    public void SameDisksEverywhere_AndEverythingThere_IsFine()
    {
        var needs = LibvirtDefinition.Parse(Proxy);
        var (blockers, notes) = (new List<string>(), new List<string>());

        LibvirtDefinition.CheckDrives(needs, needs, ProxyDisks, "proxy", "kvm-b", blockers, notes);
        var host = Check(needs, Capabilities.Replace("pc-i440fx-rhel7.6.0</machine>", "pc-i440fx-rhel7.6.0</machine><machine>pc-i440fx-rhel7.0.0</machine>", StringComparison.Ordinal)
            + Found("bridge brLan", "bridge brPub", "bridge brDmz", "emulator") + "@@mem\n16000000\n");

        Assert.Empty(blockers.Concat(notes).Concat(host.Blockers).Concat(host.Notes));
    }
}

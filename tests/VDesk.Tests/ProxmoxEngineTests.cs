using VDesk.Application.Workspace;
using VDesk.Domain;
using VDesk.Engines.Proxmox;

namespace VDesk.Tests;

public sealed class ProxmoxEngineTests
{
    [Fact]
    public void ParseResourceId_ValidatesCompositeNodeTypeVmidAndBlocksPathTraversal()
    {
        var qemu = ProxmoxApiParser.ParseResourceId("pve-01/qemu/105");
        Assert.Equal("pve-01", qemu.Node);
        Assert.Equal("qemu", qemu.VmType);
        Assert.Equal(105, qemu.VmId);

        Assert.Throws<ArgumentException>(() => ProxmoxApiParser.ParseResourceId("../../etc/qemu/105"));
        Assert.Throws<ArgumentException>(() => ProxmoxApiParser.ParseResourceId("pve/docker/105"));
        Assert.Throws<ArgumentException>(() => ProxmoxApiParser.ParseResourceId("pve/qemu/10"));
    }

    [Fact]
    public void ValidateBaseHttpsUrlAndTokenId_EnforceHttpsAndRealmSyntax()
    {
        Assert.Equal("https://192.168.0.42:8006", ProxmoxApiParser.ValidateBaseHttpsUrl("https://192.168.0.42:8006/api2/json"));
        Assert.Throws<ArgumentException>(() => ProxmoxApiParser.ValidateBaseHttpsUrl("http://192.168.0.42:8006"));

        Assert.Equal("root@pam!vdesk", ProxmoxApiParser.ValidateApiTokenId("root@pam!vdesk"));
        Assert.Throws<ArgumentException>(() => ProxmoxApiParser.ValidateApiTokenId("root@pam"));
    }

    [Fact]
    public void ParseClusterVmResourcesAndSnapshots_SkipsTemplatesAndCurrentPseudoSnapshot()
    {
        const string clusterJson = """
            {
              "data": [
                { "node": "pve", "type": "qemu", "vmid": 100, "name": "k8s-master", "status": "running", "maxcpu": 4, "cpu": 0.254, "maxmem": 8589934592, "uptime": 3600, "template": 0 },
                { "node": "pve", "type": "lxc",  "vmid": 102, "name": "adguard-dns", "status": "stopped", "maxcpu": 2, "cpu": 0.0,   "maxmem": 1073741824, "uptime": 0,    "template": 0 },
                { "node": "pve", "type": "qemu", "vmid": 9000, "name": "ubuntu-cloudinit-tpl", "status": "stopped", "template": 1 }
              ]
            }
            """;

        var resources = ProxmoxApiParser.ParseClusterVmResources(clusterJson, "proxmox:home");
        Assert.Equal(2, resources.Count);

        var lxc = resources.Single(r => r.Name == "adguard-dns");
        Assert.Equal(ComputeKind.LxcContainer, lxc.Kind);
        Assert.Equal("pve/lxc/102", lxc.ResourceId);

        var vm = resources.Single(r => r.Name == "k8s-master");
        Assert.Equal(8192, vm.MemoryAssignedMB);
        Assert.Equal(25.4, vm.CpuUsagePercent);

        // Verify MergeDiscoveredResources maps Proxmox resources to SSH/RDP rather than localhost:2179
        var doc = WorkspaceRepository.CreateDefaultDocument();
        WorkspaceRepository.MergeDiscoveredResources(doc, [vm with { IpAddress = "192.168.0.150" }]);
        Assert.Single(doc.Connections);
        Assert.Equal(TransportKind.Ssh, doc.Connections[0].Transport);
        Assert.Equal("192.168.0.150", doc.Connections[0].Host);
        Assert.Equal(22, doc.Connections[0].Port);

        const string snapJson = """
            {
              "data": [
                { "name": "clean-install", "snaptime": 1700000000 },
                { "name": "current", "running": 1 }
              ]
            }
            """;
        var snaps = ProxmoxApiParser.ParseSnapshots(snapJson);
        Assert.Single(snaps);
        Assert.Equal("clean-install", snaps[0].Name);
    }

    [Fact]
    public void TryExtractPrimaryIpv4FromInterfacesJson_ParsesBothLxcAndQemuGuestAgent()
    {
        const string lxcJson = """
            { "data": [ { "name": "lo", "inet": "127.0.0.1/8" }, { "name": "eth0", "inet": "192.168.0.55/24" } ] }
            """;
        Assert.Equal("192.168.0.55", ProxmoxApiParser.TryExtractPrimaryIpv4FromInterfacesJson(lxcJson));

        const string qgaJson = """
            {
              "data": {
                "result": [
                  { "name": "eth0", "ip-addresses": [ { "ip-address-type": "ipv4", "ip-address": "192.168.0.88" } ] }
                ]
              }
            }
            """;
        Assert.Equal("192.168.0.88", ProxmoxApiParser.TryExtractPrimaryIpv4FromInterfacesJson(qgaJson));
    }
}

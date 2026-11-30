using VDesk.Application.Localization;
using VDesk.Application.Workspace;
using VDesk.Domain;
using Xunit;

namespace VDesk.Tests;

public sealed class FoundationTests
{
    [Theory]
    [InlineData("ko", "대시보드")]
    [InlineData("en", "Dashboard")]
    [InlineData("ja", "ダッシュボード")]
    [InlineData("zh", "仪表盘")]
    public void LocalizationService_LoadsAllEmbeddedJsonLocales(string code, string expected)
    {
        var loc = new LocalizationService(code);
        Assert.Equal(code, loc.CurrentCode);
        Assert.Equal(expected, loc["App.Dashboard"]);
    }

    [Fact]
    public async Task WorkspaceRepository_RoundTripsAndPreservesUserCustomizationsOnMerge()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"vdesk-test-{Guid.NewGuid():N}.json");
        try
        {
            var repo = new WorkspaceRepository(tempFile);
            var doc = await repo.LoadAsync();

            var discovered = new[]
            {
                new ComputeResource
                {
                    EngineId = "hyperv-local",
                    ResourceId = "GUID-1",
                    Name = "Media-VM",
                    Kind = ComputeKind.VirtualMachine,
                    State = ResourceState.Running
                }
            };

            var addedFirst = WorkspaceRepository.MergeDiscoveredResources(doc, discovered);
            Assert.True(addedFirst);
            Assert.Single(doc.Connections);
            Assert.Equal(SecurityPreset.Isolated, doc.Connections[0].SecurityPolicy.Preset);

            // Customize folder & policy, save, reload, and re-merge: user customization must survive!
            doc.Connections[0] = doc.Connections[0] with
            {
                FolderId = "fld-work",
                SecurityPolicy = SessionSecurityPolicy.FromPreset(SecurityPreset.Work)
            };
            await repo.SaveAsync(doc);

            var reloaded = await repo.LoadAsync();
            var addedSecond = WorkspaceRepository.MergeDiscoveredResources(reloaded, discovered);
            Assert.False(addedSecond);
            Assert.Single(reloaded.Connections);
            Assert.Equal("fld-work", reloaded.Connections[0].FolderId);
            Assert.Equal(SecurityPreset.Work, reloaded.Connections[0].SecurityPolicy.Preset);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void AppBranding_ReadsMetadataWithDefaultFallback()
    {
        Assert.False(string.IsNullOrWhiteSpace(AppBranding.DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(AppBranding.AppId));
    }
}

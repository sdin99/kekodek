using VDesk.Domain;
using VDesk.Engines.Containers;

namespace VDesk.Tests;

public sealed class ContainerEngineTests
{
    [Fact]
    public void ValidateContainerId_AcceptsValidHexAndBlocksPathTraversalOrFlags()
    {
        Assert.Equal("a1b2c3d4e5f6", SecurityValidator.ValidateContainerId("A1B2C3D4E5F6"));
        Assert.Throws<ArgumentException>(() => SecurityValidator.ValidateContainerId("../../images/json"));
        Assert.Throws<ArgumentException>(() => SecurityValidator.ValidateContainerId("--privileged"));
        Assert.Throws<ArgumentException>(() => SecurityValidator.ValidateContainerId("short123"));
    }

    [Fact]
    public void ContainerApiParser_ExtractsNamesStatesImagesAndPortMappings()
    {
        const string sampleDockerJson = """
            [
              {
                "Id": "9f8e7d6c5b4a3210fedcba9876543210",
                "Names": ["/redis-cache"],
                "Image": "redis:7-alpine",
                "State": "running",
                "Ports": [
                  { "IP": "0.0.0.0", "PrivatePort": 6379, "PublicPort": 6379, "Type": "tcp" }
                ]
              },
              {
                "Id": "1234567890abcdef1234567890abcdef",
                "Names": ["/db-migrate"],
                "Image": "postgres:17",
                "State": "exited",
                "Ports": []
              }
            ]
            """;

        var resources = ContainerApiParser.ParseContainersJson(sampleDockerJson);
        Assert.Equal(2, resources.Count);

        var redis = resources.Single(r => r.Name == "redis-cache");
        Assert.Equal("9f8e7d6c5b4a", redis.ResourceId);
        Assert.Equal(ResourceState.Running, redis.State);
        Assert.Contains("redis:7-alpine", redis.SwitchOrNetwork);
        Assert.Contains("6379→6379/tcp", redis.SwitchOrNetwork);

        var pg = resources.Single(r => r.Name == "db-migrate");
        Assert.Equal(ResourceState.Off, pg.State);
    }
}

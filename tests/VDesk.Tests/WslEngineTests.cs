using VDesk.Domain;
#if WINDOWS_TESTS
using VDesk.Engines.Wsl;
#endif

namespace VDesk.Tests;

public sealed class WslEngineTests
{
#if WINDOWS_TESTS
    [Fact]
    public void WslOutputParser_ParsesDefaultRunningAndStoppedDistrosCleanly()
    {
        const string sample = """
              NAME                   STATE           VERSION
            * Ubuntu-24.04           Running         2
              Debian                 Stopped         2
            """;

        var distros = WslOutputParser.ParseListVerbose(sample);
        Assert.Equal(2, distros.Count);
        Assert.Equal("Ubuntu-24.04", distros[0].Name);
        Assert.Equal(ResourceState.Running, distros[0].State);
        Assert.True(distros[0].IsDefault);

        Assert.Equal("Debian", distros[1].Name);
        Assert.Equal(ResourceState.Off, distros[1].State);
        Assert.False(distros[1].IsDefault);
    }
#endif
}

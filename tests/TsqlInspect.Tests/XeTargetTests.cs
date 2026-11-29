using TsqlInspect.Cli;
using TsqlInspect.Features.ExtendedEvents;

namespace TsqlInspect.Tests;

public class XeTargetTests
{
    [Theory]
    [InlineData(true, null, "ring_buffer", null)]
    [InlineData(false, null, "event_file", "active*.xel")]
    [InlineData(true, "other.xel", "event_file", "other.xel")]
    public void AutoSelectsReadableTarget(bool running, string? file, string source, string? pattern)
    {
        var session = new XeSessionInfo("diagnostics", running,
            [new("ring_buffer", null, null), new("event_file", "configured.xel", "active_0_123.xel")]);
        Assert.Equal((source, pattern), XeReader.SelectTarget(session, "auto", file));
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("ring_buffer")]
    public void StoppedRingOnlySessionReportsUnsupported(string target)
    {
        var session = new XeSessionInfo("diagnostics", false, [new("ring_buffer", null, null)]);
        var error = Assert.Throws<CliException>(() => XeReader.SelectTarget(session, target, null));
        Assert.Equal(ErrorCodes.NotSupported, error.Code);
    }
}

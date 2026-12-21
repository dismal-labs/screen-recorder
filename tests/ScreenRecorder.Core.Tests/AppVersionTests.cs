namespace ScreenRecorder.Core.Tests;

public class AppVersionTests
{
    [Theory]
    [InlineData("0.2.0+7ae6040ec45b52739fa28c9fa69798d85d5a0b1b", "0.2.0", "7ae6040")]
    [InlineData("0.3.1-alpha.0.4+7ae6040ec45b52739fa28c9fa69798d85d5a0b1b", "0.3.1-alpha.0.4", "7ae6040")]
    [InlineData("1.0.0-beta.1+abc", "1.0.0-beta.1", "abc")]
    [InlineData("0.2.0", "0.2.0", null)]
    [InlineData("0.2.0+", "0.2.0", null)]
    [InlineData(null, "0.0.0", null)]
    public void ParsesInformationalVersion(string? text, string version, string? commit) =>
        Assert.Equal((version, commit), AppVersion.Parse(text));
}

using Snapshot.Cli.Commands;
using Xunit;

namespace Snapshot.Cli.Tests;

public sealed class CommandLineTests
{
    [Fact]
    public void Flags_do_not_consume_positional_paths()
    {
        var input = new CommandLine(["input.zip", "--no-minify", "output.zip"]);
        Assert.Equal(new[] { "input.zip", "output.zip" }, input.Positionals);
        Assert.True(input.Has("no-minify"));
        var build = new CommandLine(["--netlify", "wwwroot"]);
        Assert.Equal("wwwroot", Assert.Single(build.Positionals));
    }

    [Fact]
    public void Options_support_equals_repetition_and_end_of_options()
    {
        var input = new CommandLine(["--route=/one", "--route", "/two", "--", "--literal-directory"]);
        Assert.Equal(new[] { "/one", "/two" }, input.GetMany("route"));
        Assert.Equal("--literal-directory", Assert.Single(input.Positionals));
    }

    [Theory]
    [InlineData("--unknown")]
    [InlineData("--output")]
    [InlineData("--output=")]
    [InlineData("--netlify=false")]
    [InlineData("--concurrency=oops")]
    [InlineData("--concurrency=0")]
    [InlineData("--maximum-aliases-per-route=-1")]
    [InlineData("--route-timeout=NaN")]
    [InlineData("--route-timeout=Infinity")]
    [InlineData("--route-timeout=0")]
    [InlineData("--route-timeout=1e300")]
    public async Task Invalid_options_are_usage_errors(string option)
    {
        Assert.Throws<ArgumentException>(() => new CommandLine([option]));
        Assert.Equal(2, await SnapshotCli.RunAsync(["build", option]));
    }

    [Fact]
    public void Zero_alias_limit_and_fractional_timeouts_are_supported()
    {
        var input = new CommandLine(["--maximum-aliases-per-route=0", "--route-timeout=0.25"]);
        Assert.Equal(0, input.GetInt("maximum-aliases-per-route"));
        Assert.Equal(0.25, input.GetDouble("route-timeout"));
    }
}

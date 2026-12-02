using Snapshot.Protocol.Routes;
using Xunit;

namespace Snapshot.Protocol.Tests;

public sealed class RouteContractTests
{
    [Theory]
    [InlineData("/special%20offer", "/special offer", "/special%20offer")]
    [InlineData("/special offer", "/special offer", "/special%20offer")]
    [InlineData("/%E6%97%A5%E6%9C%AC%E8%AA%9E", "/日本語", "/%E6%97%A5%E6%9C%AC%E8%AA%9E")]
    [InlineData("/a%23b%3Fc%25d", "/a#b?c%d", "/a%23b%3Fc%25d")]
    [InlineData("/literal%252F", "/literal%2F", "/literal%252F")]
    [InlineData("/p%20", "/p ", "/p%20")]
    [InlineData("/hello/#section", "/hello", "/hello")]
    public void Relative_and_absolute_routes_share_one_decode_contract(string input, string logical, string url)
    {
        foreach (var value in new[] { input, "https://example.test" + input })
        {
            var route = SnapshotRoute.Parse(value);
            Assert.Equal(logical, route.Path);
            Assert.Equal(url, route.UrlPath);
            Assert.Equal(logical, SnapshotRoute.Parse(route.UrlPath).Path);
            Assert.Equal(logical, SnapshotRoute.FromPath(route.Path).Path);
            Assert.Equal(logical.Trim('/') + "/index.html", route.OutputPath.Value);
        }
    }

    [Theory]
    [InlineData("/bad?x=1")]
    [InlineData("/bad%2fpath")]
    [InlineData("/bad%5cpath")]
    [InlineData("/../secret")]
    [InlineData("/a/%2e%2e/secret")]
    [InlineData("/bad%00")]
    [InlineData("/bad%0aheader")]
    [InlineData("/bad%")]
    [InlineData("/bad%GG")]
    [InlineData("/bad%FF")]
    [InlineData("/bad%C0%AF")]
    [InlineData("/bad\\path")]
    public void Ambiguous_or_invalid_URL_inputs_are_rejected_in_both_forms(string input)
    {
        Assert.Throws<SnapshotRouteException>(() => SnapshotRoute.Parse(input));
        Assert.Throws<SnapshotRouteException>(() => SnapshotRoute.Parse("https://example.test" + input));
    }

    [Theory]
    [InlineData("file:///tmp/example")]
    [InlineData("ftp://example.test/path")]
    public void Non_web_absolute_schemes_are_rejected(string value) =>
        Assert.Throws<SnapshotRouteException>(() => SnapshotRoute.Parse(value));

    [Fact]
    public void Root_and_duplicate_slashes_are_normalized()
    {
        Assert.Equal("/", SnapshotRoute.Parse("https://example.test").Path);
        Assert.Equal("/a/b", SnapshotRoute.Parse("//a///b/").Path);
        Assert.Equal("index/index.html", SnapshotRoute.Parse("/").OutputPath.Value);
    }
}

using System.Net;
using MediaHub.Http;
using Microsoft.AspNetCore.Http;

namespace MediaHub.Tests;

public class ClientOriginTests
{
    [Theory]
    [InlineData("127.0.0.1", null, "local")]
    [InlineData("127.0.0.1", "", "internet")]
    [InlineData("127.0.0.1", "192.168.0.5", "internet")]
    [InlineData("127.0.0.1", "100.101.102.103", "tailscale")]
    [InlineData("::1", "8.8.8.8", "internet")]
    [InlineData("192.168.0.5", null, "local")]
    [InlineData("100.64.0.1", null, "tailscale")]
    [InlineData("8.8.8.8", null, "internet")]
    [InlineData("203.0.113.7", null, "internet")]
    public void Classifies(string peer, string? forwarded, string expected) => Assert.Equal(expected, ClientOrigin.Classify(IPAddress.Parse(peer), forwarded));

    [Theory]
    [InlineData("127.0.0.1", "1.2.3.4, 8.8.8.8", "8.8.8.8")]
    [InlineData("127.0.0.1", "2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData("127.0.0.1", "illisible", "127.0.0.1")]
    [InlineData("192.168.0.5", "8.8.8.8", "192.168.0.5")]
    [InlineData("::ffff:192.168.0.5", null, "192.168.0.5")]
    public void ThrottleTrustsTheHeaderOnlyFromLoopback(string peer, string? forwarded, string expected)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);

        if (forwarded is not null)
            context.Request.Headers["X-Forwarded-For"] = forwarded;

        Assert.Equal(expected, ClientOrigin.ThrottleKey(context));
    }
}

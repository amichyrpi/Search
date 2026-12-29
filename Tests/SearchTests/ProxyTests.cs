using System.Text.Json;
using System.Text.Json.Serialization;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ProxyTests
{
    [Theory]
    [InlineData("https://pac.invalid/rules.pac")]
    [InlineData("http://127.0.0.1/proxy.pac")]
    [InlineData("file:///W:/proxy.pac")]
    [InlineData("data:,")]
    [InlineData("data:,%20%0D%0A")]
    [InlineData("data:,hello%00world")]
    [InlineData("data:,hello%FF")]
    [InlineData("data:,%1")]
    [InlineData("data:,%XY")]
    [InlineData("data:,code#fragment")]
    [InlineData("data:;base64,%%%")]
    [InlineData("data:;base64,/w==")]
    public void ExplicitPacOverridesRequireLocalUtf8(string address) =>
        Assert.False(ProxyPacSource.IsLocalScript(address));

    [Fact]
    public void ExplicitPacBoundsEncodedAndDecodedBytes()
    {
        const int limit = ProxyPacSource.MaximumBytes;
        const string prefix = "data:application/x-ns-proxy-autoconfig;base64,";
        var source = new string('a', limit);
        Assert.True(ProxyPacSource.IsLocalScript("DATA:," + source));
        Assert.False(ProxyPacSource.IsLocalScript("data:," + source + "b"));
        Assert.False(ProxyPacSource.IsLocalScript("data:," + new string('é', limit / 2 + 1)));
        Assert.True(ProxyPacSource.IsLocalScript("data:," + source[..^2] + "%C3%A9"));
        Assert.True(ProxyPacSource.IsLocalScript(prefix + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(source))));
        Assert.False(ProxyPacSource.IsLocalScript(prefix + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(source + "b"))));
        Assert.False(ProxyPacSource.IsLocalScript("data:," + string.Concat(Enumerable.Repeat("%41", 700_000))));
    }

    [Theory]
    [InlineData("localhost:8080")]
    [InlineData("[::1]:1080")]
    [InlineData("::1:bad:")]
    [InlineData("[localhost]")]
    [InlineData("[fe80::1%12]")]
    [InlineData("https://localhost")]
    [InlineData("localhost/path")]
    [InlineData("localhost\\path")]
    [InlineData("user@localhost")]
    [InlineData("localhost#part")]
    [InlineData("localhost?query")]
    [InlineData("localhost,dirECT://")]
    [InlineData("localhost;other")]
    [InlineData("localhost\" --no-proxy-server")]
    [InlineData("local host")]
    [InlineData("127.1")]
    [InlineData("0x7f000001")]
    [InlineData("")]
    public void RefusesInvalidOrAmbiguousHosts(string host)
    {
        var value = new ProxySettingsValue(ProxyMode.Http, host, "7890");
        Assert.NotNull(value.Validation);
        Assert.Null(value.Endpoint);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("+80")]
    [InlineData(" 80")]
    [InlineData("80\0")]
    public void RefusesInvalidPorts(string port)
    {
        var value = new ProxySettingsValue(ProxyMode.Socks5, "127.0.0.1", port);
        Assert.True(value.IsEnabled);
        Assert.NotNull(value.Validation);
        Assert.Null(value.Endpoint);
    }

    [Theory]
    [InlineData(ProxyMode.Http, " localhost ", "1", "http", "localhost", 1)]
    [InlineData(ProxyMode.Http, "127.0.0.1", "80", "http", "127.0.0.1", 80)]
    [InlineData(ProxyMode.Http, "Proxy.Example.", "65535", "http", "proxy.example.", 65535)]
    [InlineData(ProxyMode.Http, "bücher.example", "443", "http", "xn--bcher-kva.example", 443)]
    [InlineData(ProxyMode.Socks5, "::1", "1080", "socks5", "[::1]", 1080)]
    [InlineData(ProxyMode.Socks5, "[::1]", "1080", "socks5", "[::1]", 1080)]
    [InlineData(ProxyMode.Socks5, "[fe80::1]", "1080", "socks5", "[fe80::1]", 1080)]
    public void ProducesOneCanonicalEndpoint(ProxyMode mode, string host, string port, string scheme,
        string expectedHost, int expectedPort)
    {
        var value = new ProxySettingsValue(mode, host, port);
        Assert.Null(value.Validation);
        var endpoint = Assert.IsType<Uri>(value.Endpoint);
        Assert.Equal(scheme, endpoint.Scheme);
        Assert.Equal(expectedHost, endpoint.Host);
        Assert.Equal(expectedPort, endpoint.Port);
        Assert.Empty(endpoint.UserInfo);
    }

    [Fact]
    public void OffIgnoresDraftFieldsAndUnknownModesAreInvalid()
    {
        var off = new ProxySettingsValue(ProxyMode.Off, "user@localhost", "invalid");
        Assert.False(off.IsEnabled);
        Assert.Null(off.Validation);
        Assert.Null(off.Endpoint);

        var unknown = new ProxySettingsValue((ProxyMode)99, "localhost", "1080");
        Assert.True(unknown.IsEnabled);
        Assert.NotNull(unknown.Validation);
        Assert.Null(unknown.Endpoint);
    }

    [Fact]
    public void PreferenceDefaultsOffAndRoundTripsInMemory()
    {
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        Assert.False(JsonSerializer.Deserialize<Preferences>("{}", options)!.Proxy.IsEnabled);

        var proxy = new ProxySettingsValue(ProxyMode.Socks5, "127.0.0.1", "1080");
        var json = JsonSerializer.Serialize(new Preferences { Proxy = proxy }, options);
        using var document = JsonDocument.Parse(json);
        var setting = document.RootElement.GetProperty("network.proxy");
        Assert.Equal(new[] { "Host", "Mode", "Port" }, setting.EnumerateObject().Select(field => field.Name).Order().ToArray());
        Assert.Equal(proxy, JsonSerializer.Deserialize<Preferences>(json, options)!.Proxy);

        var privateProxy = new ProxySettingsValue(ProxyMode.Http, "127.0.0.1", "3128");
        json = JsonSerializer.Serialize(new Preferences { Proxy = proxy, PrivateProxy = privateProxy }, options);
        using var privateDocument = JsonDocument.Parse(json);
        Assert.Equal("127.0.0.1", privateDocument.RootElement.GetProperty("network.privateProxy").GetProperty("Host").GetString());
        var restored = JsonSerializer.Deserialize<Preferences>(json, options)!;
        Assert.Equal(proxy, restored.Proxy);
        Assert.Equal(privateProxy, restored.PrivateProxy);
    }
}

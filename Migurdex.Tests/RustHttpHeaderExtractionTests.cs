using Migurdex.Core.Interop;
using System.Text;
using Xunit;

namespace Migurdex.Tests;

public sealed class RustHttpHeaderExtractionTests
{
    [Fact]
    public void ExtractHeaders_PreservesMultiTokenUserAgentAndCommaSeparatedHeadersAsSingleValues()
    {
        const string firefoxUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:151.0) Gecko/20100101 Firefox/151.0";
        using var    request   = new HttpRequestMessage(HttpMethod.Get, "https://example.com/");
        request.Headers.Add("User-Agent", firefoxUa);
        request.Headers.Add("Accept-Language", "en-US,en;q=0.9");
        request.Headers.TryAddWithoutValidation("Cookie", "a=1; b=2");
        request.Headers.TryAddWithoutValidation("Cookie", "c=3");

        var extracted = new List<(byte[] Key, byte[] Val)>();
        RustHttpMessageHandler.ExtractHeaders(request.Headers, extracted);

        var pairs = extracted
                    .Select(h => (Key: Encoding.UTF8.GetString(h.Key), Val: Encoding.UTF8.GetString(h.Val)))
                    .ToList();

        var uaEntries = pairs.Where(p => p.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Single(uaEntries);
        Assert.Equal(firefoxUa, uaEntries[0].Val);

        var langEntries = pairs.Where(p => p.Key.Equals("Accept-Language", StringComparison.OrdinalIgnoreCase))
                               .ToList();
        Assert.Single(langEntries);
        Assert.Equal("en-US, en; q=0.9", langEntries[0].Val);

        var cookieEntries = pairs.Where(p => p.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Single(cookieEntries);
        Assert.Equal("a=1; b=2; c=3", cookieEntries[0].Val);
    }
}

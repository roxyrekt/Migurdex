using Migurdex.Core.Extractors;
using Xunit;

namespace Migurdex.Tests;

public sealed class PicHiveExtractorTests
{
    [Fact]
    public void TrySolveNpGateFromHtml_SolvesRotatedPipeBase10Word3ShiftGate()
    {
        const string html = """
            <script>
            window.NP_GATE=function(_ed,_oyq){var _qimv=String.fromCharCode(54,74,71,101,78,121,97,51,72,105);for(var _lc=0;_lc<1e8;_lc++){var _wkz=_lc.toString(10);if((_oyq(_wkz+'|'+_qimv+'|'+_ed)[3]>>>20)===0)return _wkz;}return "";};
            window.NP_CONFIG={"id":"test","gate":{"n":"Hm6ns15OFPKl","b":12}};
            </script>
            """;

        var ok = PicHiveExtractor.TrySolveNpGateFromHtml(html,
                                                         "Hm6ns15OFPKl",
                                                         out var token,
                                                         TestContext.Current.CancellationToken);

        Assert.True(ok);
        Assert.Equal("9", token);

        var words = PicHiveExtractor.ComputeNpSha256Words($"{token}|6JGeNya3Hi|Hm6ns15OFPKl");
        Assert.Equal(0u, (uint) words[3] >> 20);
    }

    [Fact]
    public void TrySolveNpGateFromHtml_MatchesLegacyBase36Word7MaskGate()
    {
        const string seed = "seed_legacy_42";
        const string html = """
            <script>
            window.NP_GATE=function(s,h){var k=String.fromCharCode(109,50,67,97,90,72,86,113,66,55);for(var i=0;i<1e8;i++){var t=i.toString(36);if((h(s+':'+k+':'+t)[7]&4095)===0)return t;}return "";};
            </script>
            """;

        var ok = PicHiveExtractor.TrySolveNpGateFromHtml(html,
                                                         seed,
                                                         out var dynamicToken,
                                                         TestContext.Current.CancellationToken);
        var legacy = PicHiveExtractor.SolveNpGatePow(seed, 12, "m2CaZHVqB7");

        Assert.True(ok);
        Assert.Equal(legacy, dynamicToken);
    }

    [Fact]
    public void TrySolveNpGateFromHtml_SupportsArrowAndIifeScriptFallbackWithAtob()
    {
        const string seed = "arrow_seed_7";
        // Base64("salt123") == "c2FsdDEyMw=="
        const string html = """
            <script>
            var _helper = atob("c2FsdDEyMw==");
            window.NP_GATE = (function() {
                return (n, fn) => {
                    for (var i = 0; i < 1e7; i++) {
                        var tok = i.toString(16);
                        if ((fn(n + "#" + _helper + "#" + tok)[0] >>> 24) === 0) return tok;
                    }
                    return "";
                };
            })();
            </script>
            """;

        var ok = PicHiveExtractor.TrySolveNpGateFromHtml(html,
                                                         seed,
                                                         out var token,
                                                         TestContext.Current.CancellationToken);

        Assert.True(ok);
        Assert.NotEmpty(token);
        var words = PicHiveExtractor.ComputeNpSha256Words($"{seed}#salt123#{token}");
        Assert.Equal(0u, (uint) words[0] >> 24);
    }

    [Fact]
    public void BuildSubtitles_AttachesStreamHeadersAndPowParam()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"]    = "https://four.pichive.online/",
            ["Origin"]     = "https://four.pichive.online",
            ["User-Agent"] = "TestAgent/1.0"
        };

        var subs = PicHiveExtractor.BuildSubtitles(
            [
                new PicHiveExtractor.NpSubtitleDto
                {
                    Label = "Türkçe",
                    Lang  = "tr",
                    Url   = "https://four.pichive.online/nsub.php?v=abc"
                }
            ],
            "1124",
            "https://four.pichive.online/",
            headers);

        Assert.NotNull(subs);
        var sub = Assert.Single(subs);
        Assert.Equal("https://four.pichive.online/nsub.php?v=abc&p=1124", sub.Url);
        Assert.NotNull(sub.Headers);
        Assert.Equal("https://four.pichive.online/", sub.Headers["Referer"]);
        Assert.Equal("https://four.pichive.online", sub.Headers["Origin"]);
        Assert.Equal("TestAgent/1.0", sub.Headers["User-Agent"]);
    }
}

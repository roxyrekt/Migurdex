using Migurdex.Cli.Services;
using Migurdex.Shared.Enums;
using Migurdex.Shared.Models;
using Xunit;

namespace Migurdex.Tests;

public sealed class MpvPlayerServiceTests
{
    [Fact]
    public void BuildPlayerArguments_AddsHlsDemuxerFlags_ForM3u8TxtStream()
    {
        var entry = new WatchHistoryEntry
        {
            AnimeTitle          = "Fools Night",
            EpisodeTitle        = "1. Bölüm",
            Season              = 1,
            EpisodeNumber       = 1,
            LastPositionSeconds = 42
        };

        var args = MpvPlayerService.BuildPlayerArguments(
            "https://anizmplayer.com/cdn/hls/e0707c5bd868c29b4c0cabf1a77ee4ec/master.txt",
            entry,
            "/tmp/migurdex-test.sock",
            false,
            false,
            new Dictionary<string, string>
            {
                ["Referer"]    = "https://anizmplayer.com/",
                ["User-Agent"] = "TestAgent/1.0"
            },
            ["/tmp/sub.vtt"],
            VideoType.M3U8,
            out var mediaTitle);

        Assert.Equal("Fools Night S1E1 - 1. Bölüm", mediaTitle);
        Assert.Contains("--demuxer=lavf", args);
        Assert.Contains("--demuxer-lavf-format=hls", args);
        Assert.Contains("--demuxer-lavf-o-append=extension_picky=0", args);
        Assert.Contains("--demuxer-lavf-o-append=allowed_extensions=ALL", args);
        Assert.Contains("--demuxer-lavf-o-append=allowed_segment_extensions=ALL", args);
        Assert.Contains("--input-ipc-server=/tmp/migurdex-test.sock", args);
        Assert.Contains("--user-agent=TestAgent/1.0", args);
        Assert.Contains("--http-header-fields=Referer: https://anizmplayer.com/", args);
        Assert.Contains("--sub-file=/tmp/sub.vtt", args);
        Assert.Contains("--start=42", args);
        Assert.Contains("--title=Fools Night S1E1 - 1. Bölüm", args);
        Assert.Contains("--force-media-title=Fools Night S1E1 - 1. Bölüm", args);
        Assert.Contains("--terminal=no", args);
        Assert.Contains("--really-quiet", args);
    }

    [Fact]
    public void BuildPlayerArguments_AddsHlsDemuxerFlags_WhenUnknownTypeHasM3u8Extension()
    {
        var entry = new WatchHistoryEntry
        {
            AnimeTitle = "Test Anime"
        };

        var args = MpvPlayerService.BuildPlayerArguments(
            "https://cdn.example.com/stream/master.m3u8?md5=abc&expires=123",
            entry,
            "migurdex-mpv-pipe",
            true,
            true,
            null,
            null,
            VideoType.Unknown,
            out _);

        Assert.Contains("--demuxer=lavf", args);
        Assert.Contains("--demuxer-lavf-format=hls", args);
        Assert.Contains(@"--input-ipc-server=\\.\pipe\migurdex-mpv-pipe", args);
        Assert.DoesNotContain("--terminal=no", args);
        Assert.DoesNotContain("--really-quiet", args);
    }

    [Theory]
    [InlineData("https://cdn.example.com/video.mp4", VideoType.Mp4)]
    [InlineData("https://cdn.example.com/video.mp4", VideoType.Unknown)]
    [InlineData("https://cdn.example.com/notes.txt", VideoType.Unknown)]
    public void BuildPlayerArguments_DoesNotAddHlsFlags_ForNonHlsStreams(string url, VideoType sourceType)
    {
        var entry = new WatchHistoryEntry
        {
            AnimeTitle = "Test Anime"
        };

        var args = MpvPlayerService.BuildPlayerArguments(
            url,
            entry,
            "/tmp/migurdex-test.sock",
            false,
            false,
            null,
            null,
            sourceType,
            out _);

        Assert.DoesNotContain("--demuxer=lavf", args);
        Assert.DoesNotContain("--demuxer-lavf-format=hls", args);
        Assert.DoesNotContain(args, a => a.StartsWith("--demuxer-lavf-o", StringComparison.Ordinal));
    }
}

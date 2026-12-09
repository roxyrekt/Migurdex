using Migurdex.Cli.Services.Downloads;
using System.Text;
using Xunit;

namespace Migurdex.Tests;

public sealed class DownloadPathBuilderTests
{
    private const int WindowsPathLimit = 240;

    [Fact]
    public void Build_KeepsTraversalAndReservedNamesInsideRoot()
    {
        var root = NewTempDir();
        try
        {
            var builder = new DownloadPathBuilder();
            var path = builder.Build(root,
                                     "../CON /...",
                                     "..\\NUL. ",
                                     2,
                                     3,
                                     ".mp4");

            Assert.Equal(Path.GetFullPath(root), path.RootDirectory);
            Assert.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar,
                              path.MediaPath,
                              StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(".", Path.GetFileName(path.AnimeDirectory));
            Assert.NotEqual("..", Path.GetFileName(path.AnimeDirectory));
            Assert.DoesNotContain("/", Path.GetFileName(path.AnimeDirectory), StringComparison.Ordinal);
            Assert.DoesNotContain("\\", Path.GetFileName(path.AnimeDirectory), StringComparison.Ordinal);
            Assert.NotEqual("CON", Path.GetFileName(path.AnimeDirectory).Split('.')[0]);
            Assert.EndsWith(".mp4", path.MediaPath, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("S02E03", path.FileStem, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Build_TruncatesLongUtf8ComponentsWithoutExceedingLimit()
    {
        var root = NewTempDir();
        try
        {
            var builder = new DownloadPathBuilder(WindowsPathLimit);
            var longTitle = string.Concat(Enumerable.Repeat("\U0001F600", 300));
            var path = builder.Build(root, longTitle, longTitle, 1, 1, ".mkv");

            Assert.True(Encoding.UTF8.GetByteCount(Path.GetFileName(path.AnimeDirectory))
                        <= DownloadPathBuilder.MaxComponentUtf8Bytes);
            Assert.True(Encoding.UTF8.GetByteCount(Path.GetFileNameWithoutExtension(path.MediaPath))
                        <= DownloadPathBuilder.MaxComponentUtf8Bytes);
            Assert.DoesNotContain("\uFFFD", path.MediaPath, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Build_FitsFullPathBudgetUnderWindowsLimit()
    {
        var root = NewTempDir();
        try
        {
            var builder = new DownloadPathBuilder(WindowsPathLimit);
            var longTitle = string.Concat(Enumerable.Repeat("\U0001F600", 300));
            var path = builder.Build(root, longTitle, longTitle, 1, 1, ".mkv");

            var budget = WindowsPathLimit - DownloadPathBuilder.TemporarySuffixUtf8Bytes;
            Assert.True(Encoding.UTF8.GetByteCount(Path.GetFullPath(path.MediaPath)) <= budget);
            Assert.True(Encoding.UTF8.GetByteCount(Path.GetFullPath(path.AnimeDirectory)) <= budget);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Build_ProducesFittingPathForNarrowBudget()
    {
        var root = NewTempDir();
        try
        {
            var narrowLimit = Encoding.UTF8.GetByteCount(Path.GetFullPath(root))
                              + DownloadPathBuilder.TemporarySuffixUtf8Bytes
                              + 64;
            var builder = new DownloadPathBuilder(narrowLimit);
            var path = builder.Build(root, new string('a', 400), new string('b', 400), 1, 1, ".mp4");

            var budget = narrowLimit - DownloadPathBuilder.TemporarySuffixUtf8Bytes;
            Assert.True(Encoding.UTF8.GetByteCount(Path.GetFullPath(path.MediaPath)) <= budget);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Build_RejectsRootThatCannotFitTemporarySuffixes()
    {
        var root = NewTempDir();
        try
        {
            var tooLongRoot = Path.Combine(root, new string('r', DownloadPathBuilder.MaxFullPathUtf8Bytes));
            Assert.Throws<ArgumentException>(() => new DownloadPathBuilder().Build(tooLongRoot,
                                                                                           "Anime",
                                                                                           "Episode",
                                                                                           1,
                                                                                           1,
                                                                                           ".mp4"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Build_DoesNotUseSourceUrlAsFileName()
    {
        var root = NewTempDir();
        try
        {
            var path = new DownloadPathBuilder().Build(root,
                                                        "Anime",
                                                        "Episode",
                                                        1,
                                                        1,
                                                        ".mp4");

            Assert.DoesNotContain("http", path.FileStem, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret-token", path.FileStem, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void BuildFileStem_Omits_Separator_When_EpisodeTitle_Is_Null()
    {
        var builder = new DownloadPathBuilder();
        Assert.Equal("S01E01", builder.BuildFileStem(1, 1, null));
        Assert.Equal("S01E01 - Yolculuğun Sonu", builder.BuildFileStem(1, 1, "Yolculuğun Sonu"));
    }

    private static string NewTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "migurdex-path-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}

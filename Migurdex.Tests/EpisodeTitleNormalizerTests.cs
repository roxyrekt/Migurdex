using Migurdex.Shared.Enums;
using Migurdex.Shared.Models;
using Xunit;

namespace Migurdex.Tests;

public sealed class EpisodeTitleNormalizerTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1")]
    [InlineData("2.")]
    [InlineData("10")]
    [InlineData("01")]
    [InlineData("Bölüm 1")]
    [InlineData("1. Bölüm")]
    [InlineData("1.Bölüm")]
    [InlineData("571 .Bölüm")]
    [InlineData("28. Bölüm Final")]
    [InlineData("12. Bölüm OVA")]
    [InlineData("S1E01 - Bölüm 1")]
    [InlineData("S2E10 - Bölüm 10")]
    [InlineData("S01E05")]
    [InlineData("Episode 4")]
    [InlineData("Ep. 12")]
    [InlineData("Sousou no Frieren 1. Bölüm")]
    [InlineData("Sousou no Frieren 28. Bölüm Final")]
    [InlineData("Sousou no Frieren 2.Sezon 1.Bölüm izle")]
    [InlineData("Sousou no Frieren 2.Sezon 10.Bölüm Final")]
    [InlineData("Frieren 1. Bölüm")]
    [InlineData("Sousou no Frieren")]
    [InlineData("Bölüm")]
    [InlineData("Film")]
    public void Normalize_Returns_Null_For_Generic_Or_Empty_Titles(string? rawTitle)
    {
        var result = EpisodeTitleNormalizer.Normalize(
            rawTitle,
            episodeNumber: 1,
            animeTitles: ["Sousou no Frieren", "Sousou no Frieren 2.Sezon", "Frieren: Beyond Journey's End"]);

        Assert.Null(result);
    }

    [Theory]
    [InlineData("1. Bölüm - The Journey's End", "The Journey's End")]
    [InlineData("2. Bölüm - It Didn't Have to Be Magic…", "It Didn't Have to Be Magic…")]
    [InlineData("S1E01 - Yolculuğun Sonu", "Yolculuğun Sonu")]
    [InlineData("Bölüm 3: Büyüyü Öldürmek", "Büyüyü Öldürmek")]
    [InlineData("Episode 4: The Land Where Souls Rest", "The Land Where Souls Rest")]
    [InlineData("2. Sezon 1. Bölüm - Yeni Başlangıç", "Yeni Başlangıç")]
    [InlineData("Yolculuğun Sonu", "Yolculuğun Sonu")]
    [InlineData("  Yolculuğun   sonu  ", "Yolculuğun sonu")]
    [InlineData("OO Magic 1. Bölüm: Düşündüğünü Söylemenin Büyüsü", "OO Magic 1. Bölüm: Düşündüğünü Söylemenin Büyüsü")]
    [InlineData("Frieren the Slayer", "Frieren the Slayer")]
    [InlineData("1984", "1984")]
    [InlineData("Part 2: The Awakening", "Part 2: The Awakening")]
    [InlineData("The Final Battle", "The Final Battle")]
    public void Normalize_Strips_Number_Prefixes_And_Preserves_Real_Titles(string rawTitle, string expected)
    {
        var result = EpisodeTitleNormalizer.Normalize(
            rawTitle,
            episodeNumber: 1,
            animeTitles: ["Sousou no Frieren", "Frieren: Beyond Journey's End"]);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void Normalize_Returns_Null_When_Bare_Number_Matches_Large_Episode_Number()
    {
        Assert.Null(EpisodeTitleNormalizer.Normalize("1071", episodeNumber: 1071, animeTitles: ["One Piece"]));
        Assert.Null(EpisodeTitleNormalizer.Normalize("1071", episodeNumber: 71, animeTitles: ["One Piece"]));
        Assert.Null(EpisodeTitleNormalizer.Normalize("2500", episodeNumber: 2500, animeTitles: ["Long Running Anime"]));
    }

    [Fact]
    public void AnimeDetails_Normalize_Cleans_All_Provider_Patterns_And_Keeps_Movie_Title()
    {
        var tvDetails = new AnimeDetails
        {
            Title  = "Sousou no Frieren",
            Format = ContentFormat.Tv,
            Episodes =
            [
                new Episode { Id = "1", Number = 1, Season = 1, Title = "Yolculuğun Sonu" },
                new Episode { Id = "2", Number = 2, Season = 1, Title = "1. Bölüm - The Journey's End" },
                new Episode { Id = "3", Number = 3, Season = 1, Title = "S1E03 - Bölüm 3" },
                new Episode { Id = "4", Number = 4, Season = 1, Title = "Sousou no Frieren 4. Bölüm" },
                new Episode { Id = "5", Number = 5, Season = 1, Title = "5" }
            ]
        };

        tvDetails.Normalize();

        Assert.Equal("Yolculuğun Sonu", tvDetails.Episodes[0].Title);
        Assert.Equal("The Journey's End", tvDetails.Episodes[1].Title);
        Assert.Null(tvDetails.Episodes[2].Title);
        Assert.Null(tvDetails.Episodes[3].Title);
        Assert.Null(tvDetails.Episodes[4].Title);

        var movieDetails = new AnimeDetails
        {
            Title  = "One Piece Film: Red",
            Format = ContentFormat.Movie,
            Episodes =
            [
                new Episode { Id = "m1", Number = 1, Season = 1, Title = "One Piece Film: Red 1. Bölüm" }
            ]
        };

        movieDetails.Normalize();
        Assert.Equal("Film", movieDetails.Episodes[0].Title);
    }
}

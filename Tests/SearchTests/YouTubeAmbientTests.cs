using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class YouTubeAmbientTests
{
    [Theory]
    [InlineData("tz=UTC&f6=400&f7=140&f4=8&f5=10", "tz=UTC&f6=400&f7=10140&f4=8&f5=10")]
    [InlineData("f7=8140", "f7=10140")]
    [InlineData("f7=150", "f7=18150")]
    [InlineData("f7=F0000150", "f7=f0018150")]
    public void SeedsTheExplicitWatchChoiceOnce(string value, string expected)
    {
        Assert.Equal(expected, YouTubeAmbient.WithShortsChoice(value));
        Assert.Null(YouTubeAmbient.WithShortsChoice(expected));
    }

    [Theory]
    [InlineData("f7=10140")]
    [InlineData("f7=18140")]
    [InlineData("f7=10150")]
    [InlineData("f7=100")]
    [InlineData("f7=110")]
    [InlineData("tz=UTC&f6=400")]
    [InlineData("f7=140junk")]
    [InlineData("f7=+140")]
    [InlineData("f7=140\0")]
    [InlineData("f7=100000140")]
    [InlineData("f7=")]
    [InlineData("")]
    public void KeepsShortsChoicesAndLeavesUnsetOrMalformedFlagsAlone(string value) =>
        Assert.Null(YouTubeAmbient.WithShortsChoice(value));

    [Theory]
    [InlineData("https://youtube.com/", true)]
    [InlineData("https://www.youtube.com/watch", true)]
    [InlineData("https://m.youtube.com/shorts", true)]
    [InlineData("https://music.youtube.com/", true)]
    [InlineData("https://www.youtube-nocookie.com/", false)]
    [InlineData("https://youtube-nocookie.com/", false)]
    [InlineData("https://accounts.youtube.com/", false)]
    [InlineData("https://www.youtube.com.example.test/", false)]
    [InlineData("https://www.youtube.com:444/", false)]
    [InlineData("http://www.youtube.com/", false)]
    public void OnlyTheVideoHostsHaveAmbientPreferences(string url, bool applies) =>
        Assert.Equal(applies, YouTubeAmbient.Applies(new Uri(url)));

    [Theory]
    [InlineData(".youtube.com", "/", true)]
    [InlineData("www.youtube.com", "/watch", true)]
    [InlineData(".www.youtube.com", "/watch/", true)]
    [InlineData("m.youtube.com", "/", false)]
    [InlineData("youtube.com", "/", false)]
    [InlineData(".example.com", "/", false)]
    [InlineData(".youtube.com", "/wat", false)]
    [InlineData(".youtube.com", "/shorts", false)]
    public void OnlyVisiblePreferencesAreCandidates(string domain, string path, bool visible) =>
        Assert.Equal(visible, YouTubeAmbient.VisibleTo(new Uri("https://www.youtube.com/watch/video"), domain, path));
}

using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ShieldMediaTests
{
    [Fact]
    public void OrdinaryResourceChecksDoNotAllocatePerTracker()
    {
        var page = new Uri("https://example.org/");
        var image = new Uri("https://cdn.example.org/image.png?v=1");
        Assert.False(Shield.Blocks(image, page)); // Warm up the rule list and Uri caches.

        const int checks = 1000;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < checks; i++) Shield.Blocks(image, page);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 128 * checks, $"Allocated {allocated} bytes for {checks} resource checks.");
    }

    [Theory]
    [InlineData("youmath.it", true)]
    [InlineData("WWW.YouMath.it.", true)]
    [InlineData("chimica-online.it", true)]
    [InlineData("www.chimica-online.it", true)]
    [InlineData("notyoumath.it", false)]
    [InlineData("youmath.it.example.com", false)]
    [InlineData("notchimica-online.it", false)]
    [InlineData("example.com", false)]
    [InlineData(null, false)]
    public void AdWallHelpOnlyAppliesToListedHostsAndTheirSubdomains(string? host, bool expected) =>
        Assert.Equal(expected, Shield.MayShowAdWall(host));

    [Theory]
    [InlineData("https://htlb.casalemedia.com/openrtb/pbjs")]
    [InlineData("https://fastlane.rubiconproject.com/a/api/fastlane.json")]
    [InlineData("https://eus.rubiconproject.com/usync.html")]
    public void YouMathAdProbesStayBlockedByTheTrackerList(string request) =>
        Assert.True(Shield.Blocks(new Uri(request), new Uri("https://www.youmath.it/")));

    [Theory]
    [InlineData("ads.doubleclick.net.", "publisher.example", true)]
    [InlineData("ads.doubleclick.net", "www.doubleclick.net.", false)]
    [InlineData("ads.doubleclick.net", "notdoubleclick.net", true)]
    [InlineData("notdoubleclick.net", "publisher.example", false)]
    [InlineData("doubleclick.net.example", "publisher.example", false)]
    [InlineData("a.co", "publisher.example", false)]
    public void TrackerSuffixesRequireWholeLabelsOnBothHosts(string request, string page, bool blocked) =>
        Assert.Equal(blocked, Shield.Blocks(new Uri("https://" + request), new Uri("https://" + page)));

    [Theory]
    [InlineData("https://www.youtube.com/api/stats/ads?v=test", "https://www.youtube.com/watch", true)]
    [InlineData("https://m.youtube.com:8443/pagead/report", "https://video.example/", true)]
    [InlineData("https://www.youtube.com/ptracking", "https://www.youtube.com/watch", true)]
    [InlineData("https://www.youtube.com/get_midroll_info", "https://www.youtube.com/watch", true)]
    [InlineData("https://www.youtube.com/youtubei/v1/player/ad_break", "https://www.youtube.com/watch", true)]
    [InlineData("https://www.youtube.com/pcs/activeview", "https://www.youtube.com/watch", true)]
    [InlineData("https://www.youtube.com/api/stats/qoe?video=abc&adformat=1", "https://www.youtube.com/watch", true)]
    [InlineData("https://www.youtube.com/api/stats/qoe?video=abc", "https://www.youtube.com/watch", false)]
    [InlineData("https://www.youtube.com/youtubei/v1/player", "https://www.youtube.com/watch", false)]
    [InlineData("https://www.youtube.com/youtubei/v1/next?key=1", "https://www.youtube.com/watch", false)]
    [InlineData("https://www.youtube.com/api/stats/watchtime?x", "https://www.youtube.com/watch", false)]
    [InlineData("https://www.youtube.com/api/stats/playback?x", "https://www.youtube.com/watch", false)]
    [InlineData("https://www.youtube.com/watch?v=pagead", "https://www.youtube.com/", false)]
    [InlineData("https://rr1---sn-abc.googlevideo.com/videoplayback?expire=1&itag=18", "https://www.youtube.com/watch", false)]
    [InlineData("https://youtube.com.example/api/stats/ads", "https://youtube.com/", false)]
    [InlineData("https://youtube.com@example.test/api/stats/ads", "https://youtube.com/", false)]
    [InlineData("https://google.com/pagead/report", "https://music.youtube.com/", true)]
    [InlineData("https://imasdk.googleapis.com/sdk.js", "https://www.youtube-nocookie.com/embed/abc", true)]
    [InlineData("https://imasdk.googleapis.com/sdk.js", "https://video.example/", false)]
    [InlineData("https://api-v2.soundcloud.com/audio-ads?track=abc", "https://radio.example/", true)]
    [InlineData("https://api-v2.soundcloud.com:8443/audio-ads", "https://soundcloud.com/", true)]
    [InlineData("https://api-v2.soundcloud.com/tracks/abc", "https://soundcloud.com/", false)]
    [InlineData("https://api-v2.soundcloud.com/tracks/123/streams?client_id=x", "https://soundcloud.com/", false)]
    [InlineData("https://api-v2.soundcloud.com/media/soundcloud:tracks:1/abc/stream/hls", "https://soundcloud.com/", false)]
    [InlineData("https://cf-hls-media.sndcdn.com/media/0/30000/abc.m4s", "https://soundcloud.com/", false)]
    [InlineData("https://api-v2.soundcloud.com/stream?promoted_playlist=true", "https://soundcloud.com/", false)]
    [InlineData("https://api-v2.soundcloud.com/me/play-history", "https://soundcloud.com/", false)]
    [InlineData("https://api-v2.soundcloud.com/search?q=audio-ads", "https://soundcloud.com/", false)]
    [InlineData("https://api-v2.soundcloud.com.evil.test/audio-ads", "https://soundcloud.com/", false)]
    [InlineData("https://api.soundcloud.com/audio-ads", "https://soundcloud.com/", false)]
    [InlineData("https://synchrobox.adswizz.com/register2.php", "https://m.soundcloud.com/", true)]
    [InlineData("https://notadswizz.com/x", "https://soundcloud.com/", false)]
    [InlineData("https://htlbid.com/v3/soundcloud.com/htlbid.js", "https://notsoundcloud.com/", false)]
    [InlineData("https://delivery.adswizz.com/podcast.mp3", "https://soundcloud.com/", true)]
    [InlineData("https://delivery.adswizz.com/podcast.mp3", "https://radio.example/", false)]
    [InlineData("https://bid.htlbid.com/banner.js", "https://soundcloud.com/", true)]
    [InlineData("https://bid.htlbid.com/player.js", "https://radio.example/", false)]
    [InlineData("https://ad.sxp.smartclip.net/s7p_ad", "https://www.raiplay.it/", true)]
    [InlineData("https://secure.imrworldwide.com/measure", "https://www.raiplay.it/", true)]
    public void MediaRequestsAreScopedToTheExpectedHosts(string request, string page, bool blocked) =>
        Assert.Equal(blocked, Shield.Blocks(new Uri(request), new Uri(page)));

    [Theory]
    [InlineData("https://publisher.example/", "https://www.youtube-nocookie.com/embed/abc", "ad_status.js", false)]
    [InlineData("https://www.youtube.com/watch", "https://www.youtube.com/watch", "ad_status.js?test=1", false)]
    [InlineData("https://www.youtube.com/watch", "https://publisher.example/frame", "ad_status.js", true)]
    [InlineData("https://www.youtube.com/watch", null, "ad_status.js", true)]
    [InlineData("https://publisher.example/", "https://youtube.com.publisher.example/frame", "ad_status.js", true)]
    [InlineData("https://publisher.example/", "https://youtube.com@publisher.example/frame", "ad_status.js", true)]
    [InlineData("https://publisher.example/", "https://user:pw@youtube.com/embed/demo", "ad_status.js", true)]
    [InlineData("https://publisher.example/", "https://publisher.example/?url=https://www.youtube.com/embed/demo", "ad_status.js", true)]
    [InlineData("https://publisher.example/", "https://m.youtube.com:8443/embed/demo", "ad_status.js", false)]
    [InlineData("https://publisher.example/", "https://youtube.com/", "another.js", true)]
    public void TheYouTubeCheckUsesTheFrameAndOnlyAllowsTheCheckScript(string page, string? frame, string resource, bool blocked) =>
        Assert.Equal(blocked, Shield.Blocks(new Uri("https://static.doubleclick.net/instream/" + resource),
            new Uri(page), frame is null ? null : new Uri(frame)));

    [Theory]
    [InlineData(null, "https://www.youtube-nocookie.com", false)]
    [InlineData(null, "https://music.youtube.com:8443", false)]
    [InlineData("https://www.youtube.com/watch", "https://www.youtube.com", false)]
    [InlineData("https://www.youtube.com/watch", null, false)]
    [InlineData("https://publisher.test/frame", "https://www.youtube.com", true)]
    [InlineData("https://www.youtube.com/watch", "https://publisher.test", true)]
    [InlineData("not a URL", "https://www.youtube.com", true)]
    [InlineData(null, null, true)]
    [InlineData(null, "null", true)]
    [InlineData(null, "https://youtube.com.evil.test", true)]
    [InlineData(null, "https://notyoutube.com", true)]
    [InlineData(null, "https://user@youtube.com", true)]
    [InlineData(null, "https://youtube.com/embed/abc", true)]
    [InlineData(null, "https://youtube.com?other.test", true)]
    [InlineData(null, "https://youtube.com#fragment", true)]
    [InlineData(null, "https://youtube.com https://publisher.test", true)]
    [InlineData(null, "ftp://www.youtube.com", true)]
    public void StatusScriptRequiresAnUnambiguousYouTubeFrame(string? referer, string? origin, bool blocked)
    {
        var frame = Shield.StatusScriptFrame(referer, origin);
        var page = new Uri("https://www.youtube.com/watch");
        Assert.Equal(blocked, Shield.Blocks(new Uri("https://static.doubleclick.net/instream/ad_status.js?v=1"), page, frame));
        Assert.True(Shield.Blocks(new Uri("https://static.doubleclick.net/instream/ad_status.js.bak"), page, frame));
        Assert.True(Shield.Blocks(new Uri("https://static.doubleclick.net:8443/instream/ad_status.js"), page, frame));
        Assert.True(Shield.Blocks(new Uri("https://ads.doubleclick.net/instream/ad_status.js"), page, frame));
    }
}

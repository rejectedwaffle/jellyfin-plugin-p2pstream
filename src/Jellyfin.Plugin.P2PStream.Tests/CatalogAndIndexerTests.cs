using Jellyfin.Plugin.P2PStream.Catalog;
using Jellyfin.Plugin.P2PStream.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Jellyfin.Plugin.P2PStream.Torrent;
using MonoTorrent;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.P2PStream.Tests;

public class CatalogFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "p2p-test-" + Guid.NewGuid().ToString("N"));

    public CatalogFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void A_renamed_title_reuses_its_existing_file()
    {
        File.WriteAllText(Path.Combine(_dir, "Old Name (2001).strm"), "x");
        var file = CatalogBuilder.ReuseExisting(_dir, Path.Combine(_dir, "New Name (2001).strm"), "*.strm");
        Assert.Equal("Old Name (2001).strm", Path.GetFileName(file));
    }

    [Fact]
    public void An_episode_reuses_only_its_own_file()
    {
        File.WriteAllText(Path.Combine(_dir, "Old Show S01E01.strm"), "x");
        File.WriteAllText(Path.Combine(_dir, "Old Show S01E02.strm"), "x");
        Assert.Equal("Old Show S01E02.strm", Path.GetFileName(CatalogBuilder.ReuseExisting(_dir, Path.Combine(_dir, "New Show S01E02.strm"), "* S01E02.strm")));
        Assert.Equal("New Show S01E03.strm", Path.GetFileName(CatalogBuilder.ReuseExisting(_dir, Path.Combine(_dir, "New Show S01E03.strm"), "* S01E03.strm")));
    }

    [Fact]
    public void The_wanted_name_wins_when_it_exists_or_the_folder_is_new()
    {
        File.WriteAllText(Path.Combine(_dir, "A (2001).strm"), "x");
        File.WriteAllText(Path.Combine(_dir, "B (2001).strm"), "x");
        Assert.Equal("B (2001).strm", Path.GetFileName(CatalogBuilder.ReuseExisting(_dir, Path.Combine(_dir, "B (2001).strm"), "*.strm")));
        var fresh = Path.Combine(_dir, "missing", "C (2001).strm");
        Assert.Equal(fresh, CatalogBuilder.ReuseExisting(Path.Combine(_dir, "missing"), fresh, "*.strm"));
    }
}

public class TorznabTests
{
    [Fact]
    public void A_missing_seeder_count_is_unknown_not_zero()
    {
        TestSetup.Settings();
        const string xml = """
            <rss xmlns:torznab="http://torznab.com/schemas/2015/feed"><channel>
              <item><title>Example.Film.2001.1080p.WEB-GROUP</title><enclosure url="http://indexer.example/dl/1" length="1000" />
                <torznab:attr name="infohash" value="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" /></item>
              <item><title>Example.Film.2001.720p.WEB-GROUP</title><enclosure url="http://indexer.example/dl/2" length="1000" />
                <torznab:attr name="seeders" value="12" /><torznab:attr name="peers" value="20" /></item>
            </channel></rss>
            """;
        var list = new TorznabClient(new SourceHealth(), NullLogger<TorznabClient>.Instance).Parse(xml, "Test");
        Assert.Equal(-1, list[0].Seeders);
        Assert.Equal(12, list[1].Seeders);
        Assert.Equal(20, list[1].Peers);
    }
}

public class PlayingTitlesTests
{
    private static ITorrentManagerFile File(string name) => Mock.Of<ITorrentManagerFile>(f => f.Path == name);

    [Fact]
    public void Only_the_files_a_torrent_played_for_a_title_that_is_playing_are_kept()
    {
        var session = new TorrentSession(TestSetup.Hash('a'), null!);
        var episode = File("Show S01E03.mkv");
        session.MarkPlayed("show-s01e03", episode);
        try
        {
            TorrentEngine.PlayingKeys = () => new HashSet<string>(["SHOW-S01E03"], StringComparer.OrdinalIgnoreCase);
            Assert.Equal([episode], TorrentEngine.PlayingFiles(session));
            Assert.True(TorrentEngine.IsPlaying(session));

            // The same title playing elsewhere from another release: this torrent never played it, so it isn't kept.
            var other = new TorrentSession(TestSetup.Hash('b'), null!);
            Assert.False(TorrentEngine.IsPlaying(other));

            TorrentEngine.PlayingKeys = () => new HashSet<string>(["another-title"]);
            Assert.False(TorrentEngine.IsPlaying(session));

            TorrentEngine.PlayingKeys = () => throw new InvalidOperationException("sessions unavailable");
            Assert.False(TorrentEngine.IsPlaying(session)); // never blocks clean-up on an error
        }
        finally
        {
            TorrentEngine.PlayingKeys = null;
        }
    }
}

public class PickTests
{
    [Fact]
    public void A_pick_in_use_is_not_forgotten_after_60_days()
    {
        TestSetup.Settings();
        var file = Path.Combine(Plugin.Instance!.DataFolderPath, "user-picks.json");
        Directory.CreateDirectory(Plugin.Instance.DataFolderPath);
        System.IO.File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, UserPicks.Pick>
        {
            ["user|title"] = new("release-1", DateTime.UtcNow.AddDays(-59)),
        }));
        try
        {
            var picks = new UserPicks(NullLogger<UserPicks>.Instance);
            Assert.Equal("release-1", picks.Get("user", "title"));
            var saved = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, UserPicks.Pick>>(System.IO.File.ReadAllText(file))!;
            Assert.True(DateTime.UtcNow - saved["user|title"].At < TimeSpan.FromMinutes(1)); // used today: 60 more days
        }
        finally
        {
            System.IO.File.Delete(file);
        }
    }

    [Fact]
    public void Auto_keeps_the_pick_of_a_title_playing_when_settings_change()
    {
        var settings = TestSetup.Settings();
        var file = Path.Combine(Plugin.Instance!.DataFolderPath, "resolutions.json");
        try
        {
            var cache = new ResolutionCache(NullLogger<ResolutionCache>.Instance);
            cache.Set("playing", TestSetup.Hash('a'), 0, "Release A", chosen: false);
            cache.Set("idle", TestSetup.Hash('b'), 0, "Release B", chosen: false);
            cache.InUse = hash => hash == TestSetup.Hash('a');
            settings.PreferredResolution = settings.PreferredResolution == 1080 ? 2160 : 1080; // the ranking rules change

            Assert.True(cache.TryGet("playing", out _));
            Assert.False(cache.TryGet("idle", out _)); // Auto picks again for a title nobody is playing
        }
        finally
        {
            System.IO.File.Delete(file);
        }
    }

    [Fact]
    public void Version_menu_names_are_never_cut_short()
    {
        TestSetup.Settings();
        var name = "Example.Film.2020.2160p.UHD.BluRay.REMUX.HDR10.DV.HEVC.TrueHD.Atmos.7.1.English.French.German.Spanish-GROUP";
        Assert.EndsWith(name, StreamOptions.Label(TestSetup.Release(name, 50)));
    }
}

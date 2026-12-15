// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Data.Enums;
using Jellyfin.Xtream.Library.Api;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

/// <summary>
/// Fast sync publishes a catalogue from the category lists, keeps what is published in place, and
/// removes only what is really gone.
/// </summary>
public class FastCatalogSyncTests : IDisposable
{
    private static readonly DateTime Modified = new(2025, 1, 5, 11, 9, 15, DateTimeKind.Utc);

    private readonly string _library = Path.Combine(Path.GetTempPath(), "xtream-fast-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IXtreamClient> _client = new();
    private readonly List<Category> _movieCategories = [new() { CategoryId = 1, CategoryName = "EN | Action" }, new() { CategoryId = 2, CategoryName = "Kids" }];
    private readonly List<Category> _seriesCategories = [new() { CategoryId = 5, CategoryName = "Drama" }];
    private readonly Dictionary<int, List<StreamInfo>> _movies = new() { [1] = [], [2] = [] };
    private readonly Dictionary<int, List<Series>> _series = new() { [5] = [] };
    private readonly HashSet<int> _failing = new();
    private readonly ProviderConfig _provider;

    public FastCatalogSyncTests()
    {
        _provider = new ProviderConfig { BaseUrl = "http://host", Username = "u", Password = "p", LibraryPath = _library, FastSync = true };
        _client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _movieCategories.ToList());
        _client.Setup(c => c.GetSeriesCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _seriesCategories.ToList());
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((ConnectionInfo _, int id, CancellationToken _) => _failing.Contains(id) ? throw new IOException("down") : Task.FromResult(_movies[id].ToList()));
        _client.Setup(c => c.GetSeriesByCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((ConnectionInfo _, int id, CancellationToken _) => _failing.Contains(id) ? throw new IOException("down") : Task.FromResult(_series[id].ToList()));
    }

    public void Dispose()
    {
        if (Directory.Exists(_library))
        {
            Directory.Delete(_library, true);
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Publishes_into_category_folders_without_a_request_per_title()
    {
        _movies[1].Add(Movie(10, "The Matrix (1999)"));
        _movies[2].Add(Movie(11, "Finding Nemo (2003)"));
        _series[5].Add(Show(20, "Breaking Bad (2008)"));

        var result = await SyncAsync();

        Read("Movies", "EN - Action", "The Matrix (1999)", "The Matrix (1999).strm").Should().Be("http://host/movie/u/p/10.mkv");
        Exists("Movies", "Kids", "Finding Nemo (2003)", "Finding Nemo (2003).strm").Should().BeTrue();
        string show = At("Series", "Drama", "Breaking Bad (2008)");
        PendingSeries.Read(show)!.Value.Series.Should().Be(new PendingSeries(20, "Breaking Bad"));
        File.Exists(Path.Combine(show, "tvshow.nfo")).Should().BeTrue();
        PendingSeries.IsUnopened(show).Should().BeTrue();
        result.MoviesCreated.Should().Be(2);
        result.SeriesCreated.Should().Be(1);
        result.Errors.Should().Be(0);
        _client.Verify(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.GetSeriesStreamsBySeriesAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        File.ReadAllText(Path.Combine(_library, FastSyncState.FileName)).Should().NotContain("http://host", "the record holds no address or login");
    }

    [Fact]
    public async Task Second_run_changes_nothing()
    {
        _movies[1].Add(Movie(10, "Film (2001)"));
        _series[5].Add(Show(20, "Show"));
        await SyncAsync();
        OpenSeries(20, "Show");
        var before = Snapshot();

        var result = await SyncAsync();

        Snapshot().Should().BeEquivalentTo(before);
        result.MoviesSkipped.Should().Be(1);
        result.MoviesCreated.Should().Be(0);
        result.SeriesSkipped.Should().Be(1);
    }

    [Fact]
    public async Task Category_folder_survives_a_rename_by_the_provider()
    {
        _movies[2].Add(Movie(11, "Film"));
        await SyncAsync();
        _movieCategories[1] = new Category { CategoryId = 2, CategoryName = "Kids 2026" };

        await SyncAsync();

        Exists("Movies", "Kids", "Film", "Film.strm").Should().BeTrue();
        Directory.Exists(At("Movies", "Kids 2026")).Should().BeFalse();
    }

    [Fact]
    public async Task Title_in_two_categories_is_published_once_and_stays()
    {
        _movies[2].Add(Movie(11, "Film"));
        await SyncAsync();
        _movies[1].Add(Movie(11, "Film"));

        await SyncAsync();

        Strms("Movies").Should().Equal(Path.Combine("Kids", "Film", "Film.strm"));
    }

    [Fact]
    public async Task Unread_category_keeps_its_titles_even_when_listed_elsewhere()
    {
        _movies[2].Add(Movie(11, "Film"));
        _movies[2].Add(Movie(12, "Other"));
        _movies[1].Add(Movie(13, "Third"));
        _series[5].Add(Show(20, "Show"));
        await SyncAsync();
        _movies[1].Add(Movie(11, "Film"));
        _failing.Add(2);
        _failing.Add(5);

        var result = await SyncAsync();

        Strms("Movies").Should().BeEquivalentTo(Path.Combine("Kids", "Film", "Film.strm"), Path.Combine("Kids", "Other", "Other.strm"), Path.Combine("EN - Action", "Third", "Third.strm"));
        Directory.Exists(At("Series", "Drama", "Show")).Should().BeTrue();
        result.Errors.Should().Be(2);
    }

    [Fact]
    public async Task Suddenly_empty_category_keeps_its_titles()
    {
        _movies[2].Add(Movie(11, "Film"));
        _movies[1].Add(Movie(13, "Third"));
        await SyncAsync();
        _movies[2].Clear();

        await SyncAsync();

        Strms("Movies").Should().HaveCount(2);
    }

    [Fact]
    public async Task Removed_titles_are_deleted_with_everything_written_for_them()
    {
        _movies[1].Add(Movie(10, "Stays"));
        _movies[1].Add(Movie(11, "Goes"));
        _series[5].Add(Show(20, "Stays"));
        _series[5].Add(Show(21, "Goes"));
        await SyncAsync();
        OpenSeries(21, "Goes");
        _movies[1].RemoveAt(1);
        _series[5].RemoveAt(1);

        var result = await SyncAsync();

        Directory.Exists(At("Movies", "EN - Action", "Goes")).Should().BeFalse();
        Directory.Exists(At("Series", "Drama", "Goes")).Should().BeFalse();
        Directory.Exists(At("Series", "Drama", "Stays")).Should().BeTrue();
        result.MoviesDeleted.Should().Be(1);
        result.SeriesDeleted.Should().Be(1);
    }

    [Fact]
    public async Task A_file_the_user_added_keeps_the_folder()
    {
        _movies[1].Add(Movie(10, "Stays"));
        _movies[1].Add(Movie(11, "Goes"));
        await SyncAsync();
        string own = At("Movies", "EN - Action", "Goes", "Goes.en.srt");
        File.WriteAllText(own, "mine");
        _movies[1].RemoveAt(1);

        await SyncAsync();

        File.Exists(own).Should().BeTrue();
        Exists("Movies", "EN - Action", "Goes", "Goes.strm").Should().BeFalse();
    }

    [Fact]
    public async Task Large_loss_is_not_carried_out_but_unticking_a_category_is()
    {
        _movies[1].AddRange(Enumerable.Range(100, 20).Select(i => Movie(i, "Film " + i)));
        _movies[2].AddRange(Enumerable.Range(200, 20).Select(i => Movie(i, "Kid " + i)));
        await SyncAsync();
        _movies[1].RemoveRange(0, 15);

        var blocked = await SyncAsync();

        Strms("Movies").Should().HaveCount(40);
        blocked.OrphanCleanupBlockedByThreshold.Should().BeTrue();
        blocked.MovieOrphansSkipped.Should().Be(15);

        _movies[1].Clear();
        _movies[1].AddRange(Enumerable.Range(100, 20).Select(i => Movie(i, "Film " + i)));
        _provider.SelectedVodCategoryIds = [1];
        var unticked = await SyncAsync();

        Strms("Movies").Should().HaveCount(20).And.OnlyContain(f => f.StartsWith("EN - Action"));
        unticked.MoviesDeleted.Should().Be(20);
    }

    [Fact]
    public async Task Reuploaded_movie_takes_over_the_file_of_the_old_one()
    {
        _movies[1].Add(Movie(10, "Film (2001)"));
        await SyncAsync();
        _movies[1][0] = Movie(99, "Film (2001)");

        await SyncAsync();

        Strms("Movies").Should().Equal(Path.Combine("EN - Action", "Film (2001)", "Film (2001).strm"));
        Read("Movies", "EN - Action", "Film (2001)", "Film (2001).strm").Should().EndWith("/99.mkv");
        (await SyncAsync()).MoviesSkipped.Should().Be(1);
    }

    [Fact]
    public async Task Same_names_do_not_overwrite_each_other()
    {
        _movies[1].Add(Movie(10, "Film"));
        _movies[1].Add(Movie(11, "Film"));
        _series[5].Add(Show(20, "EN - Show"));
        _series[5].Add(Show(21, "DE - Show"));

        await SyncAsync();

        Strms("Movies").Should().BeEquivalentTo(Path.Combine("EN - Action", "Film", "Film.strm"), Path.Combine("EN - Action", "Film", "Film - 11.strm"));
        Directory.GetDirectories(At("Series", "Drama")).Select(Path.GetFileName).Should().BeEquivalentTo("Show", "Show - 21");
    }

    [Fact]
    public async Task Renamed_movie_moves_and_leaves_nothing_behind()
    {
        _movies[1].Add(Movie(10, "Old"));
        await SyncAsync();
        _movies[1][0] = Movie(10, "New");

        await SyncAsync();

        Directory.GetDirectories(At("Movies", "EN - Action")).Select(Path.GetFileName).Should().Equal("New");
    }

    [Fact]
    public async Task Changed_series_is_marked_again_and_keeps_its_episodes()
    {
        _series[5].Add(Show(20, "Show"));
        await SyncAsync();
        string folder = At("Series", "Drama", "Show");
        OpenSeries(20, "Show");
        _series[5][0].LastModified = Modified.AddDays(1);

        await SyncAsync();

        PendingSeries.IsMarked(folder).Should().BeTrue();
        Strms("Series").Should().Equal(Path.Combine("Drama", "Show", "Season 1", "Show - S01E01 - Pilot.strm"));
    }

    [Fact]
    public async Task New_login_is_written_to_movies_and_loaded_episodes()
    {
        _movies[1].Add(Movie(10, "Film"));
        _series[5].Add(Show(20, "Show"));
        await SyncAsync();
        OpenSeries(20, "Show");
        _provider.Password = "new";
        _failing.Add(1);
        await SyncAsync();
        Read("Movies", "EN - Action", "Film", "Film.strm").Should().Contain("/u/p/", "its category could not be read");
        _failing.Clear();

        await SyncAsync();

        Read("Movies", "EN - Action", "Film", "Film.strm").Should().Be("http://host/movie/u/new/10.mkv");
        Read("Series", "Drama", "Show", "Season 1", "Show - S01E01 - Pilot.strm").Should().Be("http://host/series/u/new/501.mkv");
        PendingSeries.IsMarked(At("Series", "Drama", "Show")).Should().BeFalse();
    }

    [Fact]
    public async Task Refuses_a_library_of_the_classic_sync()
    {
        string old = At("Movies", "Film", "Film.strm");
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        File.WriteAllText(old, "http://host/movie/u/p/1.mkv");

        await FluentActions.Awaiting(() => SyncAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("*empty library path*");

        File.Exists(old).Should().BeTrue();
        await FluentActions.Awaiting(() => new FastCatalogSync(_client.Object, new SyncProgress(), NullLogger.Instance).RunAsync(_provider, true, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*more than one provider*");
    }

    [Fact]
    public async Task Multiple_folder_mode_uses_the_mapped_folders()
    {
        _movies[1].Add(Movie(10, "Film"));
        _movies[2].Add(Movie(11, "Kid"));
        _provider.MovieFolderMode = "Multiple";
        _provider.MovieFolderMappings = "Mine=1";

        await SyncAsync();

        Strms("Movies").Should().Equal(Path.Combine("Mine", "Film", "Film.strm"));
    }

    [Fact]
    public async Task Episodes_keep_their_files_when_the_provider_changes_them()
    {
        _series[5].Add(Show(20, "Show"));
        await SyncAsync();
        string folder = At("Series", "Drama", "Show");

        await SeriesEpisodeFiles.WriteAsync(folder, "Show", Info(Ep(501, 1, "Pilot"), Ep(502, 2, "Show - S01E02 - Second")), _provider, CancellationToken.None);

        Strms("Series").Select(Path.GetFileName).Should().BeEquivalentTo("Show - S01E01 - Pilot.strm", "Show - S01E02 - Second.strm");
        File.ReadAllText(Path.Combine(folder, "Season 1", "Show - S01E02 - Second.nfo")).Should().Contain("<title>Second</title>");

        // 501 got a new title, 502 was uploaded again as 602, and 603 is new.
        await SeriesEpisodeFiles.WriteAsync(folder, "Show", Info(Ep(501, 1, "Pilot, part one"), Ep(602, 2, "2nd"), Ep(603, 3, "Third")), _provider, CancellationToken.None);

        Strms("Series").Select(Path.GetFileName).Should().BeEquivalentTo("Show - S01E01 - Pilot.strm", "Show - S01E02 - Second.strm", "Show - S01E03 - Third.strm");
        Read("Series", "Drama", "Show", "Season 1", "Show - S01E02 - Second.strm").Should().EndWith("/602.mkv");

        await SeriesEpisodeFiles.WriteAsync(folder, "Show", Info(Ep(603, 3, "Third")), _provider, CancellationToken.None);

        Directory.GetFiles(Path.Combine(folder, "Season 1")).Select(Path.GetFileName).Should().BeEquivalentTo("Show - S01E03 - Third.strm", "Show - S01E03 - Third.nfo");
    }

    [Fact]
    public async Task Marker_written_during_a_load_is_kept()
    {
        Directory.CreateDirectory(_library);
        PendingSeries.Mark(_library, 1, "Show");
        var read = PendingSeries.Read(_library)!.Value;
        await Task.Delay(50);
        PendingSeries.Mark(_library, 1, "Show");

        PendingSeries.Clear(_library, read.WrittenUtc);
        PendingSeries.IsMarked(_library).Should().BeTrue();

        PendingSeries.Clear(_library, PendingSeries.Read(_library)!.Value.WrittenUtc);
        PendingSeries.IsMarked(_library).Should().BeFalse();
    }

    [Fact]
    public async Task Posters_are_noted_for_later_and_older_info_files_converted_in_place()
    {
        _movies[1].Add(Movie(10, "Film"));
        await SyncAsync();
        string info = At("Movies", "EN - Action", "Film", "Film.nfo");
        var movie = new Movie { Path = At("Movies", "EN - Action", "Film", "Film.strm") };
        File.ReadAllText(info).Should().NotContain("<thumb", "Jellyfin would download it during the scan");
        ImageLoader.FindUrl(movie, ImageType.Primary).Should().Be("http://img/10.jpg");
        ImageLoader.FindUrl(movie, ImageType.Backdrop).Should().BeNull();

        // As version 2.0.39.1 left it.
        File.WriteAllText(info, "<movie>\n  <thumb aspect=\"poster\">http://img/a?x=1&amp;y=2</thumb>\n  <fanart>\n    <thumb>http://img/b.jpg</thumb>\n  </fanart>\n</movie>");
        File.SetLastWriteTimeUtc(info, Modified);
        var state = FastSyncState.Load(_library)!;
        state.InfoVersion = 0;
        state.Save(_library);

        await SyncAsync();

        File.ReadAllText(info).Should().NotContain("<thumb").And.NotContain("<fanart");
        ImageLoader.FindUrl(movie, ImageType.Primary).Should().Be("http://img/a?x=1&y=2");
        ImageLoader.FindUrl(movie, ImageType.Backdrop).Should().Be("http://img/b.jpg");
        File.GetLastWriteTimeUtc(info).Should().Be(Modified, "Jellyfin would read every title again");
        FastSyncState.Load(_library)!.InfoVersion.Should().Be(FastSyncState.CurrentInfoVersion);
    }

    [Fact]
    public async Task Only_category_folders_are_taken_for_plain_folders()
    {
        _series[5].Add(Show(20, "Show"));
        await SyncAsync();
        bool IsCategory(params string[] parts) => CategoryFolderResolver.IsCategoryFolder(At(parts), [_provider]);

        IsCategory("Series", "Drama").Should().BeTrue();
        IsCategory("Series", "Drama", "Show").Should().BeFalse();
        IsCategory("Series").Should().BeFalse();
        IsCategory("Movies", "Kids").Should().BeFalse();
        _provider.FastSync = false;
        IsCategory("Series", "Drama").Should().BeFalse("the classic sync names its own folders");
    }

    [Fact]
    public async Task Only_a_series_nobody_opened_loses_its_watched_tick()
    {
        _series[5].Add(Show(20, "Opened"));
        _series[5].Add(Show(21, "Unopened"));
        await SyncAsync();
        OpenSeries(20, "Opened");
        var library = new Mock<ILibraryManager>();
        BaseItemDto Item(string name)
        {
            var id = Guid.NewGuid();
            library.Setup(l => l.GetItemById(id)).Returns(new MediaBrowser.Controller.Entities.TV.Series { Path = At("Series", "Drama", name) });
            return new BaseItemDto { Id = id, Type = BaseItemKind.Series, UserData = new UserItemDataDto { Key = name, Played = true, UnplayedItemCount = 0 } };
        }

        var page = new QueryResult<BaseItemDto>([Item("Opened"), Item("Unopened")]);

        using var images = new ImageLoader(Mock.Of<IProviderManager>(), NullLogger<ImageLoader>.Instance);
        new OpenSeriesFilter(library.Object, null!, images).Complete(page);

        page.Items.Select(i => i.UserData!.Played).Should().Equal(true, false);
    }

    [Theory]
    [InlineData("EN | Action", "EN - Action")]
    [InlineData("DE | Action", "DE - Action")]
    [InlineData("|AR| Sci-Fi/Fantasy", "AR- Sci-Fi-Fantasy")]
    [InlineData("  What?  *New*  ", "What New")]
    [InlineData("../..", "Category 7")]
    [InlineData("", "Category 7")]
    [InlineData("CON", "Category 7")]
    [InlineData("أفلام عربية", "أفلام عربية")]
    public void Category_names_become_safe_folder_names(string name, string expected)
        => FastCatalogSync.CategoryFolderName(name, 7).Should().Be(expected);

    [Theory]
    [InlineData("Show - S01E02 - Title.strm", "Title")]
    [InlineData("Show - S01E02.strm", "Episode 2")]
    public void Episode_title_is_taken_from_the_file_name(string file, string expected)
        => SeriesEpisodeFiles.EpisodeTitle(file, 2).Should().Be(expected);

    private static StreamInfo Movie(int id, string name) => new() { StreamId = id, Name = name, ContainerExtension = "mkv", StreamIcon = "http://img/" + id + ".jpg" };

    private static Series Show(int id, string name) => new() { SeriesId = id, Name = name, Plot = "Plot", LastModified = Modified };

    private static Episode Ep(int id, int number, string title) => new() { EpisodeId = id, EpisodeNum = number, Title = title, ContainerExtension = "mkv" };

    private static SeriesStreamInfo Info(params Episode[] episodes) => new() { Episodes = new Dictionary<int, ICollection<Episode>> { [1] = episodes } };

    private Task<SyncResult> SyncAsync() => new FastCatalogSync(_client.Object, new SyncProgress(), NullLogger.Instance).RunAsync(_provider, false, CancellationToken.None);

    // What the loader does when someone opens the series, without Jellyfin.
    private void OpenSeries(int id, string name)
    {
        string folder = At("Series", "Drama", name);
        SeriesEpisodeFiles.WriteAsync(folder, name, Info(Ep(501, 1, "Pilot")), _provider, CancellationToken.None).GetAwaiter().GetResult();
        var pending = PendingSeries.Read(folder)!.Value;
        pending.Series.SeriesId.Should().Be(id);
        PendingSeries.Clear(folder, pending.WrittenUtc);
    }

    private string At(params string[] parts) => Path.Combine([_library, .. parts]);

    private bool Exists(params string[] parts) => File.Exists(At(parts));

    private string Read(params string[] parts) => File.ReadAllText(At(parts));

    private List<string> Strms(string type) => Directory.GetFiles(At(type), "*.strm", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(At(type), f)).ToList();

    private Dictionary<string, DateTime> Snapshot() => Directory.GetFiles(_library, "*", SearchOption.AllDirectories)
        .Where(f => Path.GetFileName(f) != FastSyncState.FileName)
        .ToDictionary(f => f, File.GetLastWriteTimeUtc);
}

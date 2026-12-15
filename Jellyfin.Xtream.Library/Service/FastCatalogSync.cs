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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Publishes a provider's whole catalogue from its category lists alone. It makes one request per
/// category and none per title, so the requests it needs do not grow with the number of movies and
/// series. Series are published without episodes; <see cref="SeriesEpisodeLoader"/> fetches those
/// when someone opens the series.
/// </summary>
/// <param name="client">The Xtream API client, already configured for the provider.</param>
/// <param name="progress">Progress shown on the dashboard.</param>
/// <param name="logger">The logger.</param>
internal sealed class FastCatalogSync(IXtreamClient client, SyncProgress progress, ILogger logger)
{
    private const int FileParallelism = 8;
    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(15);

    private readonly object _stateLock = new();
    private DateTime _lastSave = DateTime.UtcNow;

    /// <summary>
    /// Runs one sync.
    /// </summary>
    /// <param name="provider">The provider.</param>
    /// <param name="sharesLibraryPath">Whether another provider writes to the same folder.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>What was added, changed and removed.</returns>
    internal async Task<SyncResult> RunAsync(ProviderConfig provider, bool sharesLibraryPath, CancellationToken cancellationToken)
    {
        var result = new SyncResult { StartTime = DateTime.UtcNow };
        if (sharesLibraryPath)
        {
            throw new InvalidOperationException($"Fast sync needs a library path of its own, but '{provider.LibraryPath}' is used by more than one provider.");
        }

        string moviesPath = Path.Combine(provider.LibraryPath, "Movies");
        string seriesPath = Path.Combine(provider.LibraryPath, "Series");
        Directory.CreateDirectory(moviesPath);
        Directory.CreateDirectory(seriesPath);

        var state = FastSyncState.Load(provider.LibraryPath);
        if (state == null)
        {
            // Files of the classic sync sit in other folders under other names. Publishing beside
            // them would list every title twice.
            if (HasStrmFiles(moviesPath) || HasStrmFiles(seriesPath))
            {
                throw new InvalidOperationException($"Fast sync needs an empty library path, but '{provider.LibraryPath}' already holds movies or series from the classic sync. Choose a new library path, or delete the existing movies and series in the plugin settings first.");
            }

            state = new FastSyncState { LastFullCheckUtc = DateTime.UtcNow, InfoVersion = FastSyncState.CurrentInfoVersion };
            state.Save(provider.LibraryPath);
        }

        if (state.InfoVersion < FastSyncState.CurrentInfoVersion)
        {
            ImageLoader.ConvertInfoFiles(provider.LibraryPath, cancellationToken);
            state.InfoVersion = FastSyncState.CurrentInfoVersion;
            state.Save(provider.LibraryPath);
        }

        var connection = new ConnectionInfo(provider.BaseUrl, provider.Username, provider.Password);
        string loginHash = FastSyncState.HashLogin(connection);
        bool loginChanged = !string.Equals(state.LoginHash, loginHash, StringComparison.Ordinal);
        bool fullCheck = (DateTime.UtcNow - state.LastFullCheckUtc).TotalDays >= provider.FullSyncIntervalDays;
        bool complete = true;

        try
        {
            if (provider.SyncMovies)
            {
                progress.MoviePhase = "Reading movie lists";
                var listing = await ReadMoviesAsync(provider, connection, state, cancellationToken).ConfigureAwait(false);
                complete &= listing.Complete;
                await PublishMoviesAsync(provider, connection, moviesPath, state, listing, loginChanged || fullCheck, result, cancellationToken).ConfigureAwait(false);
                progress.MoviePhase = string.Empty;
            }

            if (provider.SyncSeries)
            {
                progress.SeriesPhase = "Reading series lists";
                var listing = await ReadSeriesAsync(provider, connection, state, cancellationToken).ConfigureAwait(false);
                complete &= listing.Complete;
                await PublishSeriesAsync(provider, connection, seriesPath, state, listing, loginChanged, fullCheck, result, cancellationToken).ConfigureAwait(false);
            }

            // A title that was not read, failed, or belongs to a type that is switched off still has
            // the old login in its files, so the change stays pending until a run covers them all.
            bool coversAll = (provider.SyncMovies || state.Movies.Count == 0) && (provider.SyncSeries || state.Series.Count == 0);
            if (complete && coversAll && result.Errors == 0)
            {
                state.LoginHash = loginHash;
            }

            if (fullCheck && complete)
            {
                state.LastFullCheckUtc = DateTime.UtcNow;
            }
        }
        finally
        {
            // Also after a cancel or an error, so the next run continues from here.
            state.Save(provider.LibraryPath);
            progress.MoviePhase = string.Empty;
            progress.SeriesPhase = string.Empty;
        }

        result.EndTime = DateTime.UtcNow;
        result.Success = true;
        logger.LogInformation(
            "Fast sync of {Provider} finished in {Seconds:F0} s: movies {MoviesCreated} added, {MoviesUpdated} updated, {MoviesDeleted} removed; series {SeriesCreated} added, {SeriesDeleted} removed",
            provider.Name,
            (result.EndTime - result.StartTime).TotalSeconds,
            result.MoviesCreated,
            result.MoviesUpdated,
            result.MoviesDeleted,
            result.SeriesCreated,
            result.SeriesDeleted);
        return result;
    }

    /// <summary>
    /// Turns a provider's category name into a folder name. Unlike a title, it keeps its language
    /// tag: "EN | Action" and "DE | Action" are two categories.
    /// </summary>
    /// <param name="name">The category name.</param>
    /// <param name="categoryId">The category id, used when nothing of the name is left.</param>
    /// <returns>A folder name valid on Windows and Linux.</returns>
    internal static string CategoryFolderName(string? name, int categoryId)
    {
        var sb = new StringBuilder();
        foreach (char c in name ?? string.Empty)
        {
            if (c is '|' or '/' or '\\' or ':' or '┃')
            {
                sb.Append('-');
            }
            else if (char.IsControl(c) || c is '<' or '>' or '"' or '?' or '*')
            {
                sb.Append(' ');
            }
            else
            {
                sb.Append(c);
            }
        }

        string cleaned = string.Join(' ', sb.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        cleaned = CutName(cleaned.Trim(' ', '.', '-'), 100);
        return cleaned.Length == 0 || IsReservedWindowsName(cleaned)
            ? $"Category {categoryId.ToString(CultureInfo.InvariantCulture)}"
            : cleaned;
    }

    /// <summary>
    /// Deletes what the plugin wrote for one series, and its folder when nothing else is in it.
    /// </summary>
    /// <param name="folder">The series folder.</param>
    internal static void DeleteSeriesFolder(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var strm in Directory.GetFiles(folder, "*.strm", SearchOption.AllDirectories))
        {
            File.Delete(strm);
            StrmSyncService.DeleteEpisodeSidecars(strm);
        }

        File.Delete(Path.Combine(folder, PendingSeries.FileName));
        foreach (var season in Directory.GetDirectories(folder))
        {
            DeleteIfEmpty(season);
        }

        StrmSyncService.DeleteLeftoverSidecars(folder);
        DeleteIfEmpty(folder);
    }

    /// <summary>
    /// Deletes a folder that holds nothing.
    /// </summary>
    /// <param name="folder">The folder.</param>
    internal static void DeleteIfEmpty(string folder)
    {
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
        }
    }

    /// <summary>
    /// Writes a file only when its content differs, so an unchanged file keeps its date and
    /// Jellyfin does not read it again.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="content">What it should hold.</param>
    /// <returns>True when it was written.</returns>
    internal static bool WriteIfDifferent(string path, string content)
    {
        if (File.Exists(path) && string.Equals(File.ReadAllText(path), content, StringComparison.Ordinal))
        {
            return false;
        }

        File.WriteAllText(path, content);
        return true;
    }

    private static bool HasStrmFiles(string path)
        => Directory.EnumerateFiles(path, "*.strm", SearchOption.AllDirectories).Any();

    private static bool IsReservedWindowsName(string name)
    {
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]));
    }

    // Windows drops trailing dots and spaces from a folder name, so a name keeping them would not
    // match what is on disk afterwards.
    private static string CutName(string name, int maxBytes)
    {
        while (Encoding.UTF8.GetByteCount(name) > maxBytes)
        {
            name = name[..^(name.Length > 1 && char.IsLowSurrogate(name[^1]) ? 2 : 1)];
        }

        return name.TrimEnd(' ', '.', '-');
    }

    private static string TitleFolderName(string sanitizedName, int? year, string fallback)
    {
        // Titles that clean down to nothing are different films, so they may not share a folder.
        string title = CutName(sanitizedName, 180);
        if (title.Length == 0 || string.Equals(title, "Unknown", StringComparison.Ordinal) || IsReservedWindowsName(title))
        {
            title = fallback;
        }

        return year.HasValue ? $"{title} ({year.Value.ToString(CultureInfo.InvariantCulture)})" : title;
    }

    private static string? InsideOf(string basePath, string categoryFolder, string folder)
    {
        string root = Path.GetFullPath(basePath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string path = Path.GetFullPath(Path.Combine(basePath, categoryFolder, folder));
        return folder.Length > 0 && path.StartsWith(root, StringComparison.Ordinal) ? path : null;
    }

    // The title folders on disk, one listing per category folder instead of one check per title.
    private static HashSet<string> ListTitleFolders(string basePath, IEnumerable<string> categoryFolders)
    {
        var found = new HashSet<string>(StrmSyncService.PathClaimComparer);
        foreach (var categoryFolder in categoryFolders.Distinct(StrmSyncService.PathClaimComparer))
        {
            string path = Path.Combine(basePath, categoryFolder);
            if (!Directory.Exists(path))
            {
                continue;
            }

            foreach (var folder in Directory.EnumerateDirectories(path))
            {
                found.Add(Path.Combine(categoryFolder, Path.GetFileName(folder)));
            }
        }

        return found;
    }

    private static bool StaysPut(FastSyncEntry entry, string name, string folder)
        => string.Equals(entry.Name, name, StringComparison.Ordinal) && string.Equals(entry.CategoryFolder, folder, StringComparison.Ordinal);

    private static string MoviePath(FastSyncEntry entry) => Path.Combine(entry.CategoryFolder, entry.Folder, entry.File);

    private static string SeriesPath(FastSyncEntry entry) => Path.Combine(entry.CategoryFolder, entry.Folder);

    private static void DeleteMovie(string basePath, FastSyncEntry entry)
    {
        if (entry.File.Length == 0 || InsideOf(basePath, entry.CategoryFolder, entry.Folder) is not string folder || !Directory.Exists(folder))
        {
            return;
        }

        File.Delete(Path.Combine(folder, Path.GetFileName(entry.File)));
        StrmSyncService.DeleteLeftoverSidecars(folder);
        DeleteIfEmpty(folder);
    }

    private Task<Listing<StreamInfo>> ReadMoviesAsync(ProviderConfig provider, ConnectionInfo connection, FastSyncState state, CancellationToken cancellationToken)
        => ReadAsync(
            "movie",
            provider,
            ct => client.GetVodCategoryAsync(connection, ct),
            (id, ct) => client.GetVodStreamsByCategoryAsync(connection, id, ct),
            s => s.StreamId,
            provider.MovieFolderMode,
            provider.MovieFolderMappings,
            provider.SelectedVodCategoryIds,
            provider.MovieCategoriesMode,
            ContentExclusionFilter.BuildSet(provider.ExcludedVodStreamIds),
            state.Movies,
            state.MovieCategoryFolders,
            cancellationToken);

    private Task<Listing<Series>> ReadSeriesAsync(ProviderConfig provider, ConnectionInfo connection, FastSyncState state, CancellationToken cancellationToken)
        => ReadAsync(
            "series",
            provider,
            ct => client.GetSeriesCategoryAsync(connection, ct),
            (id, ct) => client.GetSeriesByCategoryAsync(connection, id, ct),
            s => s.SeriesId,
            provider.SeriesFolderMode,
            provider.SeriesFolderMappings,
            provider.SelectedSeriesCategoryIds,
            provider.SeriesCategoriesMode,
            ContentExclusionFilter.BuildSet(provider.ExcludedSeriesIds),
            state.Series,
            state.SeriesCategoryFolders,
            cancellationToken);

    private async Task<Listing<T>> ReadAsync<T>(
        string kind,
        ProviderConfig provider,
        Func<CancellationToken, Task<List<Category>>> getCategories,
        Func<int, CancellationToken, Task<List<T>>> getItems,
        Func<T, int> getId,
        string folderMode,
        string mappingText,
        int[] selectedIds,
        string categoriesMode,
        HashSet<int> excluded,
        Dictionary<int, FastSyncEntry> published,
        Dictionary<int, string> categoryFolders,
        CancellationToken cancellationToken)
    {
        bool multiple = StrmSyncService.IsMultipleFolderMode(folderMode);
        var mappings = multiple ? StrmSyncService.ParseFolderMappings(mappingText) : new Dictionary<int, List<string>>();
        var selection = StrmSyncService.ResolveCategorySelection(folderMode, mappings, selectedIds, categoriesMode);
        var listing = new Listing<T>();
        if (selection.SyncsNothing)
        {
            logger.LogWarning("No {Kind} categories are assigned to a folder, so fast sync leaves the published ones as they are", kind);
            listing.Complete = false;
            listing.Skip = true;
            return listing;
        }

        var categories = (await getCategories(cancellationToken).ConfigureAwait(false))
            .DistinctBy(c => c.CategoryId)
            .ToList();
        if (categories.Count == 0)
        {
            logger.LogWarning("The provider listed no {Kind} categories; everything published stays", kind);
            listing.Complete = published.Count == 0;
            listing.Skip = true;
            return listing;
        }

        listing.KnownCategoryIds.UnionWith(categories.Select(c => c.CategoryId));
        listing.Excluded.UnionWith(excluded);
        var selected = categories.Where(c => selection.ShouldSync(c.CategoryId)).ToList();
        listing.SelectedCategoryIds.UnionWith(selected.Select(c => c.CategoryId));
        AssignFolders(provider, multiple, mappings, selected, categoryFolders, listing.FolderByCategory);

        progress.AddTotalCategories(selected.Count);
        var answers = new ConcurrentDictionary<int, List<T>>();
        await Parallel.ForEachAsync(
            selected,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, provider.SyncParallelism), CancellationToken = cancellationToken },
            async (category, ct) =>
            {
                try
                {
                    answers[category.CategoryId] = await getItems(category.CategoryId, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not read {Kind} category {CategoryName}; its published titles stay", kind, category.CategoryName);
                    listing.Failures.Add(new FailedItem { ItemType = "Category", ItemId = category.CategoryId, Name = category.CategoryName, ErrorMessage = ex.Message });
                }
                finally
                {
                    progress.IncrementCategoriesProcessed();
                }
            }).ConfigureAwait(false);

        // In the provider's order, so which of several categories places a title is stable.
        var inUse = published.Values.Select(e => e.CategoryId).ToHashSet();
        foreach (var category in selected)
        {
            if (!answers.TryGetValue(category.CategoryId, out var items) || (items.Count == 0 && inUse.Contains(category.CategoryId)))
            {
                // An overloaded provider also answers with an empty list. Removing a category's
                // titles on that would cost their watched state.
                listing.UnreadCategoryIds.Add(category.CategoryId);
                listing.Complete = false;
                continue;
            }

            string folder = listing.FolderByCategory[category.CategoryId];
            foreach (var item in items)
            {
                int id = getId(item);
                if (id <= 0 || ContentExclusionFilter.IsExcluded(excluded, id))
                {
                    continue;
                }

                // Listed in several categories: the one it was published in wins, else the first.
                if (!listing.Items.TryGetValue(id, out var known)
                    || (published.TryGetValue(id, out var entry)
                        && string.Equals(entry.CategoryFolder, folder, StringComparison.Ordinal)
                        && !string.Equals(entry.CategoryFolder, known.Folder, StringComparison.Ordinal)))
                {
                    listing.Items[id] = (item, category.CategoryId, folder);
                }
            }
        }

        // A title that stays listed elsewhere must not move out of a category that merely could
        // not be read this time.
        foreach (var (id, entry) in published)
        {
            if (listing.UnreadCategoryIds.Contains(entry.CategoryId)
                && listing.Items.TryGetValue(id, out var elsewhere)
                && !string.Equals(elsewhere.Folder, entry.CategoryFolder, StringComparison.Ordinal))
            {
                listing.Items[id] = (elsewhere.Item, entry.CategoryId, entry.CategoryFolder);
            }
        }

        return listing;
    }

    private static void AssignFolders(
        ProviderConfig provider,
        bool multiple,
        Dictionary<int, List<string>> mappings,
        List<Category> selected,
        Dictionary<int, string> categoryFolders,
        Dictionary<int, string> folderByCategory)
    {
        // One spelling per folder: on Windows "Action" and "ACTION" are the same one.
        var spelling = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var known in categoryFolders.Values)
        {
            spelling.TryAdd(known, known);
        }

        foreach (var category in selected)
        {
            string? folder;
            if (mappings.TryGetValue(category.CategoryId, out var mapped))
            {
                // A title lives in one folder here, so that it is one item in Jellyfin.
                folder = mapped[0];
            }
            else if (multiple || !provider.FastSyncCategoryFolders)
            {
                folder = string.Empty;
            }
            else if (!categoryFolders.TryGetValue(category.CategoryId, out folder))
            {
                folder = CategoryFolderName(category.CategoryName, category.CategoryId);
                if (!spelling.TryAdd(folder, folder))
                {
                    folder = spelling[folder];
                }

                categoryFolders[category.CategoryId] = folder;
            }

            folderByCategory[category.CategoryId] = folder;
        }
    }

    private async Task PublishMoviesAsync(
        ProviderConfig provider,
        ConnectionInfo connection,
        string basePath,
        FastSyncState state,
        Listing<StreamInfo> listing,
        bool checkFiles,
        SyncResult result,
        CancellationToken cancellationToken)
    {
        result.AddFailedItems(listing.Failures);
        result.AddErrors(listing.Failures.Count);
        if (listing.Skip)
        {
            return;
        }

        progress.MoviePhase = "Publishing movies";
        progress.AddTotalItems(listing.Items.Count);
        var existing = ListTitleFolders(basePath, state.Movies.Values.Select(e => e.CategoryFolder));
        var claimed = new HashSet<string>(StrmSyncService.PathClaimComparer);
        var write = new List<(StreamInfo Movie, FastSyncEntry Entry, FastSyncEntry? Old)>();
        int unchanged = 0;

        // Published movies keep their file names before any new movie may claim one. One that left
        // the provider gives its name up: a re-uploaded film comes back under a new id, and taking
        // over the file keeps its watched state in Jellyfin.
        foreach (var (id, entry) in state.Movies)
        {
            if (!listing.Items.TryGetValue(id, out var listed))
            {
                if (listing.UnreadCategoryIds.Contains(entry.CategoryId))
                {
                    claimed.Add(MoviePath(entry));
                }

                continue;
            }

            if (!StaysPut(entry, listed.Item.Name, listed.Folder))
            {
                continue;
            }

            claimed.Add(MoviePath(entry));
            entry.CategoryId = listed.CategoryId;
            string extension = listed.Item.ContainerExtension ?? string.Empty;
            if (!checkFiles
                && string.Equals(entry.Extension, extension, StringComparison.Ordinal)
                && existing.Contains(SeriesPath(entry)))
            {
                unchanged++;
                progress.IncrementItemsProcessed();
                continue;
            }

            write.Add((listed.Item, entry, entry));
        }

        foreach (var (id, (movie, categoryId, folder)) in listing.Items.OrderBy(i => i.Key))
        {
            state.Movies.TryGetValue(id, out var old);
            if (old != null && StaysPut(old, movie.Name, folder))
            {
                continue;
            }

            string title = TitleFolderName(
                StrmSyncService.SanitizeFileName(movie.Name, provider.CustomTitleRemoveTerms, isMovie: true),
                StrmSyncService.ExtractYear(movie.Name),
                $"Movie {id.ToString(CultureInfo.InvariantCulture)}");
            string file = StrmSyncService.BuildMovieStrmFileName(title, StrmSyncService.ExtractVersionLabel(movie.Name), provider.RegexRemovalPatterns);
            if (!claimed.Add(Path.Combine(folder, title, file)))
            {
                file = StrmSyncService.AlternativeFileName(file, id);
                claimed.Add(Path.Combine(folder, title, file));
            }

            write.Add((movie, new FastSyncEntry { Name = movie.Name, CategoryFolder = folder, Folder = title, File = file, CategoryId = categoryId }, old));
        }

        int created = 0;
        int updated = 0;
        var infoFiles = new ConcurrentDictionary<string, byte>(StrmSyncService.PathClaimComparer);
        var superseded = new ConcurrentBag<FastSyncEntry>();
        try
        {
            await Parallel.ForEachAsync(
                write,
                new ParallelOptions { MaxDegreeOfParallelism = FileParallelism, CancellationToken = cancellationToken },
                async (item, ct) =>
                {
                    var (movie, entry, old) = item;
                    try
                    {
                        string folder = InsideOf(basePath, entry.CategoryFolder, entry.Folder)
                            ?? throw new InvalidOperationException("The folder is outside the library path.");
                        Directory.CreateDirectory(folder);
                        string extension = movie.ContainerExtension ?? string.Empty;
                        bool changed = WriteIfDifferent(
                            Path.Combine(folder, Path.GetFileName(entry.File)),
                            $"{connection.BaseUrl}/movie/{connection.UserName}/{connection.Password}/{movie.StreamId}.{(extension.Length == 0 ? "mp4" : extension)}");

                        // Named after the folder, so the versions of one film share it.
                        string info = Path.Combine(folder, entry.Folder + ".nfo");
                        if (infoFiles.TryAdd(info, 0) && !File.Exists(info))
                        {
                            await NfoWriter.WriteMovieNfoAsync(
                                info,
                                StrmSyncService.SanitizeFileName(movie.Name, provider.CustomTitleRemoveTerms, isMovie: true),
                                null,
                                null,
                                null,
                                null,
                                StrmSyncService.ExtractYear(movie.Name),
                                ct,
                                dateAdded: AddedDateParser.Parse(movie.Added),
                                posterUrl: movie.StreamIcon,
                                imagesOnDemand: true).ConfigureAwait(false);
                        }

                        bool moved = old != null && !ReferenceEquals(old, entry);
                        lock (_stateLock)
                        {
                            entry.Extension = extension;
                            state.Movies[movie.StreamId] = entry;
                            SaveNowAndThen(state, provider.LibraryPath);
                        }

                        if (moved)
                        {
                            superseded.Add(old!);
                        }

                        if (old == null)
                        {
                            progress.MoviesCreated = Interlocked.Increment(ref created);
                        }
                        else if (changed || moved)
                        {
                            progress.MoviesUpdated = Interlocked.Increment(ref updated);
                        }
                        else
                        {
                            Interlocked.Increment(ref unchanged);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        Fail(result, "Movie", movie.StreamId, movie.Name, ex);
                    }
                    finally
                    {
                        progress.IncrementItemsProcessed();
                    }
                }).ConfigureAwait(false);
        }
        finally
        {
            // After all writes, as a new movie may move into the folder an old one leaves. Also
            // after a cancel: the record no longer names these files, so no later run would.
            RemoveSuperseded(superseded, result, entry => RemoveMovieFile(basePath, entry, claimed));
        }

        int removed = RemoveGone(
            "movies",
            provider,
            state.Movies,
            listing,
            result,
            entry => RemoveMovieFile(basePath, entry, claimed),
            (blocked, total) =>
            {
                result.MovieOrphansSkipped += blocked;
                result.MovieOrphansExamined += total;
            },
            cancellationToken);

        result.MoviesCreated += created;
        result.MoviesUpdated += updated;
        result.MoviesSkipped += unchanged;
        result.MoviesDeleted += removed;
        result.FilesDeleted += removed;
    }

    private static void RemoveMovieFile(string basePath, FastSyncEntry entry, HashSet<string> claimed)
    {
        if (!claimed.Contains(MoviePath(entry)))
        {
            DeleteMovie(basePath, entry);
        }
    }

    private async Task PublishSeriesAsync(
        ProviderConfig provider,
        ConnectionInfo connection,
        string basePath,
        FastSyncState state,
        Listing<Series> listing,
        bool loginChanged,
        bool fullCheck,
        SyncResult result,
        CancellationToken cancellationToken)
    {
        result.AddFailedItems(listing.Failures);
        result.AddErrors(listing.Failures.Count);
        if (listing.Skip)
        {
            return;
        }

        progress.SeriesPhase = "Publishing series";
        progress.AddTotalItems(listing.Items.Count);
        var existing = ListTitleFolders(basePath, state.Series.Values.Select(e => e.CategoryFolder));
        var claimed = new HashSet<string>(StrmSyncService.PathClaimComparer);
        var write = new List<(Series Series, FastSyncEntry Entry, FastSyncEntry? Old, bool Reload)>();
        int unchanged = 0;

        foreach (var (id, entry) in state.Series)
        {
            if (!listing.Items.TryGetValue(id, out var listed))
            {
                if (listing.UnreadCategoryIds.Contains(entry.CategoryId))
                {
                    claimed.Add(SeriesPath(entry));
                }

                continue;
            }

            if (!StaysPut(entry, listed.Item.Name, listed.Folder))
            {
                continue;
            }

            claimed.Add(SeriesPath(entry));
            entry.CategoryId = listed.CategoryId;

            // A provider that sends no change date gets its opened series checked again every full
            // sync interval, or new episodes would never be noticed.
            bool reload = !existing.Contains(SeriesPath(entry))
                || listed.Item.LastModified != entry.LastModified
                || (listed.Item.LastModified == null && fullCheck);
            if (!reload && !loginChanged)
            {
                unchanged++;
                progress.IncrementItemsProcessed();
                continue;
            }

            write.Add((listed.Item, entry, entry, reload));
        }

        foreach (var (id, (series, categoryId, folder)) in listing.Items.OrderBy(i => i.Key))
        {
            state.Series.TryGetValue(id, out var old);
            if (old != null && StaysPut(old, series.Name, folder))
            {
                continue;
            }

            string title = TitleFolderName(
                StrmSyncService.SanitizeFileName(series.Name, provider.CustomTitleRemoveTerms),
                StrmSyncService.ExtractYear(series.Name),
                $"Series {id.ToString(CultureInfo.InvariantCulture)}");
            if (!claimed.Add(Path.Combine(folder, title)))
            {
                // Two series of one name, often two languages. Each needs a folder of its own, or
                // their episodes would mix.
                title = $"{title} - {id.ToString(CultureInfo.InvariantCulture)}";
                claimed.Add(Path.Combine(folder, title));
            }

            write.Add((series, new FastSyncEntry { Name = series.Name, CategoryFolder = folder, Folder = title, CategoryId = categoryId }, old, true));
        }

        int created = 0;
        var superseded = new ConcurrentBag<FastSyncEntry>();
        try
        {
            await Parallel.ForEachAsync(
                write,
                new ParallelOptions { MaxDegreeOfParallelism = FileParallelism, CancellationToken = cancellationToken },
                async (item, ct) =>
                {
                    var (series, entry, old, reload) = item;
                    try
                    {
                        string folder = InsideOf(basePath, entry.CategoryFolder, entry.Folder)
                            ?? throw new InvalidOperationException("The folder is outside the library path.");
                        string name = StrmSyncService.SanitizeFileName(series.Name, provider.CustomTitleRemoveTerms);
                        Directory.CreateDirectory(folder);
                        if (loginChanged)
                        {
                            SeriesEpisodeFiles.RewriteLogin(folder, connection);
                        }

                        if (reload)
                        {
                            PendingSeries.Mark(folder, series.SeriesId, name);
                        }

                        string info = Path.Combine(folder, "tvshow.nfo");
                        if (!File.Exists(info))
                        {
                            await NfoWriter.WriteShowNfoAsync(
                                info,
                                name,
                                null,
                                null,
                                ct,
                                plot: series.Plot,
                                genre: series.Genre,
                                director: series.Director,
                                cast: series.Cast,
                                rating: series.Rating,
                                posterUrl: series.Cover,
                                backdropUrl: series.BackdropPaths.FirstOrDefault(),
                                imagesOnDemand: true).ConfigureAwait(false);
                        }

                        lock (_stateLock)
                        {
                            entry.LastModified = series.LastModified;
                            state.Series[series.SeriesId] = entry;
                            SaveNowAndThen(state, provider.LibraryPath);
                        }

                        if (old != null && !ReferenceEquals(old, entry))
                        {
                            superseded.Add(old);
                        }

                        if (old == null)
                        {
                            Interlocked.Increment(ref created);
                        }
                        else
                        {
                            Interlocked.Increment(ref unchanged);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        Fail(result, "Series", series.SeriesId, series.Name, ex);
                    }
                    finally
                    {
                        progress.IncrementItemsProcessed();
                    }
                }).ConfigureAwait(false);
        }
        finally
        {
            RemoveSuperseded(superseded, result, entry => RemoveSeriesFolder(basePath, entry, claimed));
        }

        int removed = RemoveGone(
            "series",
            provider,
            state.Series,
            listing,
            result,
            entry => RemoveSeriesFolder(basePath, entry, claimed),
            (blocked, total) =>
            {
                result.EpisodeOrphansSkipped += blocked;
                result.EpisodeOrphansExamined += total;
            },
            cancellationToken);

        result.SeriesCreated += created;
        result.SeriesSkipped += unchanged;
        result.SeriesDeleted += removed;
        result.FilesDeleted += removed;
    }

    private static void RemoveSeriesFolder(string basePath, FastSyncEntry entry, HashSet<string> claimed)
    {
        if (!claimed.Contains(SeriesPath(entry)) && InsideOf(basePath, entry.CategoryFolder, entry.Folder) is string folder)
        {
            DeleteSeriesFolder(folder);
        }
    }

    private void RemoveSuperseded(ConcurrentBag<FastSyncEntry> superseded, SyncResult result, Action<FastSyncEntry> delete)
    {
        foreach (var entry in superseded)
        {
            try
            {
                delete(entry);
                result.FilesDeleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not remove the earlier copy of {Name}", entry.Name);
            }
        }
    }

    private int RemoveGone<T>(
        string kind,
        ProviderConfig provider,
        Dictionary<int, FastSyncEntry> published,
        Listing<T> listing,
        SyncResult result,
        Action<FastSyncEntry> delete,
        Action<int, int> blocked,
        CancellationToken cancellationToken)
    {
        if (!provider.CleanupOrphans)
        {
            return 0;
        }

        var unwanted = new List<int>();
        var vanished = new List<int>();
        foreach (var (id, entry) in published)
        {
            if (listing.Items.ContainsKey(id))
            {
                continue;
            }

            if (listing.Excluded.Contains(id) || (listing.KnownCategoryIds.Contains(entry.CategoryId) && !listing.SelectedCategoryIds.Contains(entry.CategoryId)))
            {
                // Unticked in the settings. That is a decision, not a provider glitch.
                unwanted.Add(id);
            }
            else if (!listing.UnreadCategoryIds.Contains(entry.CategoryId))
            {
                vanished.Add(id);
            }
        }

        int kept = published.Count - unwanted.Count;
        if (kept > 10 && (double)vanished.Count / kept > provider.OrphanSafetyThreshold)
        {
            logger.LogWarning(
                "Not removing {Count} of {Total} {Kind} the provider no longer lists: more than the {Threshold:P0} safety threshold, so this may be a provider problem",
                vanished.Count,
                kept,
                kind,
                provider.OrphanSafetyThreshold);
            blocked(vanished.Count, kept);
            result.OrphanCleanupBlockedByThreshold = true;
            result.OrphanSafetyThresholdApplied = provider.OrphanSafetyThreshold;
            vanished.Clear();
        }

        int removed = 0;
        foreach (int id in unwanted.Concat(vanished))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = published[id];
            try
            {
                delete(entry);
                published.Remove(id);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Fail(result, kind, id, entry.Name, ex);
            }
        }

        return removed;
    }

    private void Fail(SyncResult result, string kind, int id, string name, Exception ex)
    {
        logger.LogWarning(ex, "Fast sync could not process {Kind} {Name}", kind, name);
        result.AddErrors(1);
        result.AddFailedItem(new FailedItem { ItemType = kind, ItemId = id, Name = name, ErrorMessage = ex.Message });
    }

    // Called with the state lock held.
    private void SaveNowAndThen(FastSyncState state, string libraryPath)
    {
        if (DateTime.UtcNow - _lastSave < SaveInterval)
        {
            return;
        }

        state.Save(libraryPath);
        _lastSave = DateTime.UtcNow;
    }

    private sealed class Listing<T>
    {
        public Dictionary<int, (T Item, int CategoryId, string Folder)> Items { get; } = new();

        public Dictionary<int, string> FolderByCategory { get; } = new();

        public HashSet<int> KnownCategoryIds { get; } = new();

        public HashSet<int> SelectedCategoryIds { get; } = new();

        public HashSet<int> UnreadCategoryIds { get; } = new();

        public HashSet<int> Excluded { get; } = new();

        public ConcurrentBag<FailedItem> Failures { get; } = new();

        public bool Complete { get; set; } = true;

        public bool Skip { get; set; }
    }
}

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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Client;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Fetches the episodes of a series published by fast sync when someone opens it. Nothing here
/// runs on its own.
/// </summary>
/// <param name="client">The Xtream API client.</param>
/// <param name="fileSystem">Jellyfin's file system.</param>
/// <param name="libraryManager">Jellyfin's library manager.</param>
/// <param name="libraryMonitor">Jellyfin's file monitor.</param>
/// <param name="logger">The logger.</param>
public sealed class SeriesEpisodeLoader(
    IXtreamClient client,
    IFileSystem fileSystem,
    ILibraryManager libraryManager,
    ILibraryMonitor libraryMonitor,
    ILogger<SeriesEpisodeLoader> logger) : IDisposable
{
    // An open page retries on its own in some apps; a provider that just failed is left alone.
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

    // Someone is waiting for the page, so the long catalogue timeout does not apply.
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<Guid, Lazy<Task>> _running = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _failed = new();
    private readonly SemaphoreSlim _slots = new(4, 4);

    /// <summary>
    /// Loads the episodes of a series when they are still to be fetched. Everyone who asks while
    /// a load runs waits for that one, and it goes on when they leave the page.
    /// </summary>
    /// <param name="series">The series.</param>
    /// <returns>A task that ends when the episodes are in the library, or the load failed. Null when there is nothing to do.</returns>
    public Task? LoadIfPending(Series series)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (_running.TryGetValue(series.Id, out var current))
        {
            return current.Value;
        }

        if (string.IsNullOrEmpty(series.Path)
            || !PendingSeries.IsMarked(series.Path)
            || (_failed.TryGetValue(series.Id, out var failedAt) && DateTime.UtcNow - failedAt < RetryAfter)
            || FindProvider(series.Path) is not { } provider)
        {
            return null;
        }

        return _running.GetOrAdd(series.Id, _ => new Lazy<Task>(() => Task.Run(() => LoadAsync(series, provider)))).Value;
    }

    /// <inheritdoc />
    public void Dispose() => _slots.Dispose();

    /// <summary>
    /// Finds the fast sync provider whose library holds a path.
    /// </summary>
    /// <param name="itemPath">The path of a series, episode or movie.</param>
    /// <returns>The provider, or null.</returns>
    internal static ProviderConfig? FindProvider(string itemPath)
    {
        string path = Path.GetFullPath(itemPath);
        return Plugin.Instance.Configuration.Providers.FirstOrDefault(p =>
            p.IsEnabled
            && p.FastSync
            && p.EffectiveLibraryPath.Length > 0
            && path.StartsWith(Path.GetFullPath(p.EffectiveLibraryPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StrmSyncService.PathClaimComparison));
    }

    // Jellyfin names a new episode after its file, and the refresh above only fills in what is
    // empty, so the title in the info file would not show before the next library scan. A name that
    // is no longer the file's was set by someone and stays.
    private async Task SetTitlesAsync(Series series)
    {
        var renamed = new List<BaseItem>();
        foreach (var episode in series.GetRecursiveChildren(i => i is Episode))
        {
            if (string.Equals(episode.Name, Path.GetFileNameWithoutExtension(episode.Path), StringComparison.Ordinal))
            {
                episode.Name = SeriesEpisodeFiles.EpisodeTitle(episode.Path, episode.IndexNumber ?? 0);
                renamed.Add(episode);
            }
        }

        if (renamed.Count > 0)
        {
            await libraryManager.UpdateItemsAsync(renamed, series, ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task LoadAsync(Series series, ProviderConfig provider)
    {
        await _slots.WaitAsync().ConfigureAwait(false);
        try
        {
            if (PendingSeries.Read(series.Path) is not { } pending)
            {
                return;
            }

            var stopwatch = Stopwatch.StartNew();
            client.RequestDelayMs = provider.RequestDelayMs;
            client.MaxRetries = Math.Min(provider.MaxRetries, 1);
            client.RetryDelayMs = Math.Min(provider.RetryDelayMs, 1000);
            client.Timeout = RequestTimeout;
            var info = await client.GetSeriesStreamsBySeriesAsync(
                new ConnectionInfo(provider.BaseUrl, provider.Username, provider.Password),
                pending.Series.SeriesId,
                CancellationToken.None).ConfigureAwait(false);
            long fetched = stopwatch.ElapsedMilliseconds;
            if (info.Episodes == null || info.Episodes.Values.All(e => e.Count == 0))
            {
                // Also how an overloaded provider answers, so what is there stays.
                logger.LogWarning("The provider listed no episodes for series {SeriesName}", series.Name);
                _failed[series.Id] = DateTime.UtcNow;
                return;
            }

            int count;
            libraryMonitor.ReportFileSystemChangeBeginning(series.Path);
            try
            {
                count = await SeriesEpisodeFiles.WriteAsync(series.Path, pending.Series.Name, info, provider, CancellationToken.None).ConfigureAwait(false);

                // Reads the info files but asks no online service: the page is waiting. The next
                // library scan adds whatever the library's own settings ask for.
                var options = new MetadataRefreshOptions(new DirectoryService(fileSystem))
                {
                    MetadataRefreshMode = MetadataRefreshMode.ValidationOnly,
                    ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
                };
                await series.ValidateChildren(new Progress<double>(), options, recursive: true, cancellationToken: CancellationToken.None).ConfigureAwait(false);
                await SetTitlesAsync(series).ConfigureAwait(false);
            }
            finally
            {
                libraryMonitor.ReportFileSystemChangeComplete(series.Path, false);
            }

            PendingSeries.Clear(series.Path, pending.WrittenUtc);
            _failed.TryRemove(series.Id, out _);
            logger.LogInformation(
                "Loaded {Count} episodes of {SeriesName} in {TotalMs} ms (provider {ProviderMs} ms)",
                count,
                series.Name,
                stopwatch.ElapsedMilliseconds,
                fetched);
        }
#pragma warning disable CA1031 // Whatever went wrong, the page must still open with what is there.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.LogWarning(ex, "Could not load the episodes of {SeriesName}; opening it again later retries", series.Name);
            _failed[series.Id] = DateTime.UtcNow;
        }
        finally
        {
            _slots.Release();
            _running.TryRemove(series.Id, out _);
        }
    }
}

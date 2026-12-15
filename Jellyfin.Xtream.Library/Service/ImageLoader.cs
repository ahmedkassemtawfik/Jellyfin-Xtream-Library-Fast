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
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Fetches the posters of titles published by fast sync when an app shows them. Jellyfin downloads
/// every image an info file names while it scans, one title after another, which for tens of
/// thousands of titles takes hours. The info files therefore name them in elements Jellyfin skips.
/// </summary>
/// <param name="providerManager">Jellyfin's provider manager, which saves images.</param>
/// <param name="logger">The logger.</param>
public sealed partial class ImageLoader(IProviderManager providerManager, ILogger<ImageLoader> logger) : IDisposable
{
    // The app replaces it by itself: once an image is saved, Jellyfin sends that image's own tag.
    private const string PendingTag = "xtream-pending";

    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<(Guid Item, ImageType Type), Lazy<Task>> _running = new();
    private readonly ConcurrentDictionary<(Guid Item, ImageType Type), DateTime> _failed = new();
    private readonly ConcurrentDictionary<Guid, (bool Poster, bool Backdrop)> _known = new();
    private readonly SemaphoreSlim _slots = new(8, 8);

    /// <inheritdoc />
    public void Dispose() => _slots.Dispose();

    /// <summary>
    /// The info file element that names a poster.
    /// </summary>
    /// <param name="escapedUrl">The address, escaped for XML.</param>
    /// <returns>The element.</returns>
    internal static string PosterElement(string escapedUrl) => $"<xtreamposter>{escapedUrl}</xtreamposter>";

    /// <summary>
    /// The info file element that names a backdrop.
    /// </summary>
    /// <param name="escapedUrl">The address, escaped for XML.</param>
    /// <returns>The element.</returns>
    internal static string BackdropElement(string escapedUrl) => $"<xtreambackdrop>{escapedUrl}</xtreambackdrop>";

    /// <summary>
    /// Changes info files that make Jellyfin download their images during the scan. Their dates
    /// stay, so titles Jellyfin already has are not read again.
    /// </summary>
    /// <param name="libraryPath">The provider's library folder.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal static void ConvertInfoFiles(string libraryPath, CancellationToken cancellationToken)
    {
        Parallel.ForEach(
            Directory.EnumerateFiles(libraryPath, "*.nfo", SearchOption.AllDirectories),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
            path =>
            {
                string before = File.ReadAllText(path);
                string after = ThumbPattern().Replace(before, m => PosterElement(m.Groups[1].Value));
                after = FanartPattern().Replace(after, m => BackdropElement(m.Groups[1].Value));
                if (!string.Equals(before, after, StringComparison.Ordinal))
                {
                    DateTime written = File.GetLastWriteTimeUtc(path);
                    File.WriteAllText(path, after);
                    File.SetLastWriteTimeUtc(path, written);
                }
            });
    }

    /// <summary>
    /// Reads the address of an image from a title's info file.
    /// </summary>
    /// <param name="item">The title.</param>
    /// <param name="type">The kind of image.</param>
    /// <returns>The address, or null.</returns>
    internal static string? FindUrl(BaseItem item, ImageType type)
    {
        string? folder = Path.GetDirectoryName(item.Path);
        string? info = item switch
        {
            Series => Path.Combine(item.Path, "tvshow.nfo"),
            Episode => Path.ChangeExtension(item.Path, ".nfo"),
            Movie when folder != null => Path.Combine(folder, Path.GetFileName(folder) + ".nfo"),
            _ => null,
        };
        var pattern = type switch
        {
            ImageType.Primary => PosterPattern(),
            ImageType.Backdrop => BackdropPattern(),
            _ => null,
        };
        if (info == null || pattern == null || !File.Exists(info))
        {
            return null;
        }

        try
        {
            string? url = pattern.Match(File.ReadAllText(info)) is { Success: true } match ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
            return NfoWriter.IsWebImageUrl(url) ? url : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Mentions the images of a title that can still be fetched.
    /// </summary>
    /// <param name="dto">What Jellyfin is about to send.</param>
    /// <param name="item">The title.</param>
    internal void Announce(BaseItemDto dto, BaseItem item)
    {
        bool needsPoster = !item.HasImage(ImageType.Primary) && !FailedLately(item.Id, ImageType.Primary);
        bool needsBackdrop = item is Series && !item.HasImage(ImageType.Backdrop) && !FailedLately(item.Id, ImageType.Backdrop);
        if ((!needsPoster && !needsBackdrop) || SeriesEpisodeLoader.FindProvider(item.Path) == null)
        {
            return;
        }

        var (poster, backdrop) = _known.GetOrAdd(item.Id, _ => (FindUrl(item, ImageType.Primary) != null, FindUrl(item, ImageType.Backdrop) != null));
        if (needsPoster && poster)
        {
            dto.ImageTags ??= new Dictionary<ImageType, string>();
            dto.ImageTags[ImageType.Primary] = PendingTag;
        }

        if (needsBackdrop && backdrop)
        {
            dto.BackdropImageTags = [PendingTag];
        }
    }

    /// <summary>
    /// Fetches an image the title does not have yet. Everyone who asks meanwhile waits for the
    /// same download.
    /// </summary>
    /// <param name="item">The title.</param>
    /// <param name="type">The kind of image.</param>
    /// <returns>A task that ends when the image is there or could not be fetched. Null when there is nothing to do.</returns>
    internal Task? LoadIfMissing(BaseItem item, ImageType type)
    {
        if (item.HasImage(type)
            || string.IsNullOrEmpty(item.Path)
            || FailedLately(item.Id, type)
            || SeriesEpisodeLoader.FindProvider(item.Path) == null
            || FindUrl(item, type) is not string url)
        {
            return null;
        }

        return _running.GetOrAdd((item.Id, type), _ => new Lazy<Task>(() => Task.Run(() => LoadAsync(item, type, url)))).Value;
    }

    private bool FailedLately(Guid id, ImageType type)
        => _failed.TryGetValue((id, type), out var at) && DateTime.UtcNow - at < RetryAfter;

    private async Task LoadAsync(BaseItem item, ImageType type, string url)
    {
        await _slots.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!item.HasImage(type))
            {
                await providerManager.SaveImage(item, url, type, null, CancellationToken.None).ConfigureAwait(false);
                await item.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, CancellationToken.None).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // A poster that cannot be fetched must not break the page.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.LogDebug(ex, "Could not fetch the {Type} image of {Name}", type, item.Name);
            _failed[(item.Id, type)] = DateTime.UtcNow;
        }
        finally
        {
            _slots.Release();
            _running.TryRemove((item.Id, type), out _);
        }
    }

    [GeneratedRegex("<thumb aspect=\"poster\">(https?://[^<]+)</thumb>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ThumbPattern();

    [GeneratedRegex("<fanart>\\s*<thumb>(https?://[^<]+)</thumb>\\s*</fanart>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FanartPattern();

    [GeneratedRegex("<xtreamposter>([^<]+)</xtreamposter>", RegexOptions.CultureInvariant)]
    private static partial Regex PosterPattern();

    [GeneratedRegex("<xtreambackdrop>([^<]+)</xtreambackdrop>", RegexOptions.CultureInvariant)]
    private static partial Regex BackdropPattern();
}

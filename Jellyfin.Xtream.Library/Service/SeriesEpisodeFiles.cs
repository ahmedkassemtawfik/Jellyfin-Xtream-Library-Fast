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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// The episode files of a series published by fast sync.
/// </summary>
internal static partial class SeriesEpisodeFiles
{
    /// <summary>
    /// Points the episode files already loaded at a new address or login.
    /// </summary>
    /// <param name="folder">The series folder.</param>
    /// <param name="connection">The connection to use from now on.</param>
    internal static void RewriteLogin(string folder, ConnectionInfo connection)
    {
        foreach (var path in Directory.EnumerateFiles(folder, "*.strm", SearchOption.AllDirectories).ToList())
        {
            string url = File.ReadAllText(path).Trim();
            if (EpisodeIdInUrl(url) != null)
            {
                FastCatalogSync.WriteIfDifferent(path, $"{connection.BaseUrl}/series/{connection.UserName}/{connection.Password}/{url[(url.LastIndexOf('/') + 1)..]}");
            }
        }
    }

    /// <summary>
    /// Makes the files of a series match the provider's episode list. An episode that already has a
    /// file keeps it whatever its title is now, so its watched state in Jellyfin survives.
    /// </summary>
    /// <param name="folder">The series folder.</param>
    /// <param name="name">The cleaned series name.</param>
    /// <param name="info">The provider's answer, with at least one episode.</param>
    /// <param name="provider">The provider.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of episodes.</returns>
    internal static async Task<int> WriteAsync(string folder, string name, SeriesStreamInfo info, ProviderConfig provider, CancellationToken cancellationToken)
    {
        var connection = new ConnectionInfo(provider.BaseUrl, provider.Username, provider.Password);
        var episodes = info.Episodes!
            .SelectMany(season => season.Value.Select(episode => (Season: season.Key, Episode: episode)))
            .Where(e => e.Episode.EpisodeId > 0)
            .DistinctBy(e => e.Episode.EpisodeId)
            .ToList();
        if (episodes.Count == 0)
        {
            return 0;
        }

        // Files on disk by the episode they play, and those whose episode is gone by number: a
        // re-uploaded episode comes back under a new id.
        var listedIds = episodes.Select(e => e.Episode.EpisodeId).ToHashSet();
        var byId = new Dictionary<int, string>();
        var byNumber = new Dictionary<(int Season, int Episode), string>();
        var obsolete = new HashSet<string>(StrmSyncService.PathClaimComparer);
        foreach (var path in Directory.EnumerateFiles(folder, "*.strm", SearchOption.AllDirectories))
        {
            int? id = EpisodeIdInUrl(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
            if (id is not int known)
            {
                // Not one of ours.
                continue;
            }

            obsolete.Add(path);
            if (listedIds.Contains(known))
            {
                byId.TryAdd(known, path);
            }
            else if (NumberPattern().Match(Path.GetFileName(path)) is { Success: true } match)
            {
                byNumber.TryAdd((Number(match, 1), Number(match, 2)), path);
            }
        }

        var claimed = new HashSet<string>(byId.Values, StrmSyncService.PathClaimComparer);
        foreach (var (season, episode) in episodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fileName = StrmSyncService.BuildEpisodeFileName(name, season, episode, provider.CustomTitleRemoveTerms, provider.RegexRemovalPatterns);
            if (!byId.TryGetValue(episode.EpisodeId, out var path))
            {
                if (!byNumber.Remove((season, episode.EpisodeNum), out path))
                {
                    path = Path.Combine(folder, $"Season {season.ToString(CultureInfo.InvariantCulture)}", fileName);
                }

                if (!claimed.Add(path))
                {
                    path = Path.Combine(Path.GetDirectoryName(path)!, StrmSyncService.AlternativeFileName(fileName, episode.EpisodeId));
                    claimed.Add(path);
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string extension = string.IsNullOrEmpty(episode.ContainerExtension) ? "mkv" : episode.ContainerExtension;
            FastCatalogSync.WriteIfDifferent(path, $"{connection.BaseUrl}/series/{connection.UserName}/{connection.Password}/{episode.EpisodeId}.{extension}");
            obsolete.Remove(path);

            string nfo = Path.ChangeExtension(path, ".nfo");
            if (!File.Exists(nfo))
            {
                await NfoWriter.WriteEpisodeNfoAsync(
                    nfo,
                    episode.Info?.Video,
                    episode.Info?.Audio,
                    episode.Info?.DurationSecs,
                    cancellationToken,
                    plot: episode.Info?.Plot,
                    premiered: episode.Info?.ReleaseDate,
                    rating: episode.Info?.Rating,
                    dateAdded: episode.Added,
                    thumbUrl: episode.Info?.MovieImage,
                    title: EpisodeTitle(fileName, episode.EpisodeNum),
                    imagesOnDemand: true).ConfigureAwait(false);
            }
        }

        foreach (var path in obsolete)
        {
            File.Delete(path);
            StrmSyncService.DeleteEpisodeSidecars(path);
            FastCatalogSync.DeleteIfEmpty(Path.GetDirectoryName(path)!);
        }

        return episodes.Count;
    }

    /// <summary>
    /// The episode title within a file name such as "Show - S01E02 - Title.strm". Without one,
    /// Jellyfin would show the whole file name.
    /// </summary>
    /// <param name="fileName">The episode's file name.</param>
    /// <param name="episodeNumber">The episode number, for an episode without a title.</param>
    /// <returns>The title to show.</returns>
    internal static string EpisodeTitle(string fileName, int episodeNumber)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        var match = NumberPattern().Match(stem);
        string title = match.Success ? stem[(match.Index + match.Length)..].Trim(' ', '-') : string.Empty;
        return title.Length > 0 ? title : $"Episode {episodeNumber.ToString(CultureInfo.InvariantCulture)}";
    }

    // The id in ".../series/user/pass/123.mkv". Null for anything the plugin did not write.
    private static int? EpisodeIdInUrl(string url)
    {
        url = url.Trim();
        if (!url.Contains("/series/", StringComparison.Ordinal))
        {
            return null;
        }

        string last = url[(url.LastIndexOf('/') + 1)..];
        int dot = last.IndexOf('.', StringComparison.Ordinal);
        return int.TryParse(dot > 0 ? last[..dot] : last, NumberStyles.None, CultureInfo.InvariantCulture, out int id) ? id : null;
    }

    private static int Number(Match match, int group) => int.Parse(match.Groups[group].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\bS(\d{2,5})E(\d{2,6})\b", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();
}

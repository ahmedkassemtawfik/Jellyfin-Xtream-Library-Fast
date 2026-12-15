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
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// The marker in a series folder that says its episodes still have to be fetched: the series was
/// never opened, or the provider changed it since. Jellyfin skips names starting with a dot.
/// </summary>
/// <param name="SeriesId">The provider's series id.</param>
/// <param name="Name">The cleaned series name episode files are named after.</param>
internal sealed record PendingSeries(int SeriesId, string Name)
{
    /// <summary>
    /// Name of the marker file.
    /// </summary>
    internal const string FileName = ".xtream-episodes.json";

    /// <summary>
    /// Marks a series folder.
    /// </summary>
    /// <param name="folder">The series folder.</param>
    /// <param name="seriesId">The provider's series id.</param>
    /// <param name="name">The cleaned series name.</param>
    internal static void Mark(string folder, int seriesId, string name)
        => File.WriteAllText(Path.Combine(folder, FileName), JsonSerializer.Serialize(new PendingSeries(seriesId, name)));

    /// <summary>
    /// Whether a series folder is marked.
    /// </summary>
    /// <param name="folder">The series folder.</param>
    /// <returns>True when its episodes have to be fetched.</returns>
    internal static bool IsMarked(string folder) => File.Exists(Path.Combine(folder, FileName));

    /// <summary>
    /// Whether a series was never opened, so nothing is known about its episodes.
    /// </summary>
    /// <param name="folder">The series folder.</param>
    /// <returns>True when it is marked and holds no season.</returns>
    internal static bool IsUnopened(string folder)
        => IsMarked(folder) && !Directory.EnumerateDirectories(folder).Any();

    /// <summary>
    /// Reads the marker.
    /// </summary>
    /// <param name="folder">The series folder.</param>
    /// <returns>The marker and when it was written, or null when there is none or it is unreadable.</returns>
    internal static (PendingSeries Series, DateTime WrittenUtc)? Read(string folder)
    {
        string path = Path.Combine(folder, FileName);
        try
        {
            DateTime written = File.GetLastWriteTimeUtc(path);
            return JsonSerializer.Deserialize<PendingSeries>(File.ReadAllText(path)) is { SeriesId: > 0 } series ? (series, written) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Removes the marker, unless a sync marked the series again while its episodes were loading.
    /// </summary>
    /// <param name="folder">The series folder.</param>
    /// <param name="writtenUtc">When the marker that was acted on was written.</param>
    internal static void Clear(string folder, DateTime writtenUtc)
    {
        string path = Path.Combine(folder, FileName);
        if (File.GetLastWriteTimeUtc(path) == writtenUtc)
        {
            File.Delete(path);
        }
    }
}

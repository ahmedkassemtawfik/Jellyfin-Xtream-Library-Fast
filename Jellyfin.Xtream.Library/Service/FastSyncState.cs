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
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Xtream.Library.Client;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// What fast sync has published, kept next to the files it describes so the two share one fate:
/// a library folder that is deleted or restored takes its record with it. It holds no credentials.
/// </summary>
internal sealed class FastSyncState
{
    /// <summary>
    /// Name of the state file inside the library folder. Jellyfin skips names starting with a dot.
    /// </summary>
    internal const string FileName = ".xtream-fast-sync.json";

    /// <summary>
    /// The format of the info files written now.
    /// </summary>
    internal const int CurrentInfoVersion = 2;

    /// <summary>
    /// Gets or sets a hash of the address and login the STRM files were written with.
    /// </summary>
    public string LoginHash { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the format of the info files. Below <see cref="CurrentInfoVersion"/> they still
    /// name their images in a way that makes Jellyfin download them all during the scan.
    /// </summary>
    public int InfoVersion { get; set; }

    /// <summary>
    /// Gets or sets when every published file was last checked on disk.
    /// </summary>
    public DateTime LastFullCheckUtc { get; set; }

    /// <summary>
    /// Gets or sets the published movies by stream id.
    /// </summary>
    public Dictionary<int, FastSyncEntry> Movies { get; set; } = new();

    /// <summary>
    /// Gets or sets the published series by series id.
    /// </summary>
    public Dictionary<int, FastSyncEntry> Series { get; set; } = new();

    /// <summary>
    /// Gets or sets the folder each movie category was given. Kept when the provider renames the
    /// category, because moving its titles would make Jellyfin see them all as new.
    /// </summary>
    public Dictionary<int, string> MovieCategoryFolders { get; set; } = new();

    /// <summary>
    /// Gets or sets the folder each series category was given.
    /// </summary>
    public Dictionary<int, string> SeriesCategoryFolders { get; set; } = new();

    /// <summary>
    /// Reads the state of a library folder.
    /// </summary>
    /// <param name="libraryPath">The provider's library folder.</param>
    /// <returns>The state, or null when there is none.</returns>
    /// <exception cref="InvalidOperationException">The file is there but cannot be read.</exception>
    internal static FastSyncState? Load(string libraryPath)
    {
        string path = Path.Combine(libraryPath, FileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<FastSyncState>(stream)
                ?? throw new JsonException("The file is empty.");
        }
        catch (JsonException ex)
        {
            // Starting over would publish everything a second time beside what is there.
            throw new InvalidOperationException($"The fast sync record {path} is damaged. Choose a new, empty library path for this provider.", ex);
        }
    }

    /// <summary>
    /// Hashes the parts of the connection every STRM URL carries.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <returns>The hash.</returns>
    internal static string HashLogin(ConnectionInfo connection)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{connection.BaseUrl}\n{connection.UserName}\n{connection.Password}")));

    /// <summary>
    /// Writes the state, replacing the old file only once the new one is complete.
    /// </summary>
    /// <param name="libraryPath">The provider's library folder.</param>
    internal void Save(string libraryPath)
    {
        string path = Path.Combine(libraryPath, FileName);
        string temporary = path + ".tmp";
        using (var stream = File.Create(temporary))
        {
            JsonSerializer.Serialize(stream, this);
        }

        File.Move(temporary, path, overwrite: true);
    }
}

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

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// One title fast sync published.
/// </summary>
internal sealed class FastSyncEntry
{
    /// <summary>
    /// Gets or sets the provider's name for the title, which its folder was named after.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the category folder, relative to Movies or Series. Empty is the root.
    /// </summary>
    public string CategoryFolder { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the title's own folder name.
    /// </summary>
    public string Folder { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the STRM file name of a movie. Empty for a series.
    /// </summary>
    public string File { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the container of a movie stream.
    /// </summary>
    public string Extension { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the category the title was placed by.
    /// </summary>
    public int CategoryId { get; set; }

    /// <summary>
    /// Gets or sets when the provider last changed a series.
    /// </summary>
    public DateTime? LastModified { get; set; }
}

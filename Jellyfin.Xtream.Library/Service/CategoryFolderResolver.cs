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
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Resolvers;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Tells Jellyfin that the category folders of fast sync are plain folders. On its own it takes
/// every folder directly inside a Shows library for a series, so a library on the Series folder
/// would list the categories as series. Jellyfin finds this class by itself.
/// </summary>
public class CategoryFolderResolver : IItemResolver
{
    /// <inheritdoc />
    public ResolverPriority Priority => ResolverPriority.Plugin;

    /// <inheritdoc />
    public BaseItem? ResolvePath(ItemResolveArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.IsDirectory
            && args.Parent is not (Series or Season)
            && IsCategoryFolder(args.Path, Plugin.Instance.Configuration.Providers)
            ? new Folder()
            : null;
    }

    /// <summary>
    /// Whether a folder holds series of fast sync instead of being one. Fast sync gives every
    /// series an info file, so a folder without one is a category.
    /// </summary>
    /// <param name="path">The folder.</param>
    /// <param name="providers">The configured providers.</param>
    /// <returns>True for a category folder.</returns>
    internal static bool IsCategoryFolder(string path, IEnumerable<ProviderConfig> providers)
        => providers.Any(p =>
                p.FastSync
                && p.EffectiveLibraryPath.Length > 0
                && path.StartsWith(Path.GetFullPath(Path.Combine(p.EffectiveLibraryPath, "Series")) + Path.DirectorySeparatorChar, StrmSyncService.PathClaimComparison))
            && !File.Exists(Path.Combine(path, "tvshow.nfo"));
}

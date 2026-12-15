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
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Xtream.Library.Api;

/// <summary>
/// Holds back Jellyfin's answer to "which seasons or episodes does this series have" until the
/// episodes of a series published by fast sync were fetched. Only requests for one named series
/// count, so browsing and searching never start a load. It also keeps a series nobody opened from
/// showing as watched, and fetches posters when an app asks for them.
/// </summary>
/// <param name="libraryManager">The library manager.</param>
/// <param name="loader">The episode loader.</param>
/// <param name="images">The image loader.</param>
public sealed class OpenSeriesFilter(ILibraryManager libraryManager, SeriesEpisodeLoader loader, ImageLoader images) : IAsyncActionFilter
{
    // Apps give up on a request after a while. The load goes on, so opening the series again
    // shows the episodes.
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(25);

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        string? action = context.RouteData.Values["action"] as string;
        if (action is "GetItemImage" or "GetItemImageByIndex" or "GetItemImage2"
            && HttpMethods.IsGet(context.HttpContext.Request.Method)
            && context.ActionArguments.TryGetValue("itemId", out var itemId)
            && itemId is Guid imageOwner
            && context.ActionArguments.TryGetValue("imageType", out var type)
            && type is ImageType imageType
            && libraryManager.GetItemById(imageOwner) is BaseItem owner
            && images.LoadIfMissing(owner, imageType) is Task download)
        {
            await Task.WhenAny(download, Task.Delay(MaxWait, context.HttpContext.RequestAborted)).ConfigureAwait(false);
        }

        if (SeriesArgument(action) is string argument
            && HttpMethods.IsGet(context.HttpContext.Request.Method)
            && context.HttpContext.User.Identity?.IsAuthenticated == true
            && context.ActionArguments.TryGetValue(argument, out var value)
            && value is Guid id
            && id != Guid.Empty
            && libraryManager.GetItemById(id) is Series series
            && loader.LoadIfPending(series) is Task load)
        {
            await Task.WhenAny(load, Task.Delay(MaxWait, context.HttpContext.RequestAborted)).ConfigureAwait(false);
        }

        var executed = await next().ConfigureAwait(false);
        if (executed.Result is ObjectResult result)
        {
            Complete(result.Value);
        }
    }

    /// <summary>
    /// Takes the watched tick off series nobody opened yet, as Jellyfin counts a series without
    /// episodes as watched, and announces posters that were not fetched yet, as apps only ask for
    /// an image the answer mentions.
    /// </summary>
    /// <param name="answer">What Jellyfin is about to send.</param>
    internal void Complete(object? answer)
    {
        IEnumerable<BaseItemDto> items = answer switch
        {
            QueryResult<BaseItemDto> page => page.Items,
            IEnumerable<BaseItemDto> list => list,
            BaseItemDto item => [item],
            _ => [],
        };

        foreach (var item in items)
        {
            if (item?.Type is not (BaseItemKind.Movie or BaseItemKind.Series or BaseItemKind.Episode)
                || libraryManager.GetItemById(item.Id) is not { Path.Length: > 0 } entity)
            {
                continue;
            }

            images.Announce(item, entity);
            if (item is { Type: BaseItemKind.Series, UserData: { Played: true } userData } && PendingSeries.IsUnopened(entity.Path))
            {
                userData.Played = false;
                userData.PlayedPercentage = null;
                userData.UnplayedItemCount = null;
            }
        }
    }

    /// <summary>
    /// The argument that names the series, for the Jellyfin actions that list what is in one.
    /// </summary>
    /// <param name="action">The action's name.</param>
    /// <returns>The argument's name, or null for any other action.</returns>
    internal static string? SeriesArgument(string? action) => action switch
    {
        "GetSeasons" or "GetEpisodes" or "GetNextUp" => "seriesId",
        "GetItems" or "GetItemsByUserIdLegacy" => "parentId",
        _ => null,
    };
}

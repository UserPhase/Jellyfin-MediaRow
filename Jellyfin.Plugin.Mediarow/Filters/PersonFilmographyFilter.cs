using System.Globalization;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediarow.Extensions;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mediarow.Filters;

/// <summary>
/// Intercepts <c>GET /Users/{userId}/Items?personIds=...</c> (and <c>GET /Items?personIds=...</c>) to merge
/// TMDB combined movie and TV show filmographies for both virtual and native <see cref="BaseItemKind.Person"/>
/// entities, deduplicating against saved local library items without writing .strm files to disk.
/// </summary>
public sealed class PersonFilmographyFilter : IAsyncActionFilter, IOrderedFilter
{
    private static readonly TimeSpan FilmographyWaitLimit = TimeSpan.FromSeconds(8);

    private readonly DynamicItemCache _itemCache;
    private readonly ILibraryManager _libraryManager;
    private readonly PersonFilmographyService _filmographyService;
    private readonly VirtualResumeTracker _virtualResumeTracker;
    private readonly UserPermissionGuard _guard;
    private readonly ILogger<PersonFilmographyFilter> _logger;
    private readonly IDtoService? _dtoService;
    private readonly IUserManager? _userManager;

    public PersonFilmographyFilter(
        DynamicItemCache itemCache,
        ILibraryManager libraryManager,
        PersonFilmographyService filmographyService,
        VirtualResumeTracker virtualResumeTracker,
        UserPermissionGuard guard,
        ILogger<PersonFilmographyFilter> logger,
        IDtoService? dtoService = null,
        IUserManager? userManager = null)
    {
        _itemCache = itemCache;
        _libraryManager = libraryManager;
        _filmographyService = filmographyService;
        _virtualResumeTracker = virtualResumeTracker;
        _guard = guard;
        _logger = logger;
        _dtoService = dtoService;
        _userManager = userManager;
    }

    public int Order => 1;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (MediarowPlugin.Instance?.Configuration is { Enabled: false })
        {
            await next().ConfigureAwait(false);
            return;
        }

        var descriptor = context.ActionDescriptor as ControllerActionDescriptor;
        if (!string.Equals(descriptor?.ControllerName, "Items", StringComparison.OrdinalIgnoreCase) ||
            descriptor?.ActionName is not ("GetItems" or "GetItemsByUserIdLegacy"))
        {
            await next().ConfigureAwait(false);
            return;
        }

        if (!TryGetPersonIds(context.ActionArguments, out var personIds) || personIds.Length == 0)
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Do not interfere with search queries or queries scoped to a specific real folder.
        if ((context.ActionArguments.TryGetValue("searchTerm", out var searchObj) &&
             searchObj is string searchTerm && !string.IsNullOrWhiteSpace(searchTerm)) ||
            (context.ActionArguments.TryGetValue("parentId", out var parentObj) &&
             parentObj is Guid parentId && parentId != Guid.Empty))
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Check whether any requested personId refers to a virtual Person in Mediarow's cache.
        var virtualPersons = new List<BaseItemDto>();
        var nativePersons = new List<BaseItem>();
        foreach (var pid in personIds)
        {
            var native = _libraryManager.GetItemById(pid);
            if (native != null)
            {
                nativePersons.Add(native);
                continue;
            }

            var cached = _itemCache.GetItem(pid);
            if (cached != null && cached.Type == BaseItemKind.Person && SearchResultFactory.IsDynamicItem(cached))
            {
                virtualPersons.Add(cached);
            }
        }

        bool hasVirtualPerson = virtualPersons.Count > 0;
        bool isVirtualOnly = hasVirtualPerson && nativePersons.Count == 0;

        Guid requestedUserId = context.ActionArguments.TryGetValue("userId", out var userIdObj) && userIdObj is Guid parsedUserId
            ? parsedUserId
            : Guid.Empty;
        UserAccessResult access = _guard.Resolve(context.HttpContext.User, requestedUserId);
        if (!access.Succeeded)
        {
            if (hasVirtualPerson)
            {
                context.Result = access.Failure == UserAccessFailure.Unauthenticated
                    ? new UnauthorizedResult()
                    : new ForbidResult();
                return;
            }

            await next().ConfigureAwait(false);
            return;
        }

        UserSessionContext session = access.Context!;

        foreach (var virtualPerson in virtualPersons)
        {
            if (!_guard.CanView(session, virtualPerson))
            {
                context.Result = new NotFoundResult();
                return;
            }
        }

        // Personal-only filters (favorites, played, resumable) cannot match unpersisted virtual credits.
        if (HasPersonalOnlyFilter(context.ActionArguments))
        {
            if (isVirtualOnly)
            {
                context.Result = EmptyResult(GetStartIndex(context.ActionArguments));
                return;
            }

            await next().ConfigureAwait(false);
            return;
        }

        var requestedTypes = context.GetRequestedItemTypes();
        if (!session.Rules.CanBrowseVirtualMovies)
        {
            requestedTypes.Remove(BaseItemKind.Movie);
        }

        if (!session.Rules.CanBrowseVirtualSeries && !session.Rules.CanBrowseVirtualAnime)
        {
            requestedTypes.Remove(BaseItemKind.Series);
        }

        if (requestedTypes.Count == 0)
        {
            if (isVirtualOnly)
            {
                context.Result = EmptyResult(GetStartIndex(context.ActionArguments));
                return;
            }

            await next().ConfigureAwait(false);
            return;
        }

        var startIndex = GetStartIndex(context.ActionArguments);
        var hasLimit = context.TryGetActionArgument("limit", out var rawLimit, 0);
        var limit = Math.Max(0, rawLimit);

        // Fetch virtual filmography for the primary requested person (Jellyfin Person pages query one personId).
        var primaryNative = nativePersons.FirstOrDefault();
        var primaryVirtual = virtualPersons.FirstOrDefault();
        if (primaryNative == null && primaryVirtual == null)
        {
            await next().ConfigureAwait(false);
            return;
        }

        bool? includeAllCreditsOverride = TryParseIncludeAllCreditsQuery(context.HttpContext.Request?.Query);
        var filmographyTask = FetchFilmographySafelyAsync(
            primaryNative,
            primaryVirtual,
            requestedTypes,
            includeAllCreditsOverride,
            context.HttpContext.RequestAborted);

        IReadOnlyList<BaseItemDto> localItems = Array.Empty<BaseItemDto>();
        int localTotalCount = 0;
        ActionExecutedContext? executed = null;

        void SetResult(IActionResult actionResult)
        {
            if (executed != null)
            {
                executed.Result = actionResult;
            }
            else
            {
                context.Result = actionResult;
            }
        }

        if (!isVirtualOnly)
        {
            // Expand local query so merged reverse-chronological / explicit sorting and paging operate on the full
            // per-person local set; keep limit=0 strictly count-only.
            context.ActionArguments["startIndex"] = 0;
            if (hasLimit)
            {
                if (limit == 0)
                {
                    context.ActionArguments["limit"] = 0;
                }
                else
                {
                    context.ActionArguments.Remove("limit");
                }
            }

            executed = await next().ConfigureAwait(false);
            if (executed.Exception is not null ||
                executed.Result is not ObjectResult objectResult ||
                objectResult.Value is not QueryResult<BaseItemDto> originalResults)
            {
                ObserveInBackground(filmographyTask);
                return;
            }

            localItems = originalResults.Items ?? Array.Empty<BaseItemDto>();
            localTotalCount = Math.Max(originalResults.TotalRecordCount, localItems.Count);
        }

        List<BaseItemDto> rawVirtualCredits;
        try
        {
            rawVirtualCredits = await filmographyTask
                .WaitAsync(FilmographyWaitLimit, context.HttpContext.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ObserveInBackground(filmographyTask);
            _logger.LogInformation("[Mediarow] Person filmography lookup timed out after {Seconds}s; returning local items only",
                FilmographyWaitLimit.TotalSeconds);
            rawVirtualCredits = new List<BaseItemDto>();
            if (!isVirtualOnly)
            {
                // Preserve Jellyfin's local results paged as requested.
                var fallbackPage = (hasLimit ? localItems.Skip(startIndex).Take(limit) : localItems.Skip(startIndex)).ToArray();
                SetResult(new OkObjectResult(new QueryResult<BaseItemDto>
                {
                    Items = fallbackPage,
                    StartIndex = startIndex,
                    TotalRecordCount = localTotalCount
                }));
                return;
            }
        }
        catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        // Re-check user permissions after awaiting upstream lookup.
        UserAccessResult currentAccess = _guard.Resolve(context.HttpContext.User, session.UserId);
        if (!currentAccess.Succeeded)
        {
            SetResult(new ForbidResult());
            return;
        }

        UserSessionContext currentSession = currentAccess.Context!;

        // Deduplicate virtual credits against both returned local items and the Jellyfin library by TMDB/IMDb ID.
        var matchingLibraryDtos = new List<BaseItemDto>();
        List<BaseItemDto> unseenVirtual;
        if (isVirtualOnly)
        {
            unseenVirtual = ExcludeAndCollectLibraryItems(rawVirtualCredits, currentSession, context.ActionArguments, matchingLibraryDtos);
            localItems = matchingLibraryDtos;
            localTotalCount = matchingLibraryDtos.Count;
        }
        else
        {
            var withoutReturned = CatalogDuplicateFilter.ExcludeKnown(rawVirtualCredits, localItems);
            unseenVirtual = CatalogDuplicateFilter.ExcludeLibraryItems(_libraryManager, withoutReturned, _logger);
        }

        var queryFilteredVirtual = ApplyQueryFilters(unseenVirtual, context.ActionArguments);
        IReadOnlyDictionary<Guid, long> resumeTicks = _virtualResumeTracker.GetResumeTicksForUser(currentSession.UserId);
        var visibleVirtual = _guard.FilterVisible(currentSession, queryFilteredVirtual)
            .Select(item => VirtualItemProjection.ForUser(
                item,
                resumeTicks.TryGetValue(item.Id, out long ticks)
                    ? new UserItemDataDto { Key = item.Id.ToString("N"), PlaybackPositionTicks = ticks }
                    : null))
            .ToList();

        int totalCount = localTotalCount + visibleVirtual.Count;
        BaseItemDto[] pagedItems;
        if (hasLimit && limit == 0)
        {
            pagedItems = Array.Empty<BaseItemDto>();
        }
        else
        {
            IEnumerable<BaseItemDto> merged = localItems.Concat(visibleVirtual);
            merged = HasCustomSort(context.ActionArguments)
                ? ApplySorting(merged, context.ActionArguments)
                : PersonFilmographyService.ApplyDefaultOrder(merged, _filmographyService.UtcNowProvider().Date);

            pagedItems = (hasLimit
                    ? merged.Skip(startIndex).Take(limit)
                    : merged.Skip(startIndex))
                .ToArray();
        }

        SetResult(new OkObjectResult(new QueryResult<BaseItemDto>
        {
            Items = pagedItems,
            StartIndex = startIndex,
            TotalRecordCount = totalCount
        }));
    }

    private List<BaseItemDto> ExcludeAndCollectLibraryItems(
        IReadOnlyList<BaseItemDto> virtualCredits,
        UserSessionContext session,
        IDictionary<string, object?> arguments,
        List<BaseItemDto> matchedLocalDtos)
    {
        if (virtualCredits.Count == 0)
        {
            return new List<BaseItemDto>();
        }

        var providerValues = new[] { "Imdb", "Tmdb", "Tvdb" }
            .Select(provider => new
            {
                Provider = provider,
                Values = virtualCredits
                    .Select(item => item.ProviderIds != null && item.ProviderIds.TryGetValue(provider, out var val) ? val : null)
                    .Where(val => !string.IsNullOrWhiteSpace(val))
                    .Select(val => val!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray()
            })
            .Where(entry => entry.Values.Length > 0)
            .ToDictionary(entry => entry.Provider, entry => entry.Values, StringComparer.OrdinalIgnoreCase);

        if (providerValues.Count == 0)
        {
            return virtualCredits.ToList();
        }

        try
        {
            var libraryItems = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
                Recursive = true,
                HasAnyProviderIds = providerValues,
                EnableTotalRecordCount = false
            });

            if (libraryItems == null || libraryItems.Count == 0)
            {
                return virtualCredits.ToList();
            }

            var creditKeys = virtualCredits
                .SelectMany(item => CatalogDuplicateFilter.GetKeys(item.Type, item.ProviderIds))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var libraryKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            User? user = _userManager?.GetUserById(session.UserId);
            var dtoOptions = BuildDtoOptions(arguments);

            foreach (var libraryItem in libraryItems)
            {
                if (libraryItem == null)
                {
                    continue;
                }

                var keys = CatalogDuplicateFilter.GetKeys(libraryItem.GetBaseItemKind(), libraryItem.ProviderIds).ToArray();
                foreach (var key in keys)
                {
                    libraryKeys.Add(key);
                }

                if (_dtoService != null &&
                    user != null &&
                    keys.Any(creditKeys.Contains) &&
                    libraryItem.IsVisible(user, false) &&
                    libraryItem.IsVisibleStandalone(user))
                {
                    var dto = _dtoService.GetBaseItemDto(libraryItem, dtoOptions, user);
                    if (dto != null && ApplyQueryFilters([dto], arguments).Any())
                    {
                        matchedLocalDtos.Add(dto);
                    }
                }
            }

            return virtualCredits
                .Where(item => !CatalogDuplicateFilter.GetKeys(item.Type, item.ProviderIds).Any(libraryKeys.Contains))
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Mediarow] Could not deduplicate virtual person filmography against library ({ErrorType})", ex.GetType().Name);
            return virtualCredits.ToList();
        }
    }

    private static DtoOptions BuildDtoOptions(IDictionary<string, object?> arguments)
    {
        var options = new DtoOptions();
        if (arguments.TryGetValue("fields", out var fieldsObj) && fieldsObj is IEnumerable<ItemFields> fields)
        {
            options.Fields = fields.ToArray();
        }

        return options;
    }

    private static bool TryGetPersonIds(IDictionary<string, object?> arguments, out Guid[] personIds)
    {
        if (arguments.TryGetValue("personIds", out var raw) && raw != null)
        {
            switch (raw)
            {
                case Guid[] array when array.Length > 0:
                    personIds = array.Where(id => id != Guid.Empty).Distinct().ToArray();
                    return personIds.Length > 0;
                case IEnumerable<Guid> enumerable:
                    personIds = enumerable.Where(id => id != Guid.Empty).Distinct().ToArray();
                    return personIds.Length > 0;
                case Guid single when single != Guid.Empty:
                    personIds = [single];
                    return true;
            }
        }

        personIds = Array.Empty<Guid>();
        return false;
    }

    private static int GetStartIndex(IDictionary<string, object?> arguments) =>
        arguments.TryGetValue("startIndex", out var startObj) && startObj is int parsed
            ? Math.Max(0, parsed)
            : 0;

    private static bool HasPersonalOnlyFilter(IDictionary<string, object?> arguments)
    {
        if ((arguments.TryGetValue("isFavorite", out var favObj) && favObj is true) ||
            (arguments.TryGetValue("isPlayed", out var playedObj) && playedObj is true))
        {
            return true;
        }

        if (arguments.TryGetValue("filters", out var filtersObj) && filtersObj is IEnumerable<ItemFilter> filters)
        {
            foreach (var filter in filters)
            {
                if (filter is ItemFilter.IsFavorite or ItemFilter.IsFavoriteOrLikes or ItemFilter.Likes
                    or ItemFilter.IsPlayed or ItemFilter.IsResumable)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IEnumerable<BaseItemDto> ApplyQueryFilters(
        IEnumerable<BaseItemDto> items,
        IDictionary<string, object?> arguments)
    {
        int[] years = arguments.TryGetValue("years", out var yearsObj) && yearsObj is IEnumerable<int> parsedYears
            ? parsedYears.ToArray()
            : Array.Empty<int>();
        string[] genres = arguments.TryGetValue("genres", out var genresObj) && genresObj is IEnumerable<string> parsedGenres
            ? parsedGenres.Where(genre => !string.IsNullOrWhiteSpace(genre)).ToArray()
            : Array.Empty<string>();

        if (years.Length == 0 && genres.Length == 0)
        {
            return items;
        }

        return items.Where(item =>
            (years.Length == 0 || (item.ProductionYear.HasValue && years.Contains(item.ProductionYear.Value))) &&
            (genres.Length == 0 || (item.Genres ?? Array.Empty<string>()).Any(genre => genres.Contains(genre, StringComparer.OrdinalIgnoreCase))));
    }

    private static bool HasCustomSort(IDictionary<string, object?> arguments) =>
        arguments.TryGetValue("sortBy", out var sortByObj) &&
        sortByObj is IEnumerable<ItemSortBy> sortBy &&
        sortBy.Any();

    private static IEnumerable<BaseItemDto> ApplySorting(
        IEnumerable<BaseItemDto> items,
        IDictionary<string, object?> arguments)
    {
        if (!arguments.TryGetValue("sortBy", out var sortByObj) || sortByObj is not IEnumerable<ItemSortBy> rawSortBy)
        {
            return items;
        }

        var sortFields = rawSortBy.ToArray();
        if (sortFields.Length == 0)
        {
            return items;
        }

        var sortOrders = arguments.TryGetValue("sortOrder", out var orderObj) && orderObj is IEnumerable<SortOrder> rawOrders
            ? rawOrders.ToArray()
            : Array.Empty<SortOrder>();

        IOrderedEnumerable<BaseItemDto>? ordered = null;
        for (var i = 0; i < sortFields.Length; i++)
        {
            var field = sortFields[i];
            var descending = i < sortOrders.Length
                ? sortOrders[i] == SortOrder.Descending
                : sortOrders.Length > 0 && sortOrders[0] == SortOrder.Descending;

            if (field == ItemSortBy.Random)
            {
                ordered = ordered == null
                    ? items.OrderBy(_ => Random.Shared.Next())
                    : ordered.ThenBy(_ => Random.Shared.Next());
                continue;
            }

            ordered = field switch
            {
                ItemSortBy.PremiereDate or ItemSortBy.DateCreated => ApplyOrder(
                    ordered,
                    items,
                    item => item.PremiereDate ?? (descending ? DateTime.MinValue : DateTime.MaxValue),
                    descending),
                ItemSortBy.ProductionYear => ApplyOrder(
                    ordered,
                    items,
                    item => item.ProductionYear ?? item.PremiereDate?.Year ?? (descending ? 0 : int.MaxValue),
                    descending),
                ItemSortBy.CommunityRating => ApplyOrder(ordered, items, item => item.CommunityRating ?? 0f, descending),
                ItemSortBy.SortName or ItemSortBy.Name => ApplyOrder(ordered, items, item => item.SortName ?? item.Name ?? string.Empty, descending, StringComparer.OrdinalIgnoreCase),
                _ => ordered
            };
        }

        return ordered ?? items;
    }

    private static IOrderedEnumerable<BaseItemDto> ApplyOrder<TKey>(
        IOrderedEnumerable<BaseItemDto>? existing,
        IEnumerable<BaseItemDto> source,
        Func<BaseItemDto, TKey> keySelector,
        bool descending,
        IComparer<TKey>? comparer = null)
    {
        if (existing == null)
        {
            return descending
                ? source.OrderByDescending(keySelector, comparer)
                : source.OrderBy(keySelector, comparer);
        }

        return descending
            ? existing.ThenByDescending(keySelector, comparer)
            : existing.ThenBy(keySelector, comparer);
    }

    private static OkObjectResult EmptyResult(int startIndex) => new(new QueryResult<BaseItemDto>
    {
        Items = Array.Empty<BaseItemDto>(),
        StartIndex = startIndex,
        TotalRecordCount = 0
    });

    private static bool? TryParseIncludeAllCreditsQuery(Microsoft.AspNetCore.Http.IQueryCollection? query)
    {
        if (query == null || !query.TryGetValue("includeAllCredits", out var values))
        {
            return null;
        }

        var raw = values.ToString();
        return bool.TryParse(raw, out var parsed) ? parsed : null;
    }

    private async Task<List<BaseItemDto>> FetchFilmographySafelyAsync(
        BaseItem? nativePerson,
        BaseItemDto? virtualPerson,
        IReadOnlySet<BaseItemKind> requestedTypes,
        bool? includeAllCreditsOverride,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _filmographyService
                .GetVirtualFilmographyAsync(nativePerson, virtualPerson, requestedTypes, includeAllCreditsOverride, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new List<BaseItemDto>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Mediarow] Person filmography lookup failed ({ErrorType})", ex.GetType().Name);
            return new List<BaseItemDto>();
        }
    }

    private static void ObserveInBackground(Task task)
    {
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }
}

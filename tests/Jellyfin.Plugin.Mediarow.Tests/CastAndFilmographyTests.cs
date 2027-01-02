using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Xml.Linq;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mediarow.Api;
using Jellyfin.Plugin.Mediarow.Configuration;
using Jellyfin.Plugin.Mediarow.Filters;
using Jellyfin.Plugin.Mediarow.Models;
using Jellyfin.Plugin.Mediarow.Providers;
using Jellyfin.Plugin.Mediarow.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ImageType = MediaBrowser.Model.Entities.ImageType;

namespace Jellyfin.Plugin.Mediarow.Tests;

[CollectionDefinition("CastAndFilmography", DisableParallelization = true)]
public sealed class CastAndFilmographyCollection { }

[Collection("CastAndFilmography")]
public sealed class CastAndFilmographyTests
{
    [Fact]
    public async Task EnrichMovie_DeterministicIds_PrefersNativePerson_AndWritesMovieNfoCast()
    {
        using var f = new Fixture();
        var nativeDirector = new VisiblePerson
        {
            Id = Guid.NewGuid(),
            Name = "Christopher Nolan",
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "525" }
        };
        var library = Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name == "GetItemList")
            {
                var query = Assert.IsType<InternalItemsQuery>(args![0]);
                if (query.IncludeItemTypes.Contains(BaseItemKind.Person))
                {
                    if (query.HasAnyProviderIds?.TryGetValue("Tmdb", out var ids) == true && ids.Contains("525"))
                    {
                        return new List<BaseItem> { nativeDirector };
                    }

                    if (string.Equals(query.Name, "Christopher Nolan", StringComparison.OrdinalIgnoreCase))
                    {
                        return new List<BaseItem> { nativeDirector };
                    }
                }

                return new List<BaseItem>();
            }

            if (method.Name == "GetItemsResult")
            {
                return new QueryResult<BaseItem>();
            }

            return null;
        });

        int movieDetailsCalls = 0;
        var tmdb = Proxy<ITmdbClient>.Create((method, _) =>
        {
            if (method.Name == "get_IsConfigured") return true;
            if (method.Name == "GetImageBaseUrlAsync") return Task.FromResult("https://image.tmdb.org/t/p/");
            if (method.Name == "GetMovieDetailsAsync")
            {
                movieDetailsCalls++;
                return Task.FromResult<TmdbMovieDetails?>(new TmdbMovieDetails
                {
                    Id = 27205,
                    Title = "Inception",
                    ImdbId = "tt1375666",
                    ReleaseDate = "2010-07-16",
                    Runtime = 148,
                    Credits = new TmdbCredits
                    {
                        Cast =
                        [
                            new TmdbCastMember { Id = 6193, Name = "Leonardo DiCaprio", Character = "Dom Cobb", ProfilePath = "/leo.jpg", Order = 0 },
                            new TmdbCastMember { Id = 24045, Name = "Joseph Gordon-Levitt", Character = "Arthur", ProfilePath = "/jgl.jpg", Order = 1 }
                        ],
                        Crew =
                        [
                            new TmdbCrewMember { Id = 525, Name = "Christopher Nolan", Job = "Director", ProfilePath = "/nolan.jpg" },
                            new TmdbCrewMember { Id = 525, Name = "Christopher Nolan", Job = "Writer", ProfilePath = "/nolan.jpg" }
                        ]
                    }
                });
            }

            throw new Xunit.Sdk.XunitException($"Unexpected extra TMDB call during movie enrichment: {method.Name}");
        });

        var host = Proxy<IServerApplicationHost>.Create((_, _) => "server-1");
        var factory = new SearchResultFactory(tmdb, null!, null!, null!, f.Cache, host, library, NullLogger<SearchResultFactory>.Instance);
        var movieDto = new BaseItemDto
        {
            Id = DynamicUri.FromTmdb(27205).ToGuid(),
            Name = "Inception",
            Type = BaseItemKind.Movie,
            ProviderIds = new Dictionary<string, string>
            {
                ["Tmdb"] = "27205",
                ["Mediarow"] = "pending:tmdb:27205"
            }
        };

        var enriched = await factory.EnrichMovieDtoAsync(movieDto);

        // Zero extra TMDB calls beyond GetMovieDetailsAsync + GetImageBaseUrlAsync.
        Assert.Equal(1, movieDetailsCalls);
        Assert.NotNull(enriched.People);

        // Namespace separation: person ID cannot collide with movie/series ID of the same TMDB integer.
        Assert.NotEqual(DynamicUri.FromTmdb(6193).ToGuid(), SearchResultFactory.GeneratePersonGuid(6193));
        Assert.NotEqual(DynamicUri.FromTmdb(6193).ToGuid(), SearchResultFactory.GenerateTmdbSeriesGuid(6193));
        Assert.NotEqual(SearchResultFactory.GeneratePersonGuid(6193), SearchResultFactory.GenerateTmdbSeriesGuid(6193));

        // Native person entity takes precedence and is NOT cached as a virtual person.
        var director = Assert.Single(enriched.People!, p => p.Type == PersonKind.Director);
        Assert.Equal(nativeDirector.Id, director.Id);
        Assert.Null(f.Cache.GetItem(nativeDirector.Id));
        Assert.Null(f.Cache.GetImageUrl(nativeDirector.Id));

        // Unpersisted actor gets a deterministic virtual person ID + cached headshot URL + dynamic image tag.
        var leo = Assert.Single(enriched.People!, p => p.Name == "Leonardo DiCaprio");
        Assert.Equal(SearchResultFactory.GeneratePersonGuid(6193), leo.Id);
        Assert.Equal("dynamic", leo.PrimaryImageTag);
        Assert.Equal("https://image.tmdb.org/t/p/w185/leo.jpg", f.Cache.GetImageUrl(leo.Id));
        var cachedLeoStub = f.Cache.GetItem(leo.Id);
        Assert.NotNull(cachedLeoStub);
        Assert.Equal(BaseItemKind.Person, cachedLeoStub!.Type);
        Assert.Equal("6193", cachedLeoStub.ProviderIds?["Tmdb"]);

        // TitlePeople cache allows first-open persisted movie details to overlay cast without DB writes or HTTP.
        var cachedPeople = f.Cache.GetTitlePeople(enriched.ProviderIds);
        Assert.NotNull(cachedPeople);
        Assert.Equal(enriched.People!.Length, cachedPeople!.Length);

        // Initial movie NFO emits <actor>/<director>/<credits> without <lockdata>true</lockdata>.
        var moviesDir = Path.Combine(f.Root, "movies");
        Directory.CreateDirectory(moviesDir);
        f.Config.EnablePersistence = true;
        f.Config.MoviesLibraryPath = moviesDir;
        f.Config.StreamProvider = StreamProvider.AIOStreams;

        var persistence = new PersistenceService(library, f.Cache, NullLogger<PersistenceService>.Instance);
        var folder = await persistence.PersistMovieAsync(enriched);
        Assert.NotNull(folder);
        var nfoPath = Directory.GetFiles(folder!, "*.nfo").Single();
        var doc = XDocument.Load(nfoPath);
        Assert.Null(doc.Root!.Element("lockdata"));
        Assert.Contains(doc.Root.Elements("actor"), a =>
            a.Element("name")?.Value == "Leonardo DiCaprio" &&
            a.Element("role")?.Value == "Dom Cobb" &&
            a.Element("thumb")?.Value == "https://image.tmdb.org/t/p/w185/leo.jpg");
        Assert.Equal("Christopher Nolan", doc.Root.Element("director")?.Value);
        Assert.Equal("Christopher Nolan", doc.Root.Element("credits")?.Value);
    }

    [Fact]
    public async Task ItemLookupAndImageFilter_ServeVirtualPersonOnDemand_EnforceGuard_AndPassNativeThrough()
    {
        using var f = new Fixture();
        var virtualPersonId = SearchResultFactory.GeneratePersonGuid(6193);
        var nativePerson = new VisiblePerson
        {
            Id = Guid.NewGuid(),
            Name = "Native Actor",
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "999" }
        };

        var stub = new BaseItemDto
        {
            Id = virtualPersonId,
            Name = "Leonardo DiCaprio",
            Type = BaseItemKind.Person,
            ProviderIds = new Dictionary<string, string>
            {
                ["Tmdb"] = "6193",
                ["Mediarow"] = "pending:person:tmdb:6193"
            },
            ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "dynamic" }
        };
        f.Cache.StoreItem(stub, "https://image.tmdb.org/t/p/w185/leo.jpg");

        var library = Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name == "GetItemById" && (Guid)args![0]! == nativePerson.Id)
            {
                return nativePerson;
            }

            if (method.Name == "GetVirtualFolders")
            {
                return new List<VirtualFolderInfo>();
            }

            return null;
        });

        int personDetailCalls = 0;
        var tmdb = Proxy<ITmdbClient>.Create((method, _) =>
        {
            if (method.Name == "get_IsConfigured") return true;
            if (method.Name == "GetImageBaseUrlAsync") return Task.FromResult("https://image.tmdb.org/t/p/");
            if (method.Name == "GetPersonDetailsAsync")
            {
                personDetailCalls++;
                return Task.FromResult<TmdbPersonDetails?>(new TmdbPersonDetails
                {
                    Id = 6193,
                    Name = "Leonardo DiCaprio",
                    Biography = "Academy Award-winning actor.",
                    Birthday = "1974-11-11",
                    PlaceOfBirth = "Los Angeles, California, USA",
                    ProfilePath = "/leo-hq.jpg",
                    ImdbId = "nm0000138"
                });
            }

            return null;
        });

        var host = Proxy<IServerApplicationHost>.Create((_, _) => "server-1");
        var personService = new PersonFilmographyService(tmdb, f.Cache, host, NullLogger<PersonFilmographyService>.Instance);
        var guard = f.Guard(library);
        var userData = Proxy<IUserDataManager>.Create((_, _) => null);
        var lookupFilter = new ItemLookupFilter(
            f.Cache, null!, null!, null!, host, library, userData, f.Users, null!,
            NullLogger<ItemLookupFilter>.Instance, null!, null!, guard, null!, personService);

        // 1. Unauthenticated caller must NOT receive cached virtual person data (passes to Jellyfin auth).
        var anonCtx = f.FilterContext("UserLibrary", "GetItem", new() { ["itemId"] = virtualPersonId }, authenticated: false);
        bool nextCalled = false;
        await lookupFilter.OnActionExecutionAsync(anonCtx, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(anonCtx, [], new object()));
        });
        Assert.True(nextCalled);
        Assert.Equal(0, personDetailCalls);

        // 2. Authenticated user with no virtual library access gets 404.
        var restrictedCtx = f.FilterContext("UserLibrary", "GetItem", new() { ["itemId"] = virtualPersonId }, user: f.NoVirtualUser);
        await lookupFilter.OnActionExecutionAsync(restrictedCtx, () => throw new Exception("Restricted user should not fall through."));
        Assert.IsType<NotFoundResult>(restrictedCtx.Result);
        Assert.Equal(0, personDetailCalls);

        // 3. Authenticated allowed user enriches virtual person on demand and receives bio/birthday/birthplace/headshot.
        var okCtx = f.FilterContext("UserLibrary", "GetItem", new() { ["itemId"] = virtualPersonId });
        await lookupFilter.OnActionExecutionAsync(okCtx, () => throw new Exception("Virtual person should be served directly."));
        var personDto = Assert.IsType<BaseItemDto>(Assert.IsType<OkObjectResult>(okCtx.Result).Value);
        Assert.Equal("Leonardo DiCaprio", personDto.Name);
        Assert.Equal("Academy Award-winning actor.", personDto.Overview);
        Assert.Equal(new DateTime(1974, 11, 11, 0, 0, 0, DateTimeKind.Utc), personDto.PremiereDate);
        Assert.Equal(["Los Angeles, California, USA"], personDto.ProductionLocations);
        Assert.Equal("nm0000138", personDto.ProviderIds?["Imdb"]);
        Assert.Equal("dynamic", personDto.ImageTags?[ImageType.Primary]);
        Assert.Equal(1, personDto.MovieCount);
        Assert.Equal(1, personDto.SeriesCount);
        Assert.Equal(1, personDetailCalls);

        // 4. Native Person passes through to Jellyfin and ensures both MovieCount & SeriesCount >= 1 when TMDB is configured
        //    (e.g., show-only actor with MovieCount=0 locally still gets Jellyfin Web's Movies shelf, with zero extra HTTP calls).
        var nativeCtx = f.FilterContext("UserLibrary", "GetItem", new() { ["itemId"] = nativePerson.Id });
        bool nativeNextCalled = false;
        var nativeDto = new BaseItemDto { Id = nativePerson.Id, Name = "Native Actor", Type = BaseItemKind.Person, MovieCount = 0, SeriesCount = 3 };
        await lookupFilter.OnActionExecutionAsync(nativeCtx, () =>
        {
            nativeNextCalled = true;
            return Task.FromResult(new ActionExecutedContext(nativeCtx, [], new object()) { Result = new OkObjectResult(nativeDto) });
        });
        Assert.True(nativeNextCalled);
        Assert.Equal(1, nativeDto.MovieCount); // Promoted from 0 -> 1 so Movies shelf is queried
        Assert.Equal(3, nativeDto.SeriesCount); // Existing local count > 1 preserved
        Assert.Equal(1, personDetailCalls); // Zero extra TMDB HTTP calls on native Person GetItem

        // 4b. Restricted user with no virtual movie/series access does NOT get MovieCount/SeriesCount promoted.
        var restrictedNativeDto = new BaseItemDto { Id = nativePerson.Id, Name = "Native Actor", Type = BaseItemKind.Person, MovieCount = 0, SeriesCount = 0 };
        var restrictedNativeCtx = f.FilterContext("UserLibrary", "GetItem", new() { ["itemId"] = nativePerson.Id }, user: f.NoVirtualUser);
        await lookupFilter.OnActionExecutionAsync(restrictedNativeCtx, () =>
            Task.FromResult(new ActionExecutedContext(restrictedNativeCtx, [], new object()) { Result = new OkObjectResult(restrictedNativeDto) }));
        Assert.Equal(0, restrictedNativeDto.MovieCount);
        Assert.Equal(0, restrictedNativeDto.SeriesCount);

        // 5. ImageFilter serves virtual person headshot with security headers, blocks restricted users, and passes native IDs through.
        int imageFetchCalls = 0;
        var imageHandler = new StubHandler((_, _) =>
        {
            imageFetchCalls++;
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xE0]) };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            return Task.FromResult(resp);
        });
        var imageFilter = new ImageFilter(f.Cache, new ClientFactory(imageHandler), NullLogger<ImageFilter>.Instance, guard, library);

        var restrictedImgCtx = f.FilterContext("Image", "GetItemImage", new() { ["itemId"] = virtualPersonId, ["imageType"] = ImageType.Primary }, user: f.NoVirtualUser);
        await imageFilter.OnActionExecutionAsync(restrictedImgCtx, () => throw new Exception("Restricted user should get 404."));
        Assert.IsType<NotFoundResult>(restrictedImgCtx.Result);
        Assert.Equal(0, imageFetchCalls);

        var okImgCtx = f.FilterContext("Image", "GetItemImage", new() { ["itemId"] = virtualPersonId, ["imageType"] = ImageType.Primary });
        await imageFilter.OnActionExecutionAsync(okImgCtx, () => throw new Exception("Virtual headshot should be proxied."));
        var fileResult = Assert.IsType<FileContentResult>(okImgCtx.Result);
        Assert.Equal("image/jpeg", fileResult.ContentType);
        Assert.Equal("nosniff", okImgCtx.HttpContext.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.Equal("default-src 'none'; sandbox", okImgCtx.HttpContext.Response.Headers["Content-Security-Policy"].ToString());
        Assert.Equal(1, imageFetchCalls);

        var nativeImgCtx = f.FilterContext("Image", "GetItemImage", new() { ["itemId"] = nativePerson.Id, ["imageType"] = ImageType.Primary });
        bool nativeImgNext = false;
        await imageFilter.OnActionExecutionAsync(nativeImgCtx, () =>
        {
            nativeImgNext = true;
            return Task.FromResult(new ActionExecutedContext(nativeImgCtx, [], new object()));
        });
        Assert.True(nativeImgNext);
    }

    [Fact]
    public async Task PersonFilmographyFilter_MergesCastAndCrew_DeduplicatesLibrary_HonorsLimitZeroSortingAndGuard()
    {
        using var f = new Fixture();
        var nativeDirector = new VisiblePerson
        {
            Id = Guid.NewGuid(),
            Name = "Christopher Nolan",
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "525" }
        };
        var savedInception = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Inception",
            ProductionYear = 2010,
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "27205", ["Imdb"] = "tt1375666" }
        };

        var library = Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name == "GetItemById")
            {
                var id = (Guid)args![0]!;
                if (id == nativeDirector.Id) return nativeDirector;
                if (id == savedInception.Id) return savedInception;
                return null;
            }

            if (method.Name == "GetItemList")
            {
                return new List<BaseItem> { savedInception };
            }

            return null;
        });

        var tmdb = Proxy<ITmdbClient>.Create((method, _) =>
        {
            if (method.Name == "get_IsConfigured") return true;
            if (method.Name == "GetImageBaseUrlAsync") return Task.FromResult("https://image.tmdb.org/t/p/");
            if (method.Name == "GetPersonCombinedCreditsAsync")
            {
                return Task.FromResult<TmdbPersonCombinedCredits?>(new TmdbPersonCombinedCredits
                {
                    Id = 525,
                    Cast =
                    [
                        // Appears in both Cast and Crew (should deduplicate into 1 entry, and also dedupe against saved library item!)
                        new TmdbPersonCredit { Id = 27205, MediaType = "movie", Title = "Inception", ReleaseDate = "2010-07-16", Popularity = 95, VoteAverage = 8.4, GenreIds = [878, 28], PosterPath = "/inc.jpg" }
                    ],
                    Crew =
                    [
                        new TmdbPersonCredit { Id = 27205, MediaType = "movie", Title = "Inception", ReleaseDate = "2010-07-16", Popularity = 95, VoteAverage = 8.4, GenreIds = [878, 28], Job = "Director", PosterPath = "/inc.jpg" },
                        new TmdbPersonCredit { Id = 157336, MediaType = "movie", Title = "Interstellar", ReleaseDate = "2014-11-05", Popularity = 90, VoteAverage = 8.6, GenreIds = [878, 18], Job = "Director", PosterPath = "/int.jpg" },
                        new TmdbPersonCredit { Id = 872585, MediaType = "movie", Title = "Oppenheimer", ReleaseDate = "2023-07-19", Popularity = 100, VoteAverage = 8.1, GenreIds = [18, 36], Job = "Director", PosterPath = "/opp.jpg" },
                        new TmdbPersonCredit { Id = 99901, MediaType = "tv", Name = "Nolan Mini-Series", FirstAirDate = "2020-05-01", Popularity = 50, VoteAverage = 7.5, GenreIds = [18], Job = "Executive Producer", PosterPath = "/tv.jpg" }
                    ]
                });
            }

            return null;
        });

        var host = Proxy<IServerApplicationHost>.Create((_, _) => "server-1");
        var service = new PersonFilmographyService(tmdb, f.Cache, host, NullLogger<PersonFilmographyService>.Instance);
        var resumeTracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        var filter = new PersonFilmographyFilter(f.Cache, library, service, resumeTracker, f.Guard(library), NullLogger<PersonFilmographyFilter>.Instance);

        var localInceptionDto = new BaseItemDto
        {
            Id = savedInception.Id,
            Name = "Inception",
            Type = BaseItemKind.Movie,
            ProductionYear = 2010,
            PremiereDate = new DateTime(2010, 7, 16, 0, 0, 0, DateTimeKind.Utc),
            CommunityRating = 8.4f,
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "27205", ["Imdb"] = "tt1375666" }
        };

        // 1. Movie filmography for native director: Inception (local) + Interstellar (virtual) + Oppenheimer (virtual), sorted by ProductionYear descending.
        var movieArgs = new Dictionary<string, object?>
        {
            ["userId"] = f.User.Id,
            ["personIds"] = new[] { nativeDirector.Id },
            ["includeItemTypes"] = new[] { BaseItemKind.Movie },
            ["sortBy"] = new[] { ItemSortBy.ProductionYear },
            ["sortOrder"] = new[] { SortOrder.Descending },
            ["startIndex"] = 0,
            ["limit"] = 10
        };
        var movieCtx = f.FilterContext("Items", "GetItems", movieArgs);
        ActionExecutedContext? movieExecuted = null;
        await filter.OnActionExecutionAsync(movieCtx, () =>
        {
            movieExecuted = new ActionExecutedContext(movieCtx, [], new object())
            {
                Result = new ObjectResult(new QueryResult<BaseItemDto>(0, 1, [localInceptionDto]))
            };
            return Task.FromResult(movieExecuted);
        });
        var movieResult = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(movieExecuted!.Result).Value);
        Assert.Equal(3, movieResult.TotalRecordCount);
        Assert.Equal(["Oppenheimer", "Interstellar", "Inception"], movieResult.Items.Select(i => i.Name).ToArray());
        // Zero .strm files written to disk while browsing filmography.
        Assert.Empty(Directory.GetFiles(f.Root, "*.strm", SearchOption.AllDirectories));

        // 2. limit=0 returns Items = [] with exact deduplicated TotalRecordCount (Inception is NOT double-counted!).
        var zeroArgs = new Dictionary<string, object?>
        {
            ["userId"] = f.User.Id,
            ["personIds"] = new[] { nativeDirector.Id },
            ["includeItemTypes"] = new[] { BaseItemKind.Movie },
            ["startIndex"] = 0,
            ["limit"] = 0
        };
        var zeroCtx = f.FilterContext("Items", "GetItems", zeroArgs);
        ActionExecutedContext? zeroExecuted = null;
        await filter.OnActionExecutionAsync(zeroCtx, () =>
        {
            Assert.Equal(0, zeroArgs["limit"]);
            zeroExecuted = new ActionExecutedContext(zeroCtx, [], new object())
            {
                Result = new ObjectResult(new QueryResult<BaseItemDto>(0, 1, Array.Empty<BaseItemDto>()))
            };
            return Task.FromResult(zeroExecuted);
        });
        var zeroResult = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(zeroExecuted!.Result).Value);
        Assert.Empty(zeroResult.Items);
        Assert.Equal(3, zeroResult.TotalRecordCount);

        // 3. Genre filter ("History" -> only Oppenheimer).
        var genreArgs = new Dictionary<string, object?>
        {
            ["userId"] = f.User.Id,
            ["personIds"] = new[] { nativeDirector.Id },
            ["includeItemTypes"] = new[] { BaseItemKind.Movie },
            ["genres"] = new[] { "History" }
        };
        var genreCtx = f.FilterContext("Items", "GetItems", genreArgs);
        ActionExecutedContext? genreExecuted = null;
        await filter.OnActionExecutionAsync(genreCtx, () =>
        {
            genreExecuted = new ActionExecutedContext(genreCtx, [], new object())
            {
                Result = new ObjectResult(new QueryResult<BaseItemDto>(0, 0, Array.Empty<BaseItemDto>()))
            };
            return Task.FromResult(genreExecuted);
        });
        var genreResult = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(genreExecuted!.Result).Value);
        Assert.Equal(1, genreResult.TotalRecordCount);
        Assert.Equal("Oppenheimer", Assert.Single(genreResult.Items).Name);

        // 4. Series filmography uses namespace-separated GenerateTmdbSeriesGuid.
        var tvArgs = new Dictionary<string, object?>
        {
            ["userId"] = f.User.Id,
            ["personIds"] = new[] { nativeDirector.Id },
            ["includeItemTypes"] = new[] { BaseItemKind.Series }
        };
        var tvCtx = f.FilterContext("Items", "GetItems", tvArgs);
        ActionExecutedContext? tvExecuted = null;
        await filter.OnActionExecutionAsync(tvCtx, () =>
        {
            tvExecuted = new ActionExecutedContext(tvCtx, [], new object())
            {
                Result = new ObjectResult(new QueryResult<BaseItemDto>(0, 0, Array.Empty<BaseItemDto>()))
            };
            return Task.FromResult(tvExecuted);
        });
        var tvResult = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(tvExecuted!.Result).Value);
        var tvItem = Assert.Single(tvResult.Items);
        Assert.Equal("Nolan Mini-Series", tvItem.Name);
        Assert.Equal(SearchResultFactory.GenerateTmdbSeriesGuid(99901), tvItem.Id);

        // 5. Virtual person filmography rejects unauthenticated callers (401) and respects parental MaxRatingScore.
        var virtualActorId = SearchResultFactory.GeneratePersonGuid(525);
        f.Cache.StoreItem(new BaseItemDto
        {
            Id = virtualActorId,
            Name = "Christopher Nolan",
            Type = BaseItemKind.Person,
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "525", ["Mediarow"] = "pending:person:tmdb:525" }
        });

        var anonVirtualCtx = f.FilterContext("Items", "GetItems", new() { ["personIds"] = new[] { virtualActorId } }, authenticated: false);
        await filter.OnActionExecutionAsync(anonVirtualCtx, () => throw new Exception("Unauthenticated virtual personIds must not fall through."));
        Assert.IsType<UnauthorizedResult>(anonVirtualCtx.Result);

        // Restricted user with MaxParentalRatingScore=13 must NOT receive unrated virtual TMDB credits (fail closed).
        var kidCtx = f.FilterContext("Items", "GetItems", new()
        {
            ["userId"] = f.KidUser.Id,
            ["personIds"] = new[] { virtualActorId },
            ["includeItemTypes"] = new[] { BaseItemKind.Movie }
        }, user: f.KidUser);
        await filter.OnActionExecutionAsync(kidCtx, () => throw new Exception("Virtual person should not call next()."));
        var kidResult = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(kidCtx.Result).Value);
        Assert.Empty(kidResult.Items);
        Assert.Equal(0, kidResult.TotalRecordCount);
    }

    [Fact]
    public async Task TmdbClient_PersonLookups_CoalesceInFlight_UseShortNegativeTtl_AndDoNotPoisonCacheOnCancel()
    {
        using var f = new Fixture();
        f.Config.TmdbApiKey = "test-key";

        // 1. In-flight coalescing: two concurrent callers share 1 upstream HTTP request.
        int coalescedHits = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coalesceHandler = new StubHandler(async (_, ct) =>
        {
            Interlocked.Increment(ref coalescedHits);
            await gate.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":525,"cast":[],"crew":[{"id":157336,"media_type":"movie","title":"Interstellar"}]}""", Encoding.UTF8, "application/json")
            };
        });
        var coalesceClient = new TmdbClient(new ClientFactory(coalesceHandler), f.Memory, NullLogger<TmdbClient>.Instance);
        var t1 = coalesceClient.GetPersonCombinedCreditsAsync(525);
        var t2 = coalesceClient.GetPersonCombinedCreditsAsync(525);
        gate.SetResult();
        var results = await Task.WhenAll(t1, t2);
        Assert.Equal(1, coalescedHits);
        Assert.NotNull(results[0]);
        Assert.NotNull(results[1]);
        Assert.Equal("Interstellar", Assert.Single(results[0]!.Crew).Title);

        // 2. Transient HTTP 429 uses short negative TTL and recovers after expiry.
        int rateLimitHits = 0;
        var rateLimitHandler = new StubHandler((_, _) =>
        {
            var attempt = Interlocked.Increment(ref rateLimitHits);
            if (attempt == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":777,"name":"Recovered Actor","biography":"Back online"}""", Encoding.UTF8, "application/json")
            });
        });
        var rateLimitClient = new TmdbClient(new ClientFactory(rateLimitHandler), f.Memory, NullLogger<TmdbClient>.Instance)
        {
            PersonTransientNegativeTtl = TimeSpan.FromMilliseconds(80)
        };
        Assert.Null(await rateLimitClient.GetPersonDetailsAsync(777));
        Assert.Null(await rateLimitClient.GetPersonDetailsAsync(777)); // Served from short negative cache
        Assert.Equal(1, rateLimitHits);
        await Task.Delay(120);
        var recovered = await rateLimitClient.GetPersonDetailsAsync(777);
        Assert.NotNull(recovered);
        Assert.Equal("Recovered Actor", recovered!.Name);
        Assert.Equal(2, rateLimitHits);

        // 3. Caller cancellation must NOT poison the cache.
        int cancelHits = 0;
        var cancelGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelHandler = new StubHandler(async (_, ct) =>
        {
            var attempt = Interlocked.Increment(ref cancelHits);
            if (attempt == 1)
            {
                await cancelGate.Task.WaitAsync(ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":888,"name":"Not Poisoned"}""", Encoding.UTF8, "application/json")
            };
        });
        var cancelClient = new TmdbClient(new ClientFactory(cancelHandler), f.Memory, NullLogger<TmdbClient>.Instance);
        using var cts = new CancellationTokenSource();
        var abortedTask = cancelClient.GetPersonDetailsAsync(888, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abortedTask);

        // Subsequent non-cancelled call succeeds instead of hitting a poisoned negative cache entry.
        var afterCancel = await cancelClient.GetPersonDetailsAsync(888);
        Assert.NotNull(afterCancel);
        Assert.Equal("Not Poisoned", afterCancel!.Name);
        Assert.Equal(2, cancelHits);

        // 4. SSRF redirect to loopback is rejected cleanly (returns null, never follows to 127.0.0.1).
        int redirectCalls = 0;
        var ssrfHandler = new StubHandler((req, _) =>
        {
            Interlocked.Increment(ref redirectCalls);
            Assert.NotEqual("127.0.0.1", req.RequestUri?.Host);
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("http://127.0.0.1:8096/System/Info");
            return Task.FromResult(resp);
        });
        var ssrfClient = new TmdbClient(new ClientFactory(ssrfHandler), f.Memory, NullLogger<TmdbClient>.Instance);
        Assert.Null(await ssrfClient.GetPersonDetailsAsync(999));
        Assert.Equal(1, redirectCalls);
    }

    [Fact]
    public async Task ItemLookupFilter_PersistedMovieFirstOpen_OverlaysCachedPeopleWithoutExtraHttp()
    {
        using var f = new Fixture();
        var tempStrm = Path.Combine(f.Root, "inception.strm");
        await File.WriteAllTextAsync(tempStrm, $"{StrmMarker.Scheme}movie/tt1375666");

        var nativeMovie = new VisibleMovie
        {
            Id = Guid.NewGuid(),
            Name = "Inception",
            Path = tempStrm,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt1375666", ["Tmdb"] = "27205" }
        };
        var cachedCast = new[]
        {
            new BaseItemPerson
            {
                Id = SearchResultFactory.GeneratePersonGuid(6193),
                Name = "Leonardo DiCaprio",
                Role = "Dom Cobb",
                Type = PersonKind.Actor,
                PrimaryImageTag = "dynamic"
            }
        };
        f.Cache.StoreTitlePeople(nativeMovie.ProviderIds, cachedCast);

        var library = Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name == "GetItemById" && (Guid)args![0]! == nativeMovie.Id) return nativeMovie;
            if (method.Name == "GetVirtualFolders") return new List<VirtualFolderInfo>();
            return null;
        });

        f.Config.StreamProvider = StreamProvider.AIOStreams;
        var host = Proxy<IServerApplicationHost>.Create((_, _) => "http://127.0.0.1:8096");
        var aioClient = Proxy<IAIOStreamsClient>.Create((method, _) => method.Name == "get_IsConfigured" ? false : null);
        var relay = new AioStreamsHttpRelay(f.Memory, host);
        var provider = new DynamicAioStreamsMediaSourceProvider(
            aioClient, library, null!, f.Memory, NullLogger<DynamicAioStreamsMediaSourceProvider>.Instance, f.Cache, relay);
        var filter = new ItemLookupFilter(
            f.Cache, null!, null!, null!, host, library, null!, f.Users, null!,
            NullLogger<ItemLookupFilter>.Instance, provider, null!, f.Guard(library), null!);

        var ctx = f.FilterContext("UserLibrary", "GetItem", new() { ["itemId"] = nativeMovie.Id });
        ActionExecutedContext? executed = null;
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            var dto = new BaseItemDto { Id = nativeMovie.Id, Name = "Inception", Type = BaseItemKind.Movie, People = Array.Empty<BaseItemPerson>() };
            executed = new ActionExecutedContext(ctx, [], new object()) { Result = new OkObjectResult(dto) };
            return Task.FromResult(executed);
        });

        var returned = Assert.IsType<BaseItemDto>(Assert.IsType<OkObjectResult>(executed!.Result).Value);
        var actor = Assert.Single(returned.People!);
        Assert.Equal("Leonardo DiCaprio", actor.Name);
        Assert.Equal(SearchResultFactory.GeneratePersonGuid(6193), actor.Id);
        Assert.Equal("dynamic", actor.PrimaryImageTag);
    }

    [Fact]
    public async Task PersonFilmography_DefaultOrdering_PutsReleasedNewestFirst_UpcomingGrouped_UndatedLast_AndSurfacesLocal()
    {
        using var f = new Fixture();
        var nativeActor = new VisiblePerson
        {
            Id = Guid.NewGuid(),
            Name = "Christopher Nolan",
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "525" }
        };
        var savedLocal = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Local 2023 Tie",
            ProductionYear = 2023,
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "1001" }
        };

        var library = Proxy<ILibraryManager>.Create((method, args) =>
        {
            if (method.Name == "GetItemById")
            {
                var id = (Guid)args![0]!;
                if (id == nativeActor.Id) return nativeActor;
                if (id == savedLocal.Id) return savedLocal;
                return null;
            }

            if (method.Name == "GetItemList") return new List<BaseItem> { savedLocal };
            return null;
        });

        var tmdb = Proxy<ITmdbClient>.Create((method, _) =>
        {
            if (method.Name == "get_IsConfigured") return true;
            if (method.Name == "GetImageBaseUrlAsync") return Task.FromResult("https://image.tmdb.org/t/p/");
            if (method.Name == "GetPersonCombinedCreditsAsync")
            {
                return Task.FromResult<TmdbPersonCombinedCredits?>(new TmdbPersonCombinedCredits
                {
                    Id = 525,
                    Cast = [],
                    Crew =
                    [
                        new TmdbPersonCredit { Id = 1001, MediaType = "movie", Title = "Local 2023 Tie", ReleaseDate = "2023-07-19", VoteCount = 500, VoteAverage = 7.8, Popularity = 50, Job = "Director", PosterPath = "/a.jpg" },
                        new TmdbPersonCredit { Id = 1002, MediaType = "movie", Title = "Virtual 2023 Tie", ReleaseDate = "2023-07-19", VoteCount = 500, VoteAverage = 8.9, Popularity = 90, Job = "Director", PosterPath = "/b.jpg" },
                        new TmdbPersonCredit { Id = 1003, MediaType = "movie", Title = "Classic 2010", ReleaseDate = "2010-07-16", VoteCount = 1000, VoteAverage = 8.5, Popularity = 80, Job = "Director", PosterPath = "/c.jpg" },
                        new TmdbPersonCredit { Id = 1004, MediaType = "movie", Title = "Upcoming 2027", ReleaseDate = "2027-07-17", VoteCount = 0, Popularity = 40, Job = "Director", PosterPath = "/d.jpg" },
                        new TmdbPersonCredit { Id = 1005, MediaType = "movie", Title = "Upcoming 2026", ReleaseDate = "2026-07-17", VoteCount = 0, Popularity = 45, Job = "Director", PosterPath = "/e.jpg" },
                        new TmdbPersonCredit { Id = 1006, MediaType = "movie", Title = "Undated TBA", ReleaseDate = null, VoteCount = 0, Popularity = 30, Job = "Director", PosterPath = "/f.jpg" }
                    ]
                });
            }

            return null;
        });

        var host = Proxy<IServerApplicationHost>.Create((_, _) => "server-1");
        var service = new PersonFilmographyService(tmdb, f.Cache, host, NullLogger<PersonFilmographyService>.Instance)
        {
            UtcNowProvider = () => new DateTime(2026, 4, 15, 0, 0, 0, DateTimeKind.Utc)
        };
        var resumeTracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        var filter = new PersonFilmographyFilter(f.Cache, library, service, resumeTracker, f.Guard(library), NullLogger<PersonFilmographyFilter>.Instance);

        var localDto = new BaseItemDto
        {
            Id = savedLocal.Id,
            Name = "Local 2023 Tie",
            Type = BaseItemKind.Movie,
            ProductionYear = 2023,
            PremiereDate = new DateTime(2023, 7, 19, 0, 0, 0, DateTimeKind.Utc),
            CommunityRating = 7.8f,
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "1001" }
        };

        // 1. Default order (no sortBy): Released newest-first (local tie-breaker beats virtual on same release date),
        //    then Upcoming grouped soonest-first (2026 before 2027), then Undated last.
        var defaultArgs = new Dictionary<string, object?>
        {
            ["userId"] = f.User.Id,
            ["personIds"] = new[] { nativeActor.Id },
            ["includeItemTypes"] = new[] { BaseItemKind.Movie },
            ["startIndex"] = 0,
            ["limit"] = 20
        };
        var ctx = f.FilterContext("Items", "GetItems", defaultArgs);
        ActionExecutedContext? executed = null;
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            executed = new ActionExecutedContext(ctx, [], new object())
            {
                Result = new ObjectResult(new QueryResult<BaseItemDto>(0, 1, [localDto]))
            };
            return Task.FromResult(executed);
        });
        var result = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(executed!.Result).Value);
        Assert.Equal(6, result.TotalRecordCount);
        Assert.Equal(
            ["Local 2023 Tie", "Virtual 2023 Tie", "Classic 2010", "Upcoming 2026", "Upcoming 2027", "Undated TBA"],
            result.Items.Select(i => i.Name).ToArray());

        // 2. Explicit sortBy=ProductionYear Ascending still pushes undated items to the end, and respects startIndex/limit.
        var ascArgs = new Dictionary<string, object?>
        {
            ["userId"] = f.User.Id,
            ["personIds"] = new[] { nativeActor.Id },
            ["includeItemTypes"] = new[] { BaseItemKind.Movie },
            ["sortBy"] = new[] { ItemSortBy.ProductionYear },
            ["sortOrder"] = new[] { SortOrder.Ascending },
            ["startIndex"] = 0,
            ["limit"] = 6
        };
        var ascCtx = f.FilterContext("Items", "GetItems", ascArgs);
        ActionExecutedContext? ascExecuted = null;
        await filter.OnActionExecutionAsync(ascCtx, () =>
        {
            ascExecuted = new ActionExecutedContext(ascCtx, [], new object())
            {
                Result = new ObjectResult(new QueryResult<BaseItemDto>(0, 1, [localDto]))
            };
            return Task.FromResult(ascExecuted);
        });
        var ascResult = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(ascExecuted!.Result).Value);
        Assert.Equal("Classic 2010", ascResult.Items[0].Name);
        Assert.Equal("Undated TBA", ascResult.Items[^1].Name);

        // 3. Explicit sortBy=SortName Ascending + paging slice.
        var nameArgs = new Dictionary<string, object?>
        {
            ["userId"] = f.User.Id,
            ["personIds"] = new[] { nativeActor.Id },
            ["includeItemTypes"] = new[] { BaseItemKind.Movie },
            ["sortBy"] = new[] { ItemSortBy.SortName },
            ["sortOrder"] = new[] { SortOrder.Ascending },
            ["startIndex"] = 1,
            ["limit"] = 2
        };
        var nameCtx = f.FilterContext("Items", "GetItems", nameArgs);
        ActionExecutedContext? nameExecuted = null;
        await filter.OnActionExecutionAsync(nameCtx, () =>
        {
            nameExecuted = new ActionExecutedContext(nameCtx, [], new object())
            {
                Result = new ObjectResult(new QueryResult<BaseItemDto>(0, 1, [localDto]))
            };
            return Task.FromResult(nameExecuted);
        });
        var nameResult = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(nameExecuted!.Result).Value);
        Assert.Equal(6, nameResult.TotalRecordCount);
        Assert.Equal(1, nameResult.StartIndex);
        Assert.Equal(["Local 2023 Tie", "Undated TBA"], nameResult.Items.Select(i => i.Name).ToArray());

        // 4. limit=0 returns empty Items with exact deduplicated TotalRecordCount.
        var zeroArgs = new Dictionary<string, object?>
        {
            ["userId"] = f.User.Id,
            ["personIds"] = new[] { nativeActor.Id },
            ["includeItemTypes"] = new[] { BaseItemKind.Movie },
            ["startIndex"] = 0,
            ["limit"] = 0
        };
        var zeroCtx = f.FilterContext("Items", "GetItems", zeroArgs);
        ActionExecutedContext? zeroExecuted = null;
        await filter.OnActionExecutionAsync(zeroCtx, () =>
        {
            zeroExecuted = new ActionExecutedContext(zeroCtx, [], new object())
            {
                Result = new ObjectResult(new QueryResult<BaseItemDto>(0, 1, Array.Empty<BaseItemDto>()))
            };
            return Task.FromResult(zeroExecuted);
        });
        var zeroResult = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(zeroExecuted!.Result).Value);
        Assert.Empty(zeroResult.Items);
        Assert.Equal(6, zeroResult.TotalRecordCount);
    }

    [Fact]
    public async Task PersonFilmography_SignalFirstCuration_FiltersNoise_HasFallback_AndSupportsConfigAndQueryEscapeHatch()
    {
        using var f = new Fixture();
        var virtualPersonId = SearchResultFactory.GeneratePersonGuid(10297);
        f.Cache.StoreItem(new BaseItemDto
        {
            Id = virtualPersonId,
            Name = "Matthew McConaughey",
            Type = BaseItemKind.Person,
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "10297", ["Mediarow"] = "pending:person:tmdb:10297" }
        });

        var tmdb = Proxy<ITmdbClient>.Create((method, _) =>
        {
            if (method.Name == "get_IsConfigured") return true;
            if (method.Name == "GetImageBaseUrlAsync") return Task.FromResult("https://image.tmdb.org/t/p/");
            if (method.Name == "GetPersonCombinedCreditsAsync")
            {
                return Task.FromResult<TmdbPersonCombinedCredits?>(new TmdbPersonCombinedCredits
                {
                    Id = 10297,
                    Cast =
                    [
                        // High-signal feature film
                        new TmdbPersonCredit { Id = 2001, MediaType = "movie", Title = "Interstellar", ReleaseDate = "2014-11-05", Character = "Cooper", VoteCount = 35000, Popularity = 120, PosterPath = "/int.jpg" },
                        // Noise: video compilation
                        new TmdbPersonCredit { Id = 2002, MediaType = "movie", Title = "Behind the Scenes DVD", ReleaseDate = "2015-01-01", Character = "Self", Video = true, VoteCount = 50, Popularity = 10, PosterPath = "/v.jpg" },
                        // Noise: Self / archive footage
                        new TmdbPersonCredit { Id = 2003, MediaType = "movie", Title = "Oscars Gala", ReleaseDate = "2020-02-09", Character = "Self (archive footage)", VoteCount = 40, Popularity = 12, PosterPath = "/o.jpg" },
                        // Noise: uncredited cameo
                        new TmdbPersonCredit { Id = 2004, MediaType = "movie", Title = "Cameo Movie", ReleaseDate = "2018-05-01", Character = "Bystander (uncredited)", VoteCount = 300, Popularity = 20, PosterPath = "/u.jpg" },
                        // Noise: short film
                        new TmdbPersonCredit { Id = 2005, MediaType = "movie", Title = "Student Film (short)", ReleaseDate = "2019-03-01", Character = "Man", VoteCount = 15, Popularity = 5, PosterPath = "/s.jpg" },
                        // High-signal multi-episode TV drama
                        new TmdbPersonCredit { Id = 3001, MediaType = "tv", Name = "True Detective", FirstAirDate = "2014-01-12", Character = "Rust Cohle", EpisodeCount = 8, GenreIds = [18, 9648], VoteCount = 3200, Popularity = 85, PosterPath = "/td.jpg" },
                        // Noise: Talk show (genre 10767)
                        new TmdbPersonCredit { Id = 3002, MediaType = "tv", Name = "The Tonight Show Starring Jimmy Fallon", FirstAirDate = "2014-02-17", Character = "Self - Guest", EpisodeCount = 6, GenreIds = [35, 10767], VoteCount = 350, Popularity = 70, PosterPath = "/jf.jpg" },
                        // Noise: 1-episode TV guest spot
                        new TmdbPersonCredit { Id = 3003, MediaType = "tv", Name = "Random Sitcom", FirstAirDate = "2016-09-10", Character = "Delivery Guy", EpisodeCount = 1, GenreIds = [35], VoteCount = 400, Popularity = 30, PosterPath = "/rs.jpg" },
                        // Multi-role: uncredited cast cameo PLUS primary Director crew credit -> MUST be kept!
                        new TmdbPersonCredit { Id = 2006, MediaType = "movie", Title = "Director Debut", ReleaseDate = "2021-10-01", Character = "Self (uncredited)", VoteCount = 200, Popularity = 25, PosterPath = "/dd.jpg" }
                    ],
                    Crew =
                    [
                        new TmdbPersonCredit { Id = 2006, MediaType = "movie", Title = "Director Debut", ReleaseDate = "2021-10-01", Job = "Director", Department = "Directing", VoteCount = 200, Popularity = 25, PosterPath = "/dd.jpg" },
                        // Noise: Crew Thanks
                        new TmdbPersonCredit { Id = 2007, MediaType = "movie", Title = "Friend Movie", ReleaseDate = "2022-01-01", Job = "Special Thanks", Department = "Crew", VoteCount = 100, Popularity = 15, PosterPath = "/ft.jpg" }
                    ]
                });
            }

            return null;
        });

        var library = Proxy<ILibraryManager>.Create((_, _) => null);
        var host = Proxy<IServerApplicationHost>.Create((_, _) => "server-1");
        var service = new PersonFilmographyService(tmdb, f.Cache, host, NullLogger<PersonFilmographyService>.Instance)
        {
            UtcNowProvider = () => new DateTime(2026, 4, 15, 0, 0, 0, DateTimeKind.Utc)
        };
        var resumeTracker = new VirtualResumeTracker(f.Paths, NullLogger<VirtualResumeTracker>.Instance);
        var filter = new PersonFilmographyFilter(f.Cache, library, service, resumeTracker, f.Guard(library), NullLogger<PersonFilmographyFilter>.Instance);

        // 1. Default curated mode keeps Interstellar + Director Debut (movies) and True Detective (series) only.
        var curatedMoviesCtx = f.FilterContext("Items", "GetItems", new()
        {
            ["userId"] = f.User.Id,
            ["personIds"] = new[] { virtualPersonId },
            ["includeItemTypes"] = new[] { BaseItemKind.Movie }
        });
        await filter.OnActionExecutionAsync(curatedMoviesCtx, () => throw new Exception("Virtual person should not call next()."));
        var curatedMovies = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(curatedMoviesCtx.Result).Value);
        Assert.Equal(["Director Debut", "Interstellar"], curatedMovies.Items.Select(i => i.Name).ToArray());

        var curatedShowsCtx = f.FilterContext("Items", "GetItems", new()
        {
            ["userId"] = f.User.Id,
            ["personIds"] = new[] { virtualPersonId },
            ["includeItemTypes"] = new[] { BaseItemKind.Series }
        });
        await filter.OnActionExecutionAsync(curatedShowsCtx, () => throw new Exception("Virtual person should not call next()."));
        var curatedShows = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(curatedShowsCtx.Result).Value);
        Assert.Equal(["True Detective"], curatedShows.Items.Select(i => i.Name).ToArray());

        // 2. Non-destructive escape hatch via ?includeAllCredits=true returns all 7 movies & all 3 shows.
        var queryAllCtx = f.FilterContext("Items", "GetItems", new()
        {
            ["userId"] = f.User.Id,
            ["personIds"] = new[] { virtualPersonId },
            ["includeItemTypes"] = new[] { BaseItemKind.Movie }
        });
        queryAllCtx.HttpContext.Request.QueryString = new QueryString("?includeAllCredits=true");
        await filter.OnActionExecutionAsync(queryAllCtx, () => throw new Exception("Virtual person should not call next()."));
        var allQueryMovies = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(queryAllCtx.Result).Value);
        Assert.Equal(7, allQueryMovies.TotalRecordCount);

        // 3. Non-destructive escape hatch via config toggle IncludeAllFilmographyCredits = true.
        f.Config.IncludeAllFilmographyCredits = true;
        var configAllShowsCtx = f.FilterContext("Items", "GetItems", new()
        {
            ["userId"] = f.User.Id,
            ["personIds"] = new[] { virtualPersonId },
            ["includeItemTypes"] = new[] { BaseItemKind.Series }
        });
        await filter.OnActionExecutionAsync(configAllShowsCtx, () => throw new Exception("Virtual person should not call next()."));
        var allConfigShows = Assert.IsType<QueryResult<BaseItemDto>>(Assert.IsType<OkObjectResult>(configAllShowsCtx.Result).Value);
        Assert.Equal(3, allConfigShows.TotalRecordCount);
        f.Config.IncludeAllFilmographyCredits = false;

        // 4. Graceful fallback: if a person ONLY has filtered/noise credits (e.g. a talk-show host), keep all credits instead of returning empty!
        var hostTmdb = Proxy<ITmdbClient>.Create((method, _) =>
        {
            if (method.Name == "get_IsConfigured") return true;
            if (method.Name == "GetImageBaseUrlAsync") return Task.FromResult("https://image.tmdb.org/t/p/");
            if (method.Name == "GetPersonCombinedCreditsAsync")
            {
                return Task.FromResult<TmdbPersonCombinedCredits?>(new TmdbPersonCombinedCredits
                {
                    Id = 77777,
                    Cast =
                    [
                        new TmdbPersonCredit { Id = 9001, MediaType = "tv", Name = "Late Night Talk", FirstAirDate = "2018-01-01", Character = "Self - Host", EpisodeCount = 500, GenreIds = [10767], VoteCount = 100, PosterPath = "/ln.jpg" }
                    ],
                    Crew = []
                });
            }

            return null;
        });
        var fallbackService = new PersonFilmographyService(hostTmdb, f.Cache, host, NullLogger<PersonFilmographyService>.Instance);
        var hostStub = new BaseItemDto
        {
            Id = SearchResultFactory.GeneratePersonGuid(77777),
            Name = "Talk Host",
            Type = BaseItemKind.Person,
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "77777" }
        };
        var fallbackItems = await fallbackService.GetVirtualFilmographyAsync(null, hostStub, new HashSet<BaseItemKind> { BaseItemKind.Series });
        Assert.Equal("Late Night Talk", Assert.Single(fallbackItems).Name);
    }

    [Fact]
    public async Task PersonFilmography_StremioEnrichment_NeverBlocksHotPath_AndBoundsBackgroundFanOut()
    {
        using var f = new Fixture();
        f.Config.CatalogProvider = CatalogProvider.StremioAddon;
        f.Config.StremioCatalogUrl = "https://v3-cinemeta.strem.io/manifest.json";

        // Build 6 credits with IMDb-cached stubs lacking poster/rating; verify hot path returns immediately
        // with zero blocking Stremio calls, and background enrichment caps at MaxEnrichmentPerCall (3).
        var credits = Enumerable.Range(1, 6).Select(i => new TmdbPersonCredit
        {
            Id = 4000 + i,
            MediaType = "movie",
            Title = $"Movie {i}",
            ReleaseDate = $"202{i % 5}-01-01",
            VoteCount = 50,
            Popularity = 15,
            PosterPath = null // Missing poster so eligible for bounded Cinemeta fallback
        }).ToList();

        // Pre-seed IMDb IDs in DynamicItemCache (as dynamic items from Home/Search) so enrichment candidates exist without extra TMDB calls.
        foreach (var c in credits)
        {
            var id = DynamicUri.FromTmdb(c.Id).ToGuid();
            f.Cache.StoreItem(new BaseItemDto
            {
                Id = id,
                Name = c.Title,
                Type = BaseItemKind.Movie,
                ProviderIds = new Dictionary<string, string>
                {
                    ["Tmdb"] = c.Id.ToString(),
                    ["Imdb"] = $"tt000{c.Id}",
                    ["Mediarow"] = $"pending:tmdb:{c.Id}"
                }
            });
        }

        int stremioRequests = 0;
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stremioHandler = new StubHandler(async (req, ct) =>
        {
            Interlocked.Increment(ref stremioRequests);
            await releaseGate.Task.WaitAsync(ct);
            var idSegment = req.RequestUri?.Segments.LastOrDefault()?.Replace(".json", "", StringComparison.OrdinalIgnoreCase) ?? "tt0004001";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$$"""{"meta":{"id":"{{{idSegment}}}","type":"movie","name":"Movie","poster":"https://images.metahub.space/poster/medium/{{{idSegment}}}/img","imdbRating":"8.2"}}""", Encoding.UTF8, "application/json")
            };
        });
        var stremioProvider = new StremioCatalogProvider(new ClientFactory(stremioHandler), f.Memory, NullLogger<StremioCatalogProvider>.Instance);

        var tmdb = Proxy<ITmdbClient>.Create((method, _) =>
        {
            if (method.Name == "get_IsConfigured") return true;
            if (method.Name == "GetImageBaseUrlAsync") return Task.FromResult("https://image.tmdb.org/t/p/");
            if (method.Name == "GetPersonCombinedCreditsAsync")
            {
                return Task.FromResult<TmdbPersonCombinedCredits?>(new TmdbPersonCombinedCredits
                {
                    Id = 600,
                    Cast = credits,
                    Crew = []
                });
            }

            return null;
        });

        var host = Proxy<IServerApplicationHost>.Create((_, _) => "server-1");
        var service = new PersonFilmographyService(tmdb, f.Cache, host, NullLogger<PersonFilmographyService>.Instance, stremioProvider, f.Memory);

        // Hot path must return immediately even though stremioHandler is blocked on releaseGate!
        var personStub = new BaseItemDto
        {
            Id = SearchResultFactory.GeneratePersonGuid(600),
            Name = "Enriched Actor",
            Type = BaseItemKind.Person,
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "600" }
        };
        var items = await service.GetVirtualFilmographyAsync(null, personStub, new HashSet<BaseItemKind> { BaseItemKind.Movie });
        Assert.Equal(6, items.Count);

        // Unblock background enrichment and verify total Stremio HTTP fan-out is strictly capped at <= 3 and updates cache.
        releaseGate.SetResult();
        for (var i = 0; i < 20 && Volatile.Read(ref stremioRequests) < 3; i++)
        {
            await Task.Delay(25);
        }

        await Task.Delay(50);
        Assert.Equal(3, Volatile.Read(ref stremioRequests));
        var enrichedCount = items.Count(i => f.Cache.GetImageUrl(i.Id) != null && f.Cache.GetItem(i.Id)?.CommunityRating is > 8.0f);
        Assert.Equal(3, enrichedCount);
    }

    private sealed class VisiblePerson : Person
    {
        public override bool IsVisible(User user, bool skipDeserialization = false) => true;
        public override bool IsVisibleStandalone(User user) => true;
    }

    private sealed class VisibleMovie : Movie
    {
        public override bool IsVisible(User user, bool skipDeserialization = false) => true;
        public override bool IsVisibleStandalone(User user) => true;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request, cancellationToken);
    }

    private sealed class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "mediarow-cast-" + Guid.NewGuid().ToString("N"));
        public IApplicationPaths Paths { get; }
        public MemoryCache Memory { get; } = new(new MemoryCacheOptions());
        public DynamicItemCache Cache { get; }
        public PluginConfiguration Config { get; }
        public User User { get; }
        public User KidUser { get; }
        public User NoVirtualUser { get; }
        public IUserManager Users { get; }

        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Cache = new DynamicItemCache(Memory, NullLogger<DynamicItemCache>.Instance);
            Config = new PluginConfiguration { Enabled = true, TmdbApiKey = "test-key" };
            Paths = Proxy<IApplicationPaths>.Create((method, _) => method.Name == "get_PluginConfigurationsPath" ? Root : Root);
            var xml = Proxy<IXmlSerializer>.Create((method, _) => method.Name == "DeserializeFromFile" ? Config : null);
            _ = new MediarowPlugin(Paths, xml, NullLogger<MediarowPlugin>.Instance);
            MediarowPlugin.Instance!.UpdateConfiguration(Config);

            User = CreateUser("adult", enableAllFolders: true, maxRating: null);
            KidUser = CreateUser("kid", enableAllFolders: true, maxRating: 13);
            NoVirtualUser = CreateUser("restricted", enableAllFolders: false, maxRating: null);

            Users = Proxy<IUserManager>.Create((method, args) =>
            {
                if (method.Name == "GetUserById" && args?[0] is Guid id)
                {
                    if (id == User.Id) return User;
                    if (id == KidUser.Id) return KidUser;
                    if (id == NoVirtualUser.Id) return NoVirtualUser;
                }

                return null;
            });
        }

        public UserPermissionGuard Guard(ILibraryManager library)
        {
            var localization = Proxy<ILocalizationManager>.Create((_, _) => null);
            return new UserPermissionGuard(Users, library, localization, Cache, Memory);
        }

        public ActionExecutingContext FilterContext(
            string controller,
            string action,
            Dictionary<string, object?> args,
            bool authenticated = true,
            User? user = null)
        {
            var targetUser = user ?? User;
            var http = new DefaultHttpContext();
            if (authenticated)
            {
                http.User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(UserPermissionGuard.UserIdClaim, targetUser.Id.ToString("N"))],
                    "Test"));
            }

            var descriptor = new ControllerActionDescriptor
            {
                ControllerName = controller,
                ActionName = action
            };
            var actionContext = new ActionContext(http, new RouteData(), descriptor);
            return new ActionExecutingContext(actionContext, [], args, new object());
        }

        private static User CreateUser(string name, bool enableAllFolders, int? maxRating)
        {
            var user = new User(name, "default", "default")
            {
                MaxParentalRatingScore = maxRating
            };
            user.SetPermission(PermissionKind.EnableAllFolders, enableAllFolders);
            return user;
        }

        public void Dispose()
        {
            Memory.Dispose();
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch
            {
            }
        }
    }

    private class Proxy<T> : DispatchProxy where T : class
    {
        private Func<MethodInfo, object?[]?, object?> _handler = null!;

        public static T Create(Func<MethodInfo, object?[]?, object?> handler)
        {
            var proxy = DispatchProxy.Create<T, Proxy<T>>();
            ((Proxy<T>)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = _handler(targetMethod!, args);
            if (result != null || targetMethod!.ReturnType == typeof(void))
            {
                return result;
            }

            return targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null;
        }
    }
}

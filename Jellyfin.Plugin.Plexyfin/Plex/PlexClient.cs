using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Xml.Linq;
using Jellyfin.Plugin.Plexyfin.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Plexyfin.Plex
{
    /// <summary>
    /// A Plex request that failed, with a message meant for the person configuring the plugin.
    /// </summary>
    public class PlexRequestException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="PlexRequestException"/> class.
        /// </summary>
        /// <param name="message">What went wrong, phrased for the user.</param>
        /// <param name="inner">The underlying exception.</param>
        public PlexRequestException(string message, Exception? inner = null)
            : base(message, inner)
        {
        }

        /// <summary>
        /// Gets or sets the HTTP status code Plex answered with, if it answered.
        /// </summary>
        public HttpStatusCode? StatusCode { get; set; }
    }

    /// <summary>
    /// Client for interacting with Plex Media Server.
    /// </summary>
    public class PlexClient
    {
        /// <summary>Items per page for list requests (newer Plex servers require paging).</summary>
        internal const int PageSize = 500;

        /// <summary>Attempts for a request Plex answers with 429 / 503 (busy).</summary>
        private const int BusyAttempts = 4;

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger _logger;
        private readonly Uri _baseUrl;
        private readonly string _token;
        private readonly PluginConfiguration _config;

        /// <summary>
        /// Initializes a new instance of the <see cref="PlexClient"/> class.
        /// </summary>
        /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/>.</param>
        /// <param name="logger">Instance of the <see cref="ILogger"/>.</param>
        /// <param name="baseUrl">The base URL of the Plex server.</param>
        /// <param name="token">The Plex API token.</param>
        /// <param name="config">The plugin configuration.</param>
        public PlexClient(IHttpClientFactory httpClientFactory, ILogger logger, Uri baseUrl, string token, PluginConfiguration? config = null)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
            _baseUrl = baseUrl;
            _token = token;
            _config = config ?? new PluginConfiguration();
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="PlexClient"/> class with string URL.
        /// </summary>
        /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/>.</param>
        /// <param name="logger">Instance of the <see cref="ILogger"/>.</param>
        /// <param name="baseUrl">The base URL of the Plex server as a string.</param>
        /// <param name="token">The Plex API token.</param>
        /// <param name="config">The plugin configuration.</param>
        public PlexClient(IHttpClientFactory httpClientFactory, ILogger logger, string baseUrl, string token, PluginConfiguration? config = null)
            : this(httpClientFactory, logger, new Uri(baseUrl), token, config)
        {
        }

        /// <summary>
        /// Gets the available libraries from Plex, with their folder locations.
        /// Unlike the other calls this one throws, so a bad URL or token is reported
        /// to the user instead of looking like a server without libraries.
        /// </summary>
        /// <returns>A list of Plex libraries.</returns>
        /// <exception cref="PlexRequestException">Plex could not be reached or refused the request.</exception>
        public async Task<List<PlexLibrary>> GetLibraries()
        {
            var doc = await GetXmlAsync("library/sections").ConfigureAwait(false);
            return doc.Descendants("Directory").Select(d => new PlexLibrary
            {
                Id = d.Attribute("key")?.Value ?? string.Empty,
                Title = d.Attribute("title")?.Value ?? string.Empty,
                Type = d.Attribute("type")?.Value ?? string.Empty,
                Locations = d.Elements("Location")
                    .Select(l => l.Attribute("path")?.Value)
                    .Where(p => !string.IsNullOrEmpty(p))
                    .Select(p => p!)
                    .ToList()
            }).ToList();
        }

        /// <summary>
        /// Gets collections from a Plex library.
        /// </summary>
        /// <param name="libraryId">The library ID.</param>
        /// <returns>A list of Plex collections.</returns>
        public async Task<List<PlexCollection>> GetCollections(string libraryId)
        {
            var collections = new List<PlexCollection>();
            try
            {
                foreach (var doc in await GetPagedXmlAsync($"library/sections/{libraryId}/collections").ConfigureAwait(false))
                {
                    foreach (var directory in doc.Descendants("Directory"))
                    {
                        collections.Add(new PlexCollection
                        {
                            Id = directory.Attribute("ratingKey")?.Value ?? string.Empty,
                            Title = directory.Attribute("title")?.Value ?? string.Empty,
                            SortTitle = directory.Attribute("titleSort")?.Value ?? string.Empty,
                            Summary = directory.Attribute("summary")?.Value ?? string.Empty,
                            UpdatedAt = ParseUpdatedAt(directory),
                            ThumbUrl = ImageUrl(directory.Attribute("thumb")?.Value),
                            ArtUrl = ImageUrl(directory.Attribute("art")?.Value)
                        });
                    }
                }
            }
            catch (PlexRequestException ex)
            {
                _logger.LogErrorGettingCollections(libraryId, ex);
            }

            return collections;
        }

        /// <summary>
        /// Gets all items (movies or shows) in a Plex library.
        /// </summary>
        /// <param name="libraryId">The library ID.</param>
        /// <returns>A list of Plex items.</returns>
        public async Task<List<PlexItem>> GetLibraryItems(string libraryId)
        {
            var items = new List<PlexItem>();
            try
            {
                // includeGuids: external IDs for matching
                foreach (var doc in await GetPagedXmlAsync($"library/sections/{libraryId}/all?includeGuids=1&includeExternalMedia=1").ConfigureAwait(false))
                {
                    items.AddRange(ParseItems(doc, libraryId));
                }

                _logger.LogLibraryItems(libraryId, items.Count);
            }
            catch (PlexRequestException ex)
            {
                _logger.LogErrorGettingLibraryItems(libraryId, ex);
            }

            return items;
        }

        /// <summary>
        /// Gets the items in a Plex collection.
        /// </summary>
        /// <param name="collectionId">The collection ID.</param>
        /// <returns>A list of Plex items.</returns>
        public async Task<List<PlexItem>> GetCollectionItems(string collectionId)
        {
            // Older Plex servers answer on different paths; use the first that works.
            var paths = new[]
            {
                $"library/collections/{collectionId}/children?includeGuids=1",
                $"library/metadata/{collectionId}/children?includeGuids=1",
                $"library/collections/{collectionId}/all?includeGuids=1",
                $"library/metadata/{collectionId}/items?includeGuids=1",
                $"library/collections/{collectionId}/items?includeGuids=1"
            };

            _logger.LogCollectionUrlPatterns(paths.Length, collectionId);
            for (int i = 0; i < paths.Length; i++)
            {
                try
                {
                    _logger.LogTryingUrlPattern(i + 1, paths.Length, paths[i]);
                    var items = new List<PlexItem>();
                    foreach (var doc in await GetPagedXmlAsync(paths[i]).ConfigureAwait(false))
                    {
                        items.AddRange(ParseItems(doc, doc.Root?.Attribute("librarySectionID")?.Value));
                    }

                    _logger.LogSuccessfulUrlPattern(items.Count, i + 1);
                    return items;
                }
                catch (PlexRequestException ex)
                {
                    _logger.LogErrorUrlPattern(i + 1, paths.Length, collectionId, ex);
                }
            }

            _logger.LogFailedUrlPatterns(paths.Length);
            return new List<PlexItem>();
        }

        /// <summary>
        /// Gets the folder of a Plex show (its first Location). Only used when a show
        /// matches several Jellyfin series and the folder is needed to pick one.
        /// </summary>
        /// <param name="ratingKey">The Plex item ID.</param>
        /// <returns>The folder path as Plex sees it, or null.</returns>
        public async Task<string?> GetItemLocation(string ratingKey)
        {
            try
            {
                var doc = await GetXmlAsync($"library/metadata/{ratingKey}").ConfigureAwait(false);
                return doc.Descendants("Location").Select(l => l.Attribute("path")?.Value).FirstOrDefault(p => !string.IsNullOrEmpty(p));
            }
            catch (PlexRequestException ex)
            {
                _logger.LogWarning(ex, "Could not read the location of Plex item {0}", ratingKey);
                return null;
            }
        }

        /// <summary>
        /// Gets episodes for a TV series from Plex.
        /// </summary>
        /// <param name="seriesId">The Plex series ID.</param>
        /// <returns>A list of PlexEpisode objects.</returns>
        public async Task<List<PlexEpisode>> GetTvSeriesEpisodes(string seriesId)
        {
            var episodes = new List<PlexEpisode>();
            try
            {
                foreach (var season in await GetTvSeriesSeasons(seriesId).ConfigureAwait(false))
                {
                    foreach (var doc in await GetPagedXmlAsync($"library/metadata/{season.Id}/children?includeGuids=1").ConfigureAwait(false))
                    {
                        foreach (var e in doc.Descendants("Video"))
                        {
                            if (!string.Equals(e.Attribute("type")?.Value, "episode", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            episodes.Add(new PlexEpisode
                            {
                                Id = e.Attribute("ratingKey")?.Value ?? string.Empty,
                                Title = e.Attribute("title")?.Value ?? string.Empty,
                                Index = int.TryParse(e.Attribute("index")?.Value, out int epIndex) ? epIndex : 0,
                                ParentIndex = season.Index,
                                SeriesId = seriesId,
                                SeriesTitle = season.SeriesTitle,
                                TvdbId = season.TvdbId, // inherited from the series
                                UpdatedAt = ParseUpdatedAt(e),
                                ThumbUrl = ImageUrl(e.Attribute("thumb")?.Value),
                                ArtUrl = ImageUrl(e.Attribute("art")?.Value)
                            });
                        }
                    }
                }

                _logger.LogInformation("Found {0} episodes for TV series ID {1}", episodes.Count, seriesId);
            }
            catch (PlexRequestException ex)
            {
                _logger.LogError(ex, "Error getting episodes for TV series ID {0}", seriesId);
            }

            return episodes;
        }

        /// <summary>
        /// Gets seasons for a TV series from Plex.
        /// </summary>
        /// <param name="seriesId">The TV series ID.</param>
        /// <returns>A list of Plex seasons.</returns>
        public async Task<List<PlexSeason>> GetTvSeriesSeasons(string seriesId)
        {
            var seasons = new List<PlexSeason>();
            try
            {
                _logger.LogInformation("Getting seasons for TV series ID {0}", seriesId);
                foreach (var doc in await GetPagedXmlAsync($"library/metadata/{seriesId}/children?includeGuids=1").ConfigureAwait(false))
                {
                    var root = doc.Root;
                    string seriesTitle = root?.Attribute("parentTitle")?.Value
                        ?? root?.Attribute("grandparentTitle")?.Value
                        ?? string.Empty;

                    // The series' TVDb ID, inherited by every season
                    string? seriesTvdbId = (root?.Elements("Guid") ?? Enumerable.Empty<XElement>())
                        .Select(g => g.Attribute("id")?.Value)
                        .Where(id => id != null && id.StartsWith("tvdb://", StringComparison.OrdinalIgnoreCase))
                        .Select(id => id!.Substring(7))
                        .FirstOrDefault();

                    foreach (var e in doc.Descendants("Directory"))
                    {
                        if (!string.Equals(e.Attribute("type")?.Value, "season", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        int.TryParse(e.Attribute("index")?.Value, out int seasonIndex);
                        seasons.Add(new PlexSeason
                        {
                            Id = e.Attribute("ratingKey")?.Value ?? string.Empty,
                            Title = e.Attribute("title")?.Value ?? string.Empty,
                            Index = seasonIndex,
                            SeriesId = seriesId,
                            SeriesTitle = seriesTitle,
                            TvdbId = seriesTvdbId,
                            UpdatedAt = ParseUpdatedAt(e),
                            ThumbUrl = ImageUrl(e.Attribute("thumb")?.Value),
                            ArtUrl = ImageUrl(e.Attribute("art")?.Value)
                        });
                    }
                }

                _logger.LogInformation("Found {0} seasons for TV series ID {1}", seasons.Count, seriesId);
            }
            catch (PlexRequestException ex)
            {
                _logger.LogError(ex, "Error getting seasons for TV series ID {0}", seriesId);
            }

            return seasons;
        }

        /// <summary>
        /// Movies (Video elements) and shows (Directory elements) in a Plex response.
        /// </summary>
        /// <param name="doc">The Plex XML response.</param>
        /// <param name="libraryId">The Plex library the items belong to, if known.</param>
        /// <param name="imageUrl">Builds thumb/art URLs (null: no image URLs).</param>
        /// <returns>The parsed items.</returns>
        internal static IEnumerable<PlexItem> ParseItems(XDocument doc, string? libraryId, Func<string?, Uri?>? imageUrl = null)
        {
            foreach (var e in doc.Descendants("Video").Concat(doc.Descendants("Directory")))
            {
                bool video = e.Name.LocalName == "Video";
                var item = new PlexItem
                {
                    Id = e.Attribute("ratingKey")?.Value ?? string.Empty,
                    Title = e.Attribute("title")?.Value ?? string.Empty,
                    Type = e.Attribute("type")?.Value ?? (video ? "movie" : "show"),
                    Year = int.TryParse(e.Attribute("year")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int year) ? year : null,
                    LibraryId = e.Attribute("librarySectionID")?.Value ?? libraryId,
                    UpdatedAt = ParseUpdatedAt(e),
                    // movies: the file of the first version; shows carry no path here
                    FilePath = video ? e.Descendants("Part").Select(p => p.Attribute("file")?.Value).FirstOrDefault() : null
                };
                if (imageUrl != null)
                {
                    item.ThumbUrl = imageUrl(e.Attribute("thumb")?.Value);
                    item.ArtUrl = imageUrl(e.Attribute("art")?.Value);
                }

                ExtractExternalIds(e, item);
                yield return item;
            }
        }

        private IEnumerable<PlexItem> ParseItems(XDocument doc, string? libraryId) => ParseItems(doc, libraryId, ImageUrl);

        private Uri? ImageUrl(string? path) => BuildImageUrl(_baseUrl, path);

        /// <summary>
        /// Image URL for a Plex thumb/art path. It carries no token, so it is safe to log;
        /// downloads add the token as a header (<see cref="ImageRequest"/>).
        /// </summary>
        /// <param name="baseUrl">The Plex server URL.</param>
        /// <param name="path">The thumb/art attribute from a Plex response.</param>
        /// <returns>The absolute image URL, or null when Plex gave none.</returns>
        internal static Uri? BuildImageUrl(Uri baseUrl, string? path)
            => string.IsNullOrEmpty(path) ? null : new Uri(baseUrl, path);

        /// <summary>
        /// A GET for a Plex image. The token goes in a header, and only to the Plex server
        /// itself: a thumb that points at another host (some agents store absolute URLs)
        /// is fetched without it.
        /// </summary>
        /// <param name="url">The image URL.</param>
        /// <param name="plexBaseUrl">The Plex server URL.</param>
        /// <param name="token">The Plex token.</param>
        /// <returns>The request; the caller disposes it.</returns>
        internal static HttpRequestMessage ImageRequest(Uri url, Uri plexBaseUrl, string? token)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            bool samePlexServer = Uri.Compare(
                url, plexBaseUrl, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
            if (samePlexServer && !string.IsNullOrEmpty(token))
            {
                request.Headers.Add("X-Plex-Token", token);
            }

            return request;
        }

        /// <summary>
        /// Every page of a Plex list response. Plex returns at most X-Plex-Container-Size
        /// items per request (and newer servers refuse list requests without it).
        /// </summary>
        private async Task<List<XDocument>> GetPagedXmlAsync(string path)
        {
            var pages = new List<XDocument>();
            for (int start = 0; ; start += PageSize)
            {
                var doc = await GetXmlAsync(path, start).ConfigureAwait(false);
                pages.Add(doc);
                int returned = doc.Root?.Elements().Count(e => e.Name.LocalName is "Video" or "Directory") ?? 0;
                int? total = int.TryParse(doc.Root?.Attribute("totalSize")?.Value, out int t) ? t : null;
                if (returned < PageSize || (total.HasValue && start + returned >= total.Value))
                {
                    return pages;
                }
            }
        }

        /// <summary>
        /// GET a Plex API path as XML. The token goes in a header, not the URL, so it
        /// doesn't end up in logs; busy answers (429/503) are retried with backoff.
        /// </summary>
        private async Task<XDocument> GetXmlAsync(string path, int? containerStart = null)
        {
            var url = new Uri(_baseUrl, path);
            using var client = _httpClientFactory.CreateClient();
            for (int attempt = 1; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("X-Plex-Token", _token);
                request.Headers.Add("Accept", "application/xml");
                if (containerStart.HasValue)
                {
                    request.Headers.Add("X-Plex-Container-Start", containerStart.Value.ToString(CultureInfo.InvariantCulture));
                    request.Headers.Add("X-Plex-Container-Size", PageSize.ToString(CultureInfo.InvariantCulture));
                }

                HttpResponseMessage response;
                try
                {
                    response = await client.SendAsync(request).ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    throw new PlexRequestException(DescribeConnectionFailure(ex), ex);
                }
                catch (TaskCanceledException ex)
                {
                    throw new PlexRequestException($"Plex at {_baseUrl} did not answer in time.", ex);
                }

                using (response)
                {
                    if (IsBusy(response.StatusCode) && attempt < BusyAttempts)
                    {
                        var delay = RetryDelay(response, attempt);
                        _logger.LogWarning("Plex answered {0} for {1}; retrying in {2:0.#} s", (int)response.StatusCode, path, delay.TotalSeconds);
                        await Task.Delay(delay).ConfigureAwait(false);
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        throw new PlexRequestException(DescribeStatus(response.StatusCode)) { StatusCode = response.StatusCode };
                    }

                    var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    try
                    {
                        return XDocument.Parse(content);
                    }
                    catch (System.Xml.XmlException ex)
                    {
                        throw new PlexRequestException($"Plex at {_baseUrl} sent a response that isn't Plex XML. Is the URL right?", ex);
                    }
                }
            }
        }

        /// <summary>
        /// Plex is busy (rate limited or temporarily unavailable): worth retrying.
        /// </summary>
        internal static bool IsBusy(HttpStatusCode code) => code is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;

        /// <summary>
        /// How long to wait before retrying a busy answer: Retry-After if Plex sent one
        /// (capped at 30 s), otherwise 1, 2, 4 s.
        /// </summary>
        internal static TimeSpan RetryDelay(HttpResponseMessage response, int attempt)
        {
            var retryAfter = response.Headers.RetryAfter?.Delta;
            if (retryAfter.HasValue && retryAfter.Value > TimeSpan.Zero)
            {
                return retryAfter.Value > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : retryAfter.Value;
            }

            return TimeSpan.FromSeconds(1 << (attempt - 1));
        }

        private string DescribeStatus(HttpStatusCode code) => code switch
        {
            HttpStatusCode.Unauthorized => "Plex refused the token (401 Unauthorized). Check the Plex token in the plugin settings.",
            HttpStatusCode.Forbidden => "Plex refused access (403 Forbidden). The token's account may not have access to this server.",
            HttpStatusCode.NotFound => $"Plex at {_baseUrl} answered 404 Not Found. Is the URL the Plex server itself (usually port 32400)?",
            _ => $"Plex at {_baseUrl} answered {(int)code} {code}."
        };

        private string DescribeConnectionFailure(HttpRequestException ex)
        {
            var socket = ex.InnerException as SocketException;
            return socket?.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.TryAgain => $"Could not resolve the Plex host in {_baseUrl}. Check the URL.",
                SocketError.ConnectionRefused => $"Nothing is listening at {_baseUrl}. Check the URL and port (usually 32400).",
                SocketError.HostUnreachable or SocketError.NetworkUnreachable =>
                    $"No route to {_baseUrl} from the Jellyfin server. In Docker, the Jellyfin container must be able to reach the Plex host (try the host's LAN IP).",
                SocketError.TimedOut => $"Connecting to {_baseUrl} timed out. Check the URL and that Plex is running.",
                _ => $"Could not connect to Plex at {_baseUrl}: {ex.Message}"
            };
        }

        /// <summary>
        /// Parses the "updatedAt" attribute (a Unix epoch timestamp in seconds) from a Plex
        /// XML element, if present.
        /// </summary>
        /// <param name="element">The Plex XML element (Video, Directory, etc.).</param>
        /// <returns>The parsed timestamp, or null if the attribute is missing or invalid.</returns>
        private static DateTimeOffset? ParseUpdatedAt(XElement element)
        {
            var updatedAtValue = element.Attribute("updatedAt")?.Value;
            if (!string.IsNullOrEmpty(updatedAtValue) &&
                long.TryParse(updatedAtValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var updatedAtUnix))
            {
                return DateTimeOffset.FromUnixTimeSeconds(updatedAtUnix);
            }

            return null;
        }

        /// <summary>
        /// Reads imdb://, tmdb:// and tvdb:// IDs from the element's Guid children.
        /// </summary>
        /// <param name="element">The XML element containing the item data.</param>
        /// <param name="item">The PlexItem to populate with external IDs.</param>
        private static void ExtractExternalIds(XElement element, PlexItem item)
        {
            var guids = element.Elements("Guid").ToList();
            if (guids.Count == 0)
            {
                guids = element.Descendants("Guid").ToList();
            }

            foreach (var id in guids.Select(g => g.Attribute("id")?.Value).Where(v => !string.IsNullOrEmpty(v)))
            {
                if (id!.StartsWith("imdb://", StringComparison.OrdinalIgnoreCase))
                {
                    item.ImdbId ??= id.Substring(7);
                }
                else if (id.StartsWith("tmdb://", StringComparison.OrdinalIgnoreCase))
                {
                    item.TmdbId ??= id.Substring(7);
                }
                else if (id.StartsWith("tvdb://", StringComparison.OrdinalIgnoreCase))
                {
                    item.TvdbId ??= id.Substring(7);
                }
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Plexyfin.Plex;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Plexyfin.Api
{
    /// <summary>
    /// A Jellyfin library: its name and folders.
    /// </summary>
    /// <param name="Name">The library name.</param>
    /// <param name="Locations">The library's folders.</param>
    internal sealed record JellyfinLibrary(string Name, IReadOnlyList<string> Locations);

    /// <summary>
    /// The result of matching one Plex item.
    /// </summary>
    /// <param name="Item">The matched Jellyfin item, or null.</param>
    /// <param name="Candidates">How many Jellyfin items were left when matching stopped
    /// (more than one with no Item = ambiguous, deliberately not guessed).</param>
    internal sealed record MatchResult(BaseItem? Item, int Candidates)
    {
        public bool IsAmbiguous => Item == null && Candidates > 1;
    }

    /// <summary>
    /// Finds the Jellyfin movie or series for a Plex item.
    ///
    /// Rules, in order:
    ///  1. Only items of the same kind: a Plex movie only matches a Jellyfin movie, a
    ///     show only a series (TMDb movie and TV IDs overlap, #34).
    ///  2. Candidates by IMDb / TMDb / TVDb ID; with none, by title (and year when both
    ///     sides have one).
    ///  3. If the Plex item's library pairs with Jellyfin libraries (same name, or a
    ///     folder with the same last path segment) and candidates exist there, only
    ///     those count: an HD and a 4K library holding the same title (#45, #41).
    ///  4. Still several: the file / folder path picks one if one candidate matches more
    ///     trailing path segments than every other (at least file + folder for a
    ///     movie, the folder for a show).
    ///  5. Otherwise the item is ambiguous and is skipped, never guessed.
    /// </summary>
    internal sealed class JellyfinItemIndex
    {
        private readonly Dictionary<(MatchKind, string, string), List<BaseItem>> _byId = new();
        private readonly Dictionary<(MatchKind, string), List<BaseItem>> _byTitle = new();
        private readonly Dictionary<Guid, string> _libraryOf = new();
        private readonly Dictionary<string, HashSet<string>> _plexToJellyfin = new(StringComparer.Ordinal);
        private readonly List<JellyfinLibrary> _libraries = new();
        private readonly ILogger _logger;

        public JellyfinItemIndex(ILogger logger)
        {
            _logger = logger;
        }

        internal enum MatchKind
        {
            Movie,
            Series
        }

        /// <summary>
        /// Indexes Jellyfin movies and series, and which library each one is in.
        /// </summary>
        /// <param name="items">Jellyfin movies and series.</param>
        /// <param name="libraries">Jellyfin libraries (for library pairing); may be empty.</param>
        public void BuildIndex(IReadOnlyList<BaseItem> items, IEnumerable<JellyfinLibrary>? libraries = null)
        {
            _libraries.AddRange(libraries ?? Enumerable.Empty<JellyfinLibrary>());
            _logger.LogInformation("Building Jellyfin item index for {0} items", items.Count);
            foreach (var item in items)
            {
                var kind = KindOf(item);
                if (kind == null)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(item.Name))
                {
                    Add(_byTitle, (kind.Value, Normalize(item.Name)), item);
                }

                foreach (var provider in new[] { "Imdb", "Tmdb", "Tvdb" })
                {
                    if (item.ProviderIds.TryGetValue(provider, out var id) && !string.IsNullOrEmpty(id))
                    {
                        Add(_byId, (kind.Value, provider, id.Trim()), item);
                    }
                }

                var library = LibraryOfPath(item.Path);
                if (library != null)
                {
                    _libraryOf[item.Id] = library;
                }
            }

            _logger.LogInformation("Index built: {0} IDs, {1} titles, {2} libraries", _byId.Count, _byTitle.Count, _libraries.Count);
        }

        /// <summary>
        /// Pairs Plex libraries with Jellyfin libraries: same name, or a folder whose last
        /// path segment is the same (the Plex and Jellyfin mounts usually differ above it).
        /// </summary>
        /// <param name="plexLibraries">Plex libraries with their locations.</param>
        public void PairLibraries(IEnumerable<PlexLibrary> plexLibraries)
        {
            foreach (var plex in plexLibraries)
            {
                var plexLeaves = plex.Locations.Select(Leaf).Where(l => l.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var paired = _libraries
                    .Where(j => string.Equals(j.Name, plex.Title, StringComparison.OrdinalIgnoreCase)
                                || j.Locations.Any(l => plexLeaves.Contains(Leaf(l))))
                    .Select(j => j.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (paired.Count > 0)
                {
                    _plexToJellyfin[plex.Id] = paired;
                    _logger.LogInformation("Plex library '{0}' pairs with Jellyfin {1}", plex.Title, string.Join(", ", paired));
                }
                else
                {
                    _logger.LogInformation("Plex library '{0}' pairs with no Jellyfin library (matching across all)", plex.Title);
                }
            }
        }

        /// <summary>
        /// Finds the Jellyfin item for a Plex item, or null (see the class rules).
        /// </summary>
        public BaseItem? FindMatch(PlexItem plexItem) => Match(plexItem).Item;

        /// <summary>
        /// Matches a Plex item; tells apart "no candidate" from "ambiguous".
        /// </summary>
        public MatchResult Match(PlexItem plexItem)
        {
            var kind = KindOf(plexItem.Type);
            if (kind == null)
            {
                return new MatchResult(null, 0);
            }

            var candidates = ById(kind.Value, plexItem);
            string how = "external ID";
            if (candidates.Count == 0 && !string.IsNullOrEmpty(plexItem.Title)
                && _byTitle.TryGetValue((kind.Value, Normalize(plexItem.Title)), out var byTitle))
            {
                candidates = byTitle.ToList();
                how = "title";
                if (plexItem.Year.HasValue)
                {
                    var sameYear = candidates.Where(c => c.ProductionYear == plexItem.Year).ToList();
                    if (sameYear.Count > 0)
                    {
                        candidates = sameYear;
                    }
                    else if (candidates.All(c => c.ProductionYear.HasValue))
                    {
                        candidates.Clear(); // same title, different film
                    }
                }
            }

            if (candidates.Count > 1 && plexItem.LibraryId != null
                && _plexToJellyfin.TryGetValue(plexItem.LibraryId, out var libraries))
            {
                var inLibrary = candidates.Where(c => _libraryOf.TryGetValue(c.Id, out var l) && libraries.Contains(l)).ToList();
                if (inLibrary.Count > 0)
                {
                    candidates = inLibrary;
                    how += " + library";
                }
            }

            if (candidates.Count == 1)
            {
                _logger.LogDebug("Matched '{0}' by {1}", plexItem.Title, how);
                return new MatchResult(candidates[0], 1);
            }

            if (candidates.Count == 0)
            {
                _logger.LogDebug("No match found for '{0}'", plexItem.Title);
                return new MatchResult(null, 0);
            }

            if (!string.IsNullOrEmpty(plexItem.FilePath))
            {
                int minimum = kind == MatchKind.Movie ? 2 : 1;
                var scored = candidates
                    .Select(c => (Item: c, Score: PathMatcher.GetMatchingSegments(plexItem.FilePath, c.Path)))
                    .OrderByDescending(x => x.Score)
                    .ToList();
                if (scored[0].Score >= minimum && scored[0].Score > scored[1].Score)
                {
                    _logger.LogDebug("Matched '{0}' by {1} + path ({2} segments)", plexItem.Title, how, scored[0].Score);
                    return new MatchResult(scored[0].Item, 1);
                }
            }

            if (kind == MatchKind.Series && string.IsNullOrEmpty(plexItem.FilePath))
            {
                // the caller retries with the show's folder
                _logger.LogDebug("'{0}' matches {1} Jellyfin series; its folder is needed", plexItem.Title, candidates.Count);
            }
            else
            {
                _logger.LogWarning(
                    "Skipping '{0}': it matches {1} Jellyfin items ({2}) and nothing tells them apart",
                    plexItem.Title, candidates.Count, string.Join("; ", candidates.Select(c => c.Path)));
            }

            return new MatchResult(null, candidates.Count);
        }

        private List<BaseItem> ById(MatchKind kind, PlexItem plexItem)
        {
            var found = new List<BaseItem>();
            foreach (var (provider, id) in new[] { ("Imdb", plexItem.ImdbId), ("Tmdb", plexItem.TmdbId), ("Tvdb", plexItem.TvdbId) })
            {
                if (!string.IsNullOrEmpty(id) && _byId.TryGetValue((kind, provider, id.Trim()), out var items))
                {
                    found.AddRange(items.Where(i => !found.Contains(i)));
                }
            }

            return found;
        }

        private string? LibraryOfPath(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            var p = path.Replace('\\', '/');
            return _libraries
                .SelectMany(l => l.Locations.Select(loc => (l.Name, Loc: loc.Replace('\\', '/').TrimEnd('/'))))
                .Where(x => x.Loc.Length > 0 && p.StartsWith(x.Loc + "/", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(x => x.Loc.Length)
                .Select(x => x.Name)
                .FirstOrDefault();
        }

        private static MatchKind? KindOf(BaseItem item) => item switch
        {
            Movie => MatchKind.Movie,
            Series => MatchKind.Series,
            _ => null
        };

        private static MatchKind? KindOf(string? plexType) => plexType?.ToLowerInvariant() switch
        {
            "movie" => MatchKind.Movie,
            "show" => MatchKind.Series,
            _ => null
        };

        private static string Leaf(string path) => path.Replace('\\', '/').TrimEnd('/').Split('/').Last();

        private static string Normalize(string title) => title.Trim().ToLowerInvariant();

        private static void Add<TKey>(Dictionary<TKey, List<BaseItem>> index, TKey key, BaseItem item)
            where TKey : notnull
        {
            if (!index.TryGetValue(key, out var list))
            {
                index[key] = list = new List<BaseItem>();
            }

            if (!list.Contains(item))
            {
                list.Add(item);
            }
        }
    }
}

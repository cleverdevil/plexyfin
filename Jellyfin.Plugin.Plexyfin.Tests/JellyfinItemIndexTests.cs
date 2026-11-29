using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Jellyfin.Plugin.Plexyfin.Api;
using Jellyfin.Plugin.Plexyfin.Plex;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Plexyfin.Tests
{
    /// <summary>
    /// Matching rules of <see cref="JellyfinItemIndex"/>, including the cases behind
    /// #34 (type collision), #45/#41 (HD/4K library crosstalk) and editions that share IDs.
    /// </summary>
    public class JellyfinItemIndexTests
    {
        private static readonly JellyfinLibrary[] Libraries =
        {
            new("Movies", new[] { "/media/Movies" }),
            new("Movies 4K", new[] { "/media/Movies 4K" }),
            new("Shows", new[] { "/media/TV Shows" }),
            new("TV 4K", new[] { "/media/TV 4K" }),
        };

        private static Movie Movie(string name, string path, int? year = null, string? tmdb = null, string? imdb = null)
        {
            var m = new Movie { Id = Guid.NewGuid(), Name = name, Path = path, ProductionYear = year };
            if (tmdb != null) m.ProviderIds["Tmdb"] = tmdb;
            if (imdb != null) m.ProviderIds["Imdb"] = imdb;
            return m;
        }

        private static Series Series(string name, string path, string? tvdb = null, string? tmdb = null)
        {
            var s = new Series { Id = Guid.NewGuid(), Name = name, Path = path };
            if (tvdb != null) s.ProviderIds["Tvdb"] = tvdb;
            if (tmdb != null) s.ProviderIds["Tmdb"] = tmdb;
            return s;
        }

        private static JellyfinItemIndex Index(params BaseItem[] items)
        {
            var index = new JellyfinItemIndex(NullLogger.Instance);
            index.BuildIndex(items, Libraries);
            index.PairLibraries(new[]
            {
                new PlexLibrary { Id = "1", Title = "Movies", Locations = { "/data/movies/Movies" } },
                new PlexLibrary { Id = "4", Title = "Films UHD", Locations = { "/data/movies/Movies 4K" } },
                new PlexLibrary { Id = "2", Title = "TV Shows", Locations = { "/data/tv/TV Shows" } },
                new PlexLibrary { Id = "5", Title = "TV 4K", Locations = { "/data/tv/TV 4K" } },
            });
            return index;
        }

        [Fact]
        public void SingleIdMatch()
        {
            var alien = Movie("Alien", "/media/Movies/Alien (1979)/Alien.mkv", 1979, tmdb: "348");
            var index = Index(alien);
            Assert.Same(alien, index.FindMatch(new PlexItem { Type = "movie", Title = "Alien", TmdbId = "348" }));
        }

        [Fact]
        public void MovieIdNeverMatchesSeries()
        {
            // #34: TMDb TV and movie IDs overlap (Buffy the series vs Armageddon the movie)
            var armageddon = Movie("Armageddon", "/media/Movies/Armageddon (1998)/Armageddon.mkv", 1998, tmdb: "95");
            var buffy = Series("Buffy the Vampire Slayer", "/media/TV Shows/Buffy the Vampire Slayer", tmdb: "95");
            var index = Index(armageddon, buffy);
            Assert.Same(buffy, index.FindMatch(new PlexItem { Type = "show", Title = "Buffy the Vampire Slayer", TmdbId = "95" }));
            Assert.Same(armageddon, index.FindMatch(new PlexItem { Type = "movie", Title = "Armageddon", TmdbId = "95" }));
        }

        [Fact]
        public void TitleFallbackIsTypedAndChecksYear()
        {
            var film = Movie("Dune", "/media/Movies/Dune (2021)/Dune.mkv", 2021);
            var old = Movie("Dune", "/media/Movies/Dune (1984)/Dune.mkv", 1984);
            var series = Series("Dune", "/media/TV Shows/Dune");
            var index = Index(film, old, series);
            Assert.Same(old, index.FindMatch(new PlexItem { Type = "movie", Title = "Dune", Year = 1984 }));
            Assert.Same(series, index.FindMatch(new PlexItem { Type = "show", Title = "dune" }));
            Assert.Null(index.FindMatch(new PlexItem { Type = "movie", Title = "Dune", Year = 2000 }));
        }

        [Fact]
        public void LibraryPairingPicksTheRightCopy()
        {
            // #45/#41: the same show in an HD and a 4K library; Plex mounts differ from
            // Jellyfin's, so pairing is by library name or folder name.
            var hd = Series("Long Way Down", "/media/TV Shows/Long Way Down", tvdb: "80470");
            var uhd = Series("Long Way Down", "/media/TV 4K/Long Way Down", tvdb: "80470");
            var index = Index(hd, uhd);
            Assert.Same(hd, index.FindMatch(new PlexItem { Type = "show", Title = "Long Way Down", TvdbId = "80470", LibraryId = "2" }));
            Assert.Same(uhd, index.FindMatch(new PlexItem { Type = "show", Title = "Long Way Down", TvdbId = "80470", LibraryId = "5" }));
        }

        [Fact]
        public void LibraryPairingByFolderWhenNamesDiffer()
        {
            var hd = Movie("Dune", "/media/Movies/Dune (2021)/Dune.mkv", 2021, tmdb: "438631");
            var uhd = Movie("Dune", "/media/Movies 4K/Dune (2021)/Dune.mkv", 2021, tmdb: "438631");
            var index = Index(hd, uhd);
            // Plex "Films UHD" (id 4) pairs with Jellyfin "Movies 4K" through the folder name
            Assert.Same(uhd, index.FindMatch(new PlexItem { Type = "movie", Title = "Dune", TmdbId = "438631", LibraryId = "4" }));
        }

        [Fact]
        public void EditionsInOneLibraryAreToldApartByPath()
        {
            var official = Movie("Star Wars", "/media/Movies/Star Wars (1977)/Star Wars (1977) - 4K.mkv", 1977, tmdb: "11");
            var fanEdit = Movie("Star Wars", "/media/Movies/Star Wars (1977) - {edition-Project 4K77}/Star Wars 1977 - {edition-Project 4K77}.mkv", 1977, tmdb: "11");
            var index = Index(official, fanEdit);
            Assert.Same(official, index.FindMatch(new PlexItem
            {
                Type = "movie", Title = "Star Wars", TmdbId = "11", LibraryId = "1",
                FilePath = "/data/movies/Movies/Star Wars (1977)/Star Wars (1977) - 4K.mkv"
            }));
            Assert.Same(fanEdit, index.FindMatch(new PlexItem
            {
                Type = "movie", Title = "Star Wars", TmdbId = "11", LibraryId = "1",
                FilePath = "/data/movies/Movies/Star Wars (1977) - {edition-Project 4K77}/Star Wars 1977 - {edition-Project 4K77}.mkv"
            }));
        }

        [Fact]
        public void AmbiguousIsSkippedNotGuessed()
        {
            // same IDs, same library, and no path that tells them apart
            var a = Movie("Heat", "/media/Movies/Heat (1995)/Heat.mkv", 1995, tmdb: "949");
            var b = Movie("Heat", "/media/Movies/Heat (1995) - Directors Cut/Heat.mkv", 1995, tmdb: "949");
            var index = Index(a, b);
            var result = index.Match(new PlexItem { Type = "movie", Title = "Heat", TmdbId = "949", LibraryId = "1" });
            Assert.Null(result.Item);
            Assert.True(result.IsAmbiguous);
            Assert.Equal(2, result.Candidates);
        }

        [Fact]
        public void PathTieIsAmbiguous()
        {
            // only the file name matches on both: not enough to choose
            var a = Movie("Heat", "/media/Movies/Heat (1995)/Heat.mkv", 1995, tmdb: "949");
            var b = Movie("Heat", "/media/Movies/Heat 1995/Heat.mkv", 1995, tmdb: "949");
            var index = Index(a, b);
            Assert.Null(index.FindMatch(new PlexItem { Type = "movie", Title = "Heat", TmdbId = "949", FilePath = "/x/Other/Heat.mkv" }));
        }

        [Fact]
        public void ShowFolderBreaksTieWithoutPairing()
        {
            var hd = Series("Long Way Up", "/media/TV Shows/Long Way Up", tvdb: "373468");
            var uhd = Series("Long Way Up", "/media/TV 4K/Long Way Up", tvdb: "373468");
            var index = Index(hd, uhd);
            // unknown Plex library: no pairing; the show folder decides
            Assert.Null(index.FindMatch(new PlexItem { Type = "show", Title = "Long Way Up", TvdbId = "373468", LibraryId = "99" }));
            Assert.Same(uhd, index.FindMatch(new PlexItem
            {
                Type = "show", Title = "Long Way Up", TvdbId = "373468", LibraryId = "99", FilePath = "/media/TV 4K/Long Way Up"
            }));
        }

        [Fact]
        public void EpisodesAndUnknownTypesDoNotMatch()
        {
            var index = Index(Series("Show", "/media/TV Shows/Show", tvdb: "1"));
            Assert.Null(index.FindMatch(new PlexItem { Type = "episode", Title = "Show", TvdbId = "1" }));
        }

        [Fact]
        public void ParseItemsReadsLibraryYearIdsAndPath()
        {
            var doc = XDocument.Parse(@"<MediaContainer librarySectionID=""1"">
  <Video ratingKey=""43155"" type=""movie"" title=""Star Wars"" year=""1977"">
    <Media><Part file=""/media/Movies/Star Wars (1977)/Star Wars (1977) - 4K.mkv"" /></Media>
    <Guid id=""imdb://tt0076759"" /><Guid id=""tmdb://11"" /><Guid id=""tvdb://71"" />
  </Video>
  <Directory ratingKey=""9"" type=""show"" title=""Long Way Up"" librarySectionID=""5""><Guid id=""tvdb://373468"" /></Directory>
</MediaContainer>");
            var items = PlexClient.ParseItems(doc, doc.Root!.Attribute("librarySectionID")!.Value).ToList();
            Assert.Equal(2, items.Count);
            var movie = items[0];
            Assert.Equal(("43155", "movie", 1977, "1", "11", "tt0076759"), (movie.Id, movie.Type, movie.Year!.Value, movie.LibraryId, movie.TmdbId, movie.ImdbId));
            Assert.EndsWith("Star Wars (1977) - 4K.mkv", movie.FilePath);
            var show = items[1];
            Assert.Equal(("show", "5", "373468"), (show.Type, show.LibraryId, show.TvdbId));
            Assert.Null(show.FilePath);
        }
    }
}

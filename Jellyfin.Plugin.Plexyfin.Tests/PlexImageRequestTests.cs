using System;
using System.Linq;
using Jellyfin.Plugin.Plexyfin.Plex;
using Xunit;

namespace Jellyfin.Plugin.Plexyfin.Tests
{
    public class PlexImageRequestTests
    {
        private static readonly Uri Plex = new("https://plex.example.com:32400/");

        [Fact]
        public void ImageUrlCarriesNoToken()
        {
            var url = PlexClient.BuildImageUrl(Plex, "/library/metadata/19181/art/1796322794");
            Assert.Equal("https://plex.example.com:32400/library/metadata/19181/art/1796322794", url!.ToString());
            Assert.DoesNotContain("token", url.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void MissingPathGivesNoUrl()
        {
            Assert.Null(PlexClient.BuildImageUrl(Plex, null));
            Assert.Null(PlexClient.BuildImageUrl(Plex, string.Empty));
        }

        [Fact]
        public void TokenGoesInAHeaderToThePlexServer()
        {
            var url = PlexClient.BuildImageUrl(Plex, "/library/metadata/1/thumb/2")!;
            using var request = PlexClient.ImageRequest(url, Plex, "secret");
            Assert.Equal("secret", request.Headers.GetValues("X-Plex-Token").Single());
            Assert.DoesNotContain("secret", request.RequestUri!.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public void HostCaseDoesNotMatter()
        {
            using var request = PlexClient.ImageRequest(new Uri("https://PLEX.example.com:32400/library/metadata/1/thumb/2"), Plex, "secret");
            Assert.True(request.Headers.Contains("X-Plex-Token"));
        }

        [Theory]
        [InlineData("https://image.tmdb.org/t/p/original/poster.jpg")]
        [InlineData("http://plex.example.com:32400/library/metadata/1/thumb/2")]
        [InlineData("https://plex.example.com/library/metadata/1/thumb/2")]
        public void NoTokenForOtherHosts(string external)
        {
            var url = PlexClient.BuildImageUrl(Plex, external)!;
            using var request = PlexClient.ImageRequest(url, Plex, "secret");
            Assert.False(request.Headers.Contains("X-Plex-Token"));
        }

        [Fact]
        public void NoTokenNoHeader()
        {
            using var request = PlexClient.ImageRequest(new Uri(Plex, "/x"), Plex, null);
            Assert.False(request.Headers.Contains("X-Plex-Token"));
        }
    }
}

using System.Net;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Http;
using NzbDrone.Core.Download.Clients;
using NzbDrone.Core.Download.Clients.QBittorrent;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.Download.DownloadClientTests.QBittorrentTests
{
    // fork32: a debrid client behind the qBittorrent API refuses a dead release at the add call. That must surface as a
    // plain DownloadClientException, which makes ProcessDownloadDecisions try the next result of the same search.
    // DownloadClientUnavailableException and DownloadClientAuthenticationException instead stop the whole protocol for
    // that search and park the remaining results as pending.
    [TestFixture]
    public class QBittorrentProxyV2RefusalFixture : CoreTest<QBittorrentProxyV2>
    {
        private const string Magnet = "magnet:?xt=urn:btih:0123456789012345678901234567890123456789&tr=udp://tracker:1";

        private void GivenAddResponse(HttpStatusCode statusCode, string content)
        {
            Mocker.GetMock<IHttpClient>()
                  .Setup(s => s.Execute(It.IsAny<HttpRequest>()))
                  .Returns<HttpRequest>(r =>
                  {
                      var isAdd = r.Url.Path.EndsWith("/torrents/add");
                      var otherContent = r.Url.Path.EndsWith("/app/webapiVersion") ? "2.9.3" : "Ok.";
                      var response = new HttpResponse(r, new HttpHeader(), isAdd ? content : otherContent, isAdd ? statusCode : HttpStatusCode.OK);

                      return response.HasHttpError ? throw new HttpException(r, response) : response;
                  });
        }

        private static QBittorrentSettings Settings(bool useApiKey)
        {
            var settings = new QBittorrentSettings { Host = "127.0.0.1", Port = 8080, TvCategory = "tv" };

            if (useApiKey)
            {
                settings.ApiKey = "key";
            }
            else
            {
                settings.Username = "user";
                settings.Password = "pass";
            }

            return settings;
        }

        [Test]
        public void should_treat_a_refused_add_as_a_refusal_of_that_release_only(
            [Values(200, 400, 404, 409, 451, 500, 503)] int statusCode,
            [Values(true, false)] bool useApiKey)
        {
            GivenAddResponse((HttpStatusCode)statusCode, "Fails.");

            var exception = Assert.Catch<DownloadClientException>(() => Subject.AddTorrentFromUrl(Magnet, null, Settings(useApiKey)));

            exception.Should().NotBeOfType<DownloadClientUnavailableException>();
            exception.Should().NotBeOfType<DownloadClientAuthenticationException>();
        }

        [Test]
        public void should_accept_an_accepted_add([Values(true, false)] bool useApiKey)
        {
            GivenAddResponse(HttpStatusCode.OK, "Ok.");

            Assert.DoesNotThrow(() => Subject.AddTorrentFromUrl(Magnet, null, Settings(useApiKey)));
        }
    }
}

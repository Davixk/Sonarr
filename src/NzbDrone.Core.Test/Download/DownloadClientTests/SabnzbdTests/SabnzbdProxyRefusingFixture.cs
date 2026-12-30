using System.Net;
using System.Text;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Http;
using NzbDrone.Core.Download.Clients;
using NzbDrone.Core.Download.Clients.Sabnzbd;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.Download.DownloadClientTests.SabnzbdTests
{
    [TestFixture]
    public class SabnzbdProxyRefusingFixture : CoreTest<SabnzbdProxy>
    {
        private readonly SabnzbdSettings _settings = new SabnzbdSettings { Host = "127.0.0.1", Port = 2222, ApiKey = "key", TvCategory = "tv" };

        private void GivenAnswer(HttpStatusCode statusCode)
        {
            Mocker.GetMock<IHttpClient>()
                  .Setup(s => s.Execute(It.IsAny<HttpRequest>()))
                  .Returns<HttpRequest>(r => throw new HttpException(r, new HttpResponse(r, new HttpHeader(), Encoding.UTF8.GetBytes("{\"status\":false,\"error\":\"reason\"}"), statusCode)));
        }

        [Test]
        public void should_treat_503_as_client_unavailable()
        {
            GivenAnswer(HttpStatusCode.ServiceUnavailable);

            Subject.Invoking(s => s.DownloadNzb(new byte[1], "a.nzb", "tv", 0, _settings))
                   .Should().Throw<DownloadClientRefusingException>()
                   .Which.Should().BeAssignableTo<DownloadClientUnavailableException>();
        }

        [TestCase(HttpStatusCode.BadRequest)]
        [TestCase(HttpStatusCode.UnprocessableEntity)]
        [TestCase(HttpStatusCode.InternalServerError)]
        [TestCase(HttpStatusCode.BadGateway)]
        public void should_treat_other_errors_as_a_refused_release(HttpStatusCode statusCode)
        {
            GivenAnswer(statusCode);

            Subject.Invoking(s => s.DownloadNzb(new byte[1], "a.nzb", "tv", 0, _settings))
                   .Should().Throw<DownloadClientException>()
                   .Which.Should().NotBeAssignableTo<DownloadClientUnavailableException>();
        }
    }
}

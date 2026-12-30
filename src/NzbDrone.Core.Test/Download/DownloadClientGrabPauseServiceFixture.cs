using System;
using FluentAssertions;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.Download;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.Download
{
    [TestFixture]
    public class DownloadClientGrabPauseServiceFixture : CoreTest<DownloadClientGrabPauseServiceFixture.TestableGrabPauseService>
    {
        public class TestableGrabPauseService : DownloadClientGrabPauseService
        {
            public TestableGrabPauseService(Logger logger)
                : base(logger)
            {
            }

            public DateTime Now { get; set; } = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            protected override DateTime UtcNow => Now;
        }

        [Test]
        public void should_not_pause_a_client_that_never_refused()
        {
            Subject.GetPausedClients().Should().BeEmpty();
        }

        [Test]
        public void should_pause_longer_after_every_refusal_up_to_an_hour()
        {
            foreach (var minutes in new[] { 1, 5, 15, 30, 60, 60, 60 })
            {
                Subject.RecordRefused(1);

                Subject.Now += TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1);
                Subject.GetPausedClients().Should().BeEquivalentTo(new[] { 1 }, "the pause should last {0} minutes", minutes);

                Subject.Now += TimeSpan.FromSeconds(1);
                Subject.GetPausedClients().Should().BeEmpty("the pause should end after {0} minutes", minutes);
            }

            ExceptionVerification.ExpectedWarns(7);
        }

        [Test]
        public void should_count_refusals_during_a_pause_only_once()
        {
            Subject.RecordRefused(1);
            Subject.RecordRefused(1);
            Subject.RecordRefused(1);

            Subject.Now += TimeSpan.FromMinutes(1);
            Subject.GetPausedClients().Should().BeEmpty();

            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public void should_start_over_after_an_accepted_grab()
        {
            Subject.RecordRefused(1);
            Subject.Now += TimeSpan.FromMinutes(1);
            Subject.RecordRefused(1);

            Subject.RecordAccepted(1);
            Subject.GetPausedClients().Should().BeEmpty();

            Subject.RecordRefused(1);
            Subject.Now += TimeSpan.FromMinutes(1);
            Subject.GetPausedClients().Should().BeEmpty();

            ExceptionVerification.ExpectedWarns(3);
        }

        [Test]
        public void should_only_pause_the_client_that_refused()
        {
            Subject.RecordRefused(1);
            Subject.RecordAccepted(2);

            Subject.GetPausedClients().Should().BeEquivalentTo(new[] { 1 });

            ExceptionVerification.ExpectedWarns(1);
        }
    }
}

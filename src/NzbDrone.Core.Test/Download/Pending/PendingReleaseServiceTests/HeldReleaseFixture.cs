using System;
using System.Collections.Generic;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Pending;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Delay;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.Test.Download.Pending.PendingReleaseServiceTests
{
    // fork33: releases held because no download client could take them
    [TestFixture]
    public class HeldReleaseFixture : CoreTest<PendingReleaseService>
    {
        private List<PendingRelease> _pending;

        [SetUp]
        public void Setup()
        {
            _pending = new List<PendingRelease>();

            Mocker.GetMock<IPendingReleaseRepository>().Setup(s => s.All()).Returns(() => _pending);
            Mocker.GetMock<IIndexerStatusService>().Setup(s => s.GetBlockedProviders()).Returns(new List<IndexerStatus>());
        }

        private void GivenPending(int episode, PendingReleaseReason reason, DownloadProtocol protocol = DownloadProtocol.Usenet)
        {
            var id = _pending.Count + 1;

            _pending.Add(new PendingRelease
            {
                Id = id,
                SeriesId = 1,
                Title = $"Release {id}",
                Reason = reason,
                ParsedEpisodeInfo = new ParsedEpisodeInfo { SeasonNumber = 1, EpisodeNumbers = new[] { episode }, Quality = new QualityModel(Quality.HDTV720p) },
                Release = new ReleaseInfo { Title = $"Release {id}", DownloadProtocol = protocol, PublishDate = DateTime.UtcNow }
            });
        }

        private void GivenUsenetPaused()
        {
            Mocker.GetMock<IProvideDownloadClient>().Setup(s => s.IsProtocolPaused(DownloadProtocol.Usenet)).Returns(true);
        }

        private List<string> Retry()
        {
            return Subject.GetPending().Select(r => r.Title).ToList();
        }

        [Test]
        public void should_leave_out_held_releases_while_the_client_is_paused()
        {
            GivenPending(1, PendingReleaseReason.DownloadClientUnavailable);
            GivenPending(1, PendingReleaseReason.Fallback);
            GivenPending(1, PendingReleaseReason.Fallback, DownloadProtocol.Torrent);
            GivenPending(2, PendingReleaseReason.Delay);
            GivenUsenetPaused();

            Retry().Should().BeEquivalentTo("Release 3", "Release 4");
        }

        [Test]
        public void should_return_held_releases_with_their_fallbacks_after_the_pause()
        {
            GivenPending(1, PendingReleaseReason.DownloadClientUnavailable);
            GivenPending(1, PendingReleaseReason.Fallback);

            Subject.GetPending().Select(r => r.PendingReleaseReason).Should()
                   .Equal(PendingReleaseReason.DownloadClientUnavailable, PendingReleaseReason.Fallback);
        }

        [Test]
        public void should_retry_held_episodes_in_batches_and_reach_all_of_them()
        {
            for (var i = 1; i <= 120; i++)
            {
                GivenPending(i, PendingReleaseReason.DownloadClientUnavailable);
                GivenPending(i, PendingReleaseReason.Fallback);
            }

            var first = Retry();
            var second = Retry();
            var third = Retry();

            first.Should().HaveCount(100);
            second.Should().HaveCount(100).And.NotIntersectWith(first);
            third.Should().HaveCount(100);
            first.Concat(second).Concat(third).Distinct().Should().HaveCount(240);
        }

        [Test]
        public void should_not_limit_delayed_releases()
        {
            for (var i = 1; i <= 120; i++)
            {
                GivenPending(i, PendingReleaseReason.Delay);
            }

            Retry().Should().HaveCount(120);
        }

        [Test]
        public void should_map_a_queue_item_only_once()
        {
            GivenPending(1, PendingReleaseReason.DownloadClientUnavailable);

            var series = Builder<Series>.CreateNew().With(s => s.Id = 1).With(s => s.QualityProfile = new QualityProfile { Items = Qualities.QualityFixture.GetDefaultQualities() }).Build();

            Mocker.GetMock<IPendingReleaseRepository>().Setup(s => s.WithoutFallback()).Returns(() => _pending);
            Mocker.GetMock<ISeriesService>().Setup(s => s.GetSeries(It.IsAny<IEnumerable<int>>())).Returns(new List<Series> { series });
            Mocker.GetMock<IParsingService>().Setup(s => s.Map(It.IsAny<ParsedEpisodeInfo>(), It.IsAny<Series>()))
                  .Returns(new RemoteEpisode { Episodes = new List<Episode> { new Episode { Id = 5 } } });
            Mocker.GetMock<IDelayProfileService>().Setup(s => s.BestForTags(It.IsAny<HashSet<int>>())).Returns(new DelayProfile());

            Subject.GetPendingQueue().Should().ContainSingle(q => q.Episode.Id == 5);
            Subject.GetPendingQueue().Should().ContainSingle(q => q.Episode.Id == 5);

            Mocker.GetMock<IParsingService>().Verify(v => v.Map(It.IsAny<ParsedEpisodeInfo>(), It.IsAny<Series>()), Times.Once());
        }

        [Test]
        public void should_not_map_anything_to_remove_rejected_releases()
        {
            GivenPending(1, PendingReleaseReason.DownloadClientUnavailable);

            var rejected = new DownloadDecision(new RemoteEpisode { Release = _pending[0].Release });

            Subject.Handle(new RssSyncCompleteEvent(new ProcessedDecisions(new List<DownloadDecision>(), new List<DownloadDecision>(), new List<DownloadDecision> { rejected })));

            Mocker.GetMock<IPendingReleaseRepository>().Verify(v => v.Delete(_pending[0]), Times.Once());
            Mocker.GetMock<IParsingService>().Verify(v => v.Map(It.IsAny<ParsedEpisodeInfo>(), It.IsAny<Series>()), Times.Never());
        }
    }
}

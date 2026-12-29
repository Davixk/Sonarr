using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.Test.DecisionEngineTests
{
    // fork32: every release of a search used to keep its own copy of each episode it covers (and of the episode file
    // with its raw ffprobe JSON that the upgrade checks load through it).
    [TestFixture]
    public class EpisodePoolFixture
    {
        private static List<Episode> Queried(int fileId = 10, bool monitored = true)
        {
            return Enumerable.Range(1, 3).Select(i => new Episode { Id = i, EpisodeFileId = fileId + i, Monitored = monitored }).ToList();
        }

        [Test]
        public void should_return_the_same_instances_for_the_same_episodes()
        {
            var subject = new EpisodePool();

            var first = subject.Share(Queried());
            var second = subject.Share(Queried());

            second.Should().HaveCount(3);

            for (var i = 0; i < 3; i++)
            {
                second[i].Should().BeSameAs(first[i]);
            }
        }

        [Test]
        public void should_use_the_fresh_episode_when_its_file_changed_during_the_search()
        {
            var subject = new EpisodePool();
            subject.Share(Queried(10));

            var fresh = Queried(20);

            subject.Share(fresh)[0].Should().BeSameAs(fresh[0]);
            subject.Share(Queried(20))[0].Should().BeSameAs(fresh[0]);
        }

        [Test]
        public void should_use_the_fresh_episode_when_monitoring_changed_during_the_search()
        {
            var subject = new EpisodePool();
            subject.Share(Queried(10, true));

            subject.Share(Queried(10, false)).Should().OnlyContain(e => !e.Monitored);
        }

        [Test]
        public void should_not_merge_episodes_that_are_not_stored()
        {
            var episodes = new List<Episode> { new Episode { EpisodeNumber = 1 }, new Episode { EpisodeNumber = 2 } };

            new EpisodePool().Share(episodes).Select(e => e.EpisodeNumber).Should().Equal(1, 2);
        }
    }
}

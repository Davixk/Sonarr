using System.Collections.Generic;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Caching;
using NzbDrone.Core.Jobs;
using NzbDrone.Core.Lifecycle;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.Jobs
{
    // fork30: the expired-cache sweep (upstream ClearExpiredCacheCommand) only helps if it is actually scheduled. Interactive
    // search results are cached for 30 minutes but were only ever evicted when the same release was looked up again, so
    // every interactive search on a long-running instance stayed in memory until restart.
    [TestFixture]
    public class TaskManagerClearExpiredCacheFixture : CoreTest<TaskManager>
    {
        [Test]
        public void should_schedule_the_expired_cache_sweep_every_5_minutes()
        {
            var upserted = new List<ScheduledTask>();

            Mocker.GetMock<IScheduledTaskRepository>()
                  .Setup(s => s.All())
                  .Returns(new List<ScheduledTask>());

            Mocker.GetMock<IScheduledTaskRepository>()
                  .Setup(s => s.Upsert(It.IsAny<ScheduledTask>()))
                  .Callback<ScheduledTask>(t => upserted.Add(t));

            Subject.Handle(new ApplicationStartedEvent());

            upserted.Should().ContainSingle(t => t.TypeName == typeof(ClearExpiredCacheCommand).FullName)
                    .Which.Interval.Should().Be(5);
        }
    }
}

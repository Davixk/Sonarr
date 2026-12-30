using System;
using System.Collections.Generic;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Jobs;
using NzbDrone.Core.Lifecycle;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.Jobs
{
    // fork33: the command workers start before TaskManager has filled its cache, so a scheduled task that was still queued
    // at shutdown can finish first.
    [TestFixture]
    public class TaskManagerStartupRaceFixture : CoreTest<TaskManager>
    {
        private CommandExecutedEvent _executed;

        [SetUp]
        public void Setup()
        {
            Mocker.GetMock<IScheduledTaskRepository>()
                  .Setup(s => s.All())
                  .Returns(new List<ScheduledTask> { new ScheduledTask { Id = 7, Interval = 15, TypeName = typeof(RssSyncCommand).FullName } });

            _executed = new CommandExecutedEvent(new CommandModel { Body = new RssSyncCommand(), StartedAt = DateTime.UtcNow });
        }

        [Test]
        public void should_store_the_run_when_a_task_finishes_before_startup_is_done()
        {
            Subject.Invoking(s => s.Handle(_executed)).Should().NotThrow();

            Mocker.GetMock<IScheduledTaskRepository>()
                  .Verify(v => v.SetLastExecutionTime(7, It.IsAny<DateTime>(), _executed.Command.StartedAt.Value), Times.Once());
        }

        [Test]
        public void should_update_the_next_run_after_startup()
        {
            Subject.Handle(new ApplicationStartedEvent());
            Subject.Handle(_executed);

            Subject.GetNextExecution(typeof(RssSyncCommand)).Should().BeAfter(DateTime.UtcNow.AddMinutes(-1));
        }
    }
}

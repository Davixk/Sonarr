using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using FizzWare.NBuilder;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.History;
using NzbDrone.Core.Languages;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.Test.HistoryTests
{
    [TestFixture]
    public class HistoryRepositoryFixture : DbTest<HistoryRepository, EpisodeHistory>
    {
        private Series _series1;
        private Series _series2;

        [SetUp]
        public void Setup()
        {
            _series1 = Builder<Series>.CreateNew()
                                      .With(s => s.Id = 7)
                                      .Build();

            _series2 = Builder<Series>.CreateNew()
                                      .With(s => s.Id = 8)
                                      .Build();
        }

        [Test]
        public void should_read_write_dictionary()
        {
            var history = Builder<EpisodeHistory>.CreateNew()
                .With(c => c.Languages = new List<Language> { Language.English })
                .With(c => c.Quality = new QualityModel())
                .BuildNew();

            history.Data.Add("key1", "value1");
            history.Data.Add("key2", "value2");

            Subject.Insert(history);

            StoredModel.Data.Should().HaveCount(2);
        }

        [Test]
        public void should_get_download_history()
        {
            var historyBluray = Builder<EpisodeHistory>.CreateNew()
                .With(c => c.Languages = new List<Language> { Language.English })
                .With(c => c.Quality = new QualityModel(Quality.Bluray1080p))
                .With(c => c.SeriesId = 12)
                .With(c => c.EventType = EpisodeHistoryEventType.Grabbed)
                .BuildNew();

            var historyDvd = Builder<EpisodeHistory>.CreateNew()
                .With(c => c.Languages = new List<Language> { Language.English })
                .With(c => c.Quality = new QualityModel(Quality.DVD))
                .With(c => c.SeriesId = 12)
                .With(c => c.EventType = EpisodeHistoryEventType.Grabbed)
             .BuildNew();

            Subject.Insert(historyBluray);
            Subject.Insert(historyDvd);

            var downloadHistory = Subject.FindDownloadHistory(12, new QualityModel(Quality.Bluray1080p));

            downloadHistory.Should().HaveCount(1);
        }

        [Test]
        public void should_delete_history_items_by_seriesId()
        {
            var items = Builder<EpisodeHistory>.CreateListOfSize(5)
                .TheFirst(1)
                .With(c => c.SeriesId = _series2.Id)
                .TheRest()
                .With(c => c.SeriesId = _series1.Id)
                .All()
                .With(c => c.Id = 0)
                .With(c => c.Quality = new QualityModel(Quality.Bluray1080p))
                .With(c => c.Languages = new List<Language> { Language.English })
                .With(c => c.EventType = EpisodeHistoryEventType.Grabbed)
                .BuildListOfNew();

            Db.InsertMany(items);

            Subject.DeleteForSeries(new List<int> { _series1.Id });

            var dbItems = Subject.All();
            var removedItems = dbItems.Where(h => h.SeriesId == _series1.Id);
            var nonRemovedItems = dbItems.Where(h => h.SeriesId == _series2.Id);

            removedItems.Should().HaveCount(0);
            nonRemovedItems.Should().HaveCount(1);
        }

        // fork31: the paged history page joins Series and Episodes and sorts by date. Without the (EventType, Date) index
        // SQLite picked IX_History_EventType and sorted every matching row in a temp B-tree to return one page (76 s live).
        // The SQL below is what HistoryRepository.GetPaged generates for ?eventType=N&sortKey=date&sortDirection=descending.
        private List<string> PagedHistoryPlan(string eventTypeClause)
        {
            var database = Mocker.Resolve<IMainDatabase>();

            if (database.DatabaseType != DatabaseType.SQLite)
            {
                Assert.Ignore("Query plan is SQLite-specific");
            }

            var sql = "SELECT \"History\".*, \"Series\".*, \"Episodes\".* FROM \"History\" " +
                      "JOIN \"Series\" ON (\"History\".\"SeriesId\" = \"Series\".\"Id\") " +
                      "JOIN \"Episodes\" ON (\"History\".\"EpisodeId\" = \"Episodes\".\"Id\") " +
                      $"WHERE ({eventTypeClause}) ORDER BY \"History\".\"Date\" DESC LIMIT 20 OFFSET 0";

            using var connection = database.OpenConnection();

            return connection.Query("EXPLAIN QUERY PLAN " + sql).Select(row => (string)row.detail).ToList();
        }

        [Test]
        public void should_page_one_event_type_without_sorting_every_matching_row()
        {
            var plan = PagedHistoryPlan("\"History\".\"EventType\" = 1");

            plan.Should().Contain(d => d.Contains(HistoryQueryTuning.IndexName));
            plan.Should().NotContain(d => d.Contains("TEMP B-TREE"));
        }

        [Test]
        public void should_page_several_event_types_without_sorting_every_matching_row()
        {
            var plan = PagedHistoryPlan("+\"History\".\"EventType\" IN (1, 3)");

            plan.Should().Contain(d => d.Contains("IX_History_Date"));
            plan.Should().NotContain(d => d.Contains("TEMP B-TREE"));
        }

        // fork31: the total no longer joins Series and Episodes; it must still honour the event-type filter.
        [Test]
        public void should_count_paged_history_by_event_type()
        {
            var series = Builder<Series>.CreateNew().With(s => s.Id = 0).BuildNew();
            Db.Insert(series);

            var episode = Builder<Episode>.CreateNew().With(e => e.Id = 0).With(e => e.SeriesId = series.Id).BuildNew();
            Db.Insert(episode);

            var items = Builder<EpisodeHistory>.CreateListOfSize(5)
                .All()
                .With(c => c.Id = 0)
                .With(c => c.SeriesId = series.Id)
                .With(c => c.EpisodeId = episode.Id)
                .With(c => c.Quality = new QualityModel(Quality.Bluray1080p))
                .With(c => c.Languages = new List<Language> { Language.English })
                .TheFirst(3)
                .With(c => c.EventType = EpisodeHistoryEventType.Grabbed)
                .TheRest()
                .With(c => c.EventType = EpisodeHistoryEventType.DownloadFolderImported)
                .BuildListOfNew();

            for (var i = 0; i < items.Count; i++)
            {
                items[i].Date = new DateTime(2026, 1, 1).AddMinutes(i);
            }

            Db.InsertMany(items);

            var pagingSpec = new PagingSpec<EpisodeHistory>
            {
                Page = 1,
                PageSize = 2,
                SortKey = "date",
                SortDirection = SortDirection.Descending
            };

            var result = Subject.GetPaged(pagingSpec, new[] { (int)EpisodeHistoryEventType.Grabbed }, null, null);

            result.TotalRecords.Should().Be(3);
            result.Records.Should().HaveCount(2);
            result.Records.Select(r => r.Date).Should().BeInDescendingOrder();
            result.Records.Should().OnlyContain(r => r.EventType == EpisodeHistoryEventType.Grabbed);

            pagingSpec.Page = 1;
            pagingSpec.PageSize = 10;

            var both = Subject.GetPaged(pagingSpec, new[] { (int)EpisodeHistoryEventType.Grabbed, (int)EpisodeHistoryEventType.DownloadFolderImported }, null, null);

            both.TotalRecords.Should().Be(5);
            both.Records.Should().HaveCount(5);
            both.Records.Select(r => r.Date).Should().BeInDescendingOrder();
        }
    }
}

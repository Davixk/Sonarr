using System;
using System.Diagnostics;
using Dapper;
using NLog;
using NzbDrone.Common.Instrumentation;

namespace NzbDrone.Core.Datastore
{
    // fork31: make the paged history query (GET /api/v3/history?eventType=N&sortKey=date) use an index instead of sorting
    // every matching row. With only single-column indexes and no planner statistics, SQLite chose IX_History_EventType for
    // "EventType = 1 ORDER BY Date DESC LIMIT 20", loaded all ~450k grabbed rows of a 1M-row table (with their JSON Data)
    // into a temp B-tree and sorted them to return 20: ~15 s locally, 76 s live. An (EventType, Date) index lets a
    // single-type page stop after 20 rows; ANALYZE gives the planner the real EventType distribution (~6 values), so a
    // multi-type page walks IX_History_Date instead of sorting. Measured at 1M rows: every first page 3-8 ms.
    //
    // Applied idempotently after the main migrations instead of as a numbered migration, so no fork-only version lands in
    // VersionInfo: an older build simply ignores the extra index and the statistics, and a future upstream migration
    // number can never collide with ours. ANALYZE runs only while the History statistics are missing (the first boot).
    // Any failure is logged and never blocks startup.
    public static class HistoryQueryTuning
    {
        public const string IndexName = "IX_History_EventType_Date";

        private static readonly Logger Logger = NzbDroneLogger.GetLogger(typeof(HistoryQueryTuning));

        public static void Apply(IDatabase database)
        {
            try
            {
                var stopwatch = Stopwatch.StartNew();

                using var connection = database.OpenConnection();

                connection.Execute($"CREATE INDEX IF NOT EXISTS \"{IndexName}\" ON \"History\" (\"EventType\" ASC, \"Date\" DESC)");

                if (!HasStatistics(connection))
                {
                    connection.Execute("ANALYZE \"History\"");
                    Logger.Info("History query tuning applied ({0} + statistics) in {1:0.0}s", IndexName, stopwatch.Elapsed.TotalSeconds);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "History query tuning could not be applied; history pages may be slow");
            }
        }

        private static bool HasStatistics(System.Data.IDbConnection connection)
        {
            var statsTableExists = connection.ExecuteScalar<int>("SELECT COUNT(*) FROM \"sqlite_master\" WHERE \"type\" = 'table' AND \"name\" = 'sqlite_stat1'") > 0;

            return statsTableExists &&
                   connection.ExecuteScalar<int>("SELECT COUNT(*) FROM \"sqlite_stat1\" WHERE \"tbl\" = 'History' AND \"idx\" = @Index", new { Index = IndexName }) > 0;
        }
    }
}

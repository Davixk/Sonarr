using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NLog;
using NzbDrone.Common.Cache;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.History;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.EpisodeImport;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.Download
{
    public interface ICompletedDownloadService
    {
        void Check(TrackedDownload trackedDownload);
        void Import(TrackedDownload trackedDownload);
        bool VerifyImport(TrackedDownload trackedDownload, List<ImportResult> importResults);

        // Cross-download concurrent import pipeline (coordinated by DownloadProcessingService):
        //  - PrepareImport: cheap serial setup (resolve import item, validate path/series). Kept serial
        //    because it can call the download client, which is not guaranteed concurrency-safe.
        //  - ProbeImport: expensive read-only decide (the ffprobe/media-info/decision work). Safe to run
        //    concurrently across downloads.
        //  - CompleteImport: mutating serial commit (re-validate against current DB, import, verify,
        //    publish events). Must run serially and in the original download order.
        PendingImport PrepareImport(TrackedDownload trackedDownload);
        void ProbeImport(PendingImport pendingImport);
        void CompleteImport(PendingImport pendingImport);
    }

    public class CompletedDownloadService : ICompletedDownloadService
    {
        private readonly IEventAggregator _eventAggregator;
        private readonly IHistoryService _historyService;
        private readonly IProvideImportItemService _provideImportItemService;
        private readonly IDownloadedEpisodesImportService _downloadedEpisodesImportService;
        private readonly IMakeImportDecision _importDecisionMaker;
        private readonly IParsingService _parsingService;
        private readonly ISeriesService _seriesService;
        private readonly ITrackedDownloadAlreadyImported _trackedDownloadAlreadyImported;
        private readonly IEpisodeService _episodeService;
        private readonly IMediaFileService _mediaFileService;
        private readonly IRejectedImportService _rejectedImportService;
        private readonly ISearchForNewSeries _searchForNewSeries;
        private readonly ICached<bool> _sourceAmbiguityCache;
        private readonly Logger _logger;

        public CompletedDownloadService(IEventAggregator eventAggregator,
                                        IHistoryService historyService,
                                        IProvideImportItemService provideImportItemService,
                                        IDownloadedEpisodesImportService downloadedEpisodesImportService,
                                        IMakeImportDecision importDecisionMaker,
                                        IParsingService parsingService,
                                        ISeriesService seriesService,
                                        ITrackedDownloadAlreadyImported trackedDownloadAlreadyImported,
                                        IEpisodeService episodeService,
                                        IMediaFileService mediaFileService,
                                        IRejectedImportService rejectedImportService,
                                        ISearchForNewSeries searchForNewSeries,
                                        ICacheManager cacheManager,
                                        Logger logger)
        {
            _eventAggregator = eventAggregator;
            _historyService = historyService;
            _provideImportItemService = provideImportItemService;
            _downloadedEpisodesImportService = downloadedEpisodesImportService;
            _importDecisionMaker = importDecisionMaker;
            _parsingService = parsingService;
            _seriesService = seriesService;
            _trackedDownloadAlreadyImported = trackedDownloadAlreadyImported;
            _episodeService = episodeService;
            _mediaFileService = mediaFileService;
            _rejectedImportService = rejectedImportService;
            _searchForNewSeries = searchForNewSeries;
            _sourceAmbiguityCache = cacheManager.GetCache<bool>(GetType(), "sourceAmbiguity");
            _logger = logger;
        }

        public void Check(TrackedDownload trackedDownload)
        {
            if (trackedDownload.DownloadItem.Status != DownloadItemStatus.Completed)
            {
                return;
            }

            SetImportItem(trackedDownload);

            // Only process tracked downloads that are still downloading or have been blocked for importing due to an issue with matching
            if (trackedDownload.State != TrackedDownloadState.Downloading && trackedDownload.State != TrackedDownloadState.ImportBlocked)
            {
                return;
            }

            // fork20: a download marked ImportFailedPermanently has failed the import commit MaxImportFailures
            // times in a row (PathTooLong / source gone / nothing eligible); do NOT revive it into yet another
            // ImportPending attempt - leave it terminally ImportBlocked for manual action. It clears if the
            // client re-downloads a fresh copy (reset in TrackDownload).
            if (trackedDownload.ImportFailedPermanently)
            {
                return;
            }

            var grabbedHistories = _historyService.FindByDownloadId(trackedDownload.DownloadItem.DownloadId).Where(h => h.EventType == EpisodeHistoryEventType.Grabbed).ToList();
            var historyItem = grabbedHistories.MaxBy(h => h.Date);

            if (historyItem == null && trackedDownload.DownloadItem.Category.IsNullOrWhiteSpace())
            {
                trackedDownload.Warn("Download wasn't grabbed by Sonarr and not in a category, Skipping.");
                return;
            }

            if (!ValidatePath(trackedDownload))
            {
                return;
            }

            Series series = null;

            try
            {
                series = _parsingService.GetSeries(trackedDownload.DownloadItem.Title);
            }
            catch (MultipleSeriesFoundException)
            {
                // fork16 (option b, operator ruling): the download's title matches MULTIPLE library series and no layer
                // can verify which the content actually is. Do NOT auto-resolve via grab history - that would import an
                // assumption. Block VISIBLY for manual import.
                trackedDownload.Warn("Ambiguous title - multiple library matches; manual import required");
                SetStateToImportBlocked(trackedDownload);

                return;
            }

            if (series == null)
            {
                if (historyItem != null)
                {
                    series = _seriesService.GetSeries(historyItem.SeriesId);
                }

                if (series == null)
                {
                    trackedDownload.Warn("Series title mismatch; automatic import is not possible. Check the download troubleshooting entry on the wiki for common causes.");
                    SetStateToImportBlocked(trackedDownload);

                    return;
                }

                Enum.TryParse(historyItem.Data.GetValueOrDefault(EpisodeHistory.SERIES_MATCH_TYPE, SeriesMatchType.Unknown.ToString()), out SeriesMatchType seriesMatchType);
                Enum.TryParse(historyItem.Data.GetValueOrDefault(EpisodeHistory.RELEASE_SOURCE, ReleaseSourceType.Unknown.ToString()), out ReleaseSourceType releaseSource);

                // Show a warning if the release was matched by ID and the source is not interactive search
                if (seriesMatchType == SeriesMatchType.Id && releaseSource != ReleaseSourceType.InteractiveSearch)
                {
                    trackedDownload.Warn("Found matching series via grab history, but release was matched to series by ID. Automatic import is not possible. See the FAQ for details.");
                    SetStateToImportBlocked(trackedDownload);

                    return;
                }
            }

            // fork23 #3 (operator-commissioned): the series was resolved from the release title, but a year-less
            // title that matches ONE library series can still be the wrong show when the metadata SOURCE knows
            // more than one series with that bare title (e.g. "Pippi Longstocking" -> tvdb 82818 (1969) AND
            // 78508 (1997)). fork16 only catches ambiguity that already exists IN the library. Here we ask the
            // source: no year in the release AND >1 series share this bare title at the metadata provider ->
            // cannot safely resolve -> block for manual action rather than import silently into the wrong show.
            if (IsAmbiguousAtMetadataSource(trackedDownload.DownloadItem.Title))
            {
                trackedDownload.Warn("Ambiguous title - the release has no year and more than one series shares this title at the metadata source; manual import required");
                SetStateToImportBlocked(trackedDownload);

                return;
            }

            trackedDownload.State = TrackedDownloadState.ImportPending;
        }

        private bool IsAmbiguousAtMetadataSource(string releaseTitle)
        {
            var parsed = Parser.Parser.ParseTitle(releaseTitle);

            // Only the year-less shape is ambiguous; a release that states its year disambiguates itself.
            if (parsed?.SeriesTitleInfo == null || parsed.SeriesTitleInfo.Year > 0)
            {
                return false;
            }

            var bareTitle = parsed.SeriesTitleInfo.TitleWithoutYear;

            if (bareTitle.IsNullOrWhiteSpace())
            {
                return false;
            }

            var cleanTitle = bareTitle.CleanSeriesTitle();

            try
            {
                // Cached: source-side ambiguity of a title is stable, and Check re-runs for a blocked item every
                // refresh, so we must not hit the metadata provider each pass. Gated on the year-less shape above,
                // so the lookup only fires for the ambiguous minority.
                return _sourceAmbiguityCache.Get(cleanTitle, () => SourceHasMultipleSeriesNamed(bareTitle, cleanTitle), TimeSpan.FromHours(6));
            }
            catch (Exception ex)
            {
                // Metadata provider unreachable/errored: degrade to stock behaviour (do not block). The exception
                // leaves the cache unset, so it is retried next time rather than a failure being cached.
                _logger.Debug(ex, "Metadata-source ambiguity lookup failed for '{0}'; not blocking", bareTitle);

                return false;
            }
        }

        private bool SourceHasMultipleSeriesNamed(string bareTitle, string cleanTitle)
        {
            return _searchForNewSeries.SearchForNewSeries(bareTitle)
                                      .Where(s => s.Title.CleanSeriesTitle() == cleanTitle)
                                      .Select(s => s.TvdbId)
                                      .Distinct()
                                      .Count() > 1;
        }

        public void Import(TrackedDownload trackedDownload)
        {
            var pendingImport = PrepareImport(trackedDownload);
            ProbeImport(pendingImport);
            CompleteImport(pendingImport);
        }

        public PendingImport PrepareImport(TrackedDownload trackedDownload)
        {
            SetImportItem(trackedDownload);

            if (!ValidatePath(trackedDownload))
            {
                return new PendingImport(trackedDownload, PendingImportStatus.InvalidPath);
            }

            if (trackedDownload.RemoteEpisode == null)
            {
                return new PendingImport(trackedDownload, PendingImportStatus.RemoteEpisodeMissing);
            }

            return new PendingImport(trackedDownload, PendingImportStatus.ReadyToProbe, trackedDownload.ImportItem.OutputPath.FullPath);
        }

        public void ProbeImport(PendingImport pendingImport)
        {
            if (pendingImport == null || pendingImport.Status != PendingImportStatus.ReadyToProbe)
            {
                return;
            }

            var trackedDownload = pendingImport.TrackedDownload;

            pendingImport.Batch = _downloadedEpisodesImportService.DecidePath(pendingImport.OutputPath,
                ImportMode.Auto,
                trackedDownload.RemoteEpisode.Series,
                trackedDownload.ImportItem);
        }

        public void CompleteImport(PendingImport pendingImport)
        {
            if (pendingImport == null)
            {
                return;
            }

            var trackedDownload = pendingImport.TrackedDownload;

            switch (pendingImport.Status)
            {
                case PendingImportStatus.InvalidPath:
                    // ValidatePath already warned during preparation; nothing left to commit.
                    return;
                case PendingImportStatus.RemoteEpisodeMissing:
                    trackedDownload.Warn("Unable to parse download, automatic import is not possible.");
                    SetStateToImportBlocked(trackedDownload);
                    return;
            }

            // ReadyToProbe but the probe was abandoned on timeout (or never ran): leave the download
            // ImportPending for a future pass rather than importing an unprobed download.
            if (pendingImport.Batch == null)
            {
                return;
            }

            trackedDownload.State = TrackedDownloadState.Importing;

            // Re-validate the cheap DB-state specifications against the now-current database before
            // committing. The probe/decide phase ran concurrently across downloads against a pre-commit
            // snapshot, so a second download for an episode that an earlier commit in this same serial pass
            // already imported is rejected here instead of being double-imported.
            pendingImport.Batch.Decisions = _importDecisionMaker.RevalidateApprovedDecisions(pendingImport.Batch.Decisions, pendingImport.Batch.DownloadClientItem);

            var outputPath = pendingImport.OutputPath;
            var importResults = _downloadedEpisodesImportService.ImportDecidedBatch(pendingImport.Batch);

            if (VerifyImport(trackedDownload, importResults))
            {
                return;
            }

            trackedDownload.State = TrackedDownloadState.ImportPending;

            // fork20: this pass reached the import commit and did not import. Count consecutive import-commit
            // failures and, at MaxImportFailures, stop the arr's own eternal ImportPending<->ImportBlocked
            // re-commit loop (the undead shapes: PathTooLong during the move, source folder gone, nothing
            // eligible) by marking the download terminal (Check skips its revival above). Small-but-not-1
            // threshold so a transient failure that resolves within a few passes is never terminalized.
            //
            // fork26: set ONLY the terminal flag here and fall through to the normal handling below. fork20 also
            // Warn()ed a generic "N consecutive attempts" string and returned early, which OVERWROTE the real
            // import failure reason (e.g. "timeout waiting for mount files") and erased the diagnosis - that
            // disarmed the operator's reason-matching queue resolver, which can no longer tell a transient
            // failure (retry) from a dead release (blocklist). The attempt count is metadata about our retrying,
            // not a diagnosis, so it must never substitute for the reason. The handling below reports the REAL
            // error verbatim and blocks for manual action; the terminal flag still stops the eternal loop.
            const int maxImportFailures = 3;

            trackedDownload.ConsecutiveImportFailures++;

            if (trackedDownload.ConsecutiveImportFailures >= maxImportFailures)
            {
                trackedDownload.ImportFailedPermanently = true;
            }

            if (importResults.Empty())
            {
                trackedDownload.Warn("No files found are eligible for import in {0}", outputPath);

                return;
            }

            if (importResults.Count == 1)
            {
                var firstResult = importResults.First();

                if (_rejectedImportService.Process(trackedDownload, firstResult))
                {
                    // fork29: a warned (not failed) single-file rejection used to return here still ImportPending.
                    // ImportPending is imported again on every monitored-downloads pass without going through Check,
                    // so the fork20 terminal flag above never applied and the download was re-scanned and re-probed
                    // every minute forever. Block it like the multi-file path below, so Check governs the retry and
                    // stops it at the cap. A failed download (FailedPending) keeps its state.
                    if (trackedDownload.State == TrackedDownloadState.ImportPending)
                    {
                        trackedDownload.State = TrackedDownloadState.ImportBlocked;
                    }

                    return;
                }
            }

            var statusMessages = new List<TrackedDownloadStatusMessage>
                                 {
                                    new TrackedDownloadStatusMessage("One or more episodes expected in this release were not imported or missing from the release", new List<string>())
                                 };

            if (importResults.Any(c => c.Result != ImportResultType.Imported))
            {
                statusMessages.AddRange(
                    importResults
                        .Where(v => v.Result != ImportResultType.Imported && v.ImportDecision.LocalEpisode != null)
                        .OrderBy(v => v.ImportDecision.LocalEpisode.Path)
                        .Select(v =>
                            new TrackedDownloadStatusMessage(Path.GetFileName(v.ImportDecision.LocalEpisode.Path),
                                v.Errors)));
            }

            if (statusMessages.Any())
            {
                trackedDownload.Warn(statusMessages.ToArray());
                SetStateToImportBlocked(trackedDownload);
            }
        }

        public bool VerifyImport(TrackedDownload trackedDownload, List<ImportResult> importResults)
        {
            var allEpisodesImported = importResults.Where(c => c.Result == ImportResultType.Imported)
                                                   .SelectMany(c => c.ImportDecision.LocalEpisode.Episodes)
                                                   .Count() >= Math.Max(1,
                                          trackedDownload.RemoteEpisode.Episodes.Count);

            var historyItems = _historyService.FindByDownloadId(trackedDownload.DownloadItem.DownloadId)
                .OrderByDescending(h => h.Date)
                .ToList();

            var grabbedHistory = historyItems.Where(h => h.EventType == EpisodeHistoryEventType.Grabbed).ToList();
            var releaseInfo = grabbedHistory.Count > 0 ? new GrabbedReleaseInfo(grabbedHistory) : null;

            if (allEpisodesImported)
            {
                _logger.Debug("All episodes were imported for {0}", trackedDownload.DownloadItem.Title);
                trackedDownload.State = TrackedDownloadState.Imported;

                _eventAggregator.PublishEvent(new DownloadCompletedEvent(trackedDownload,
                    trackedDownload.RemoteEpisode.Series.Id,
                    importResults.Where(c => c.Result == ImportResultType.Imported).Select(c => c.EpisodeFile).ToList(),
                    releaseInfo));

                return true;
            }

            // Double check if all episodes were imported by checking the history if at least one
            // file was imported. This will allow the decision engine to reject already imported
            // episode files and still mark the download complete when all files are imported.

            // EDGE CASE: This process relies on EpisodeIds being consistent between executions, if a series is updated
            // and an episode is removed, but later comes back with a different ID then Sonarr will treat it as incomplete.
            // Since imports should be relatively fast and these types of data changes are infrequent this should be quite
            // safe, but commenting for future benefit.

            var atLeastOneEpisodeImported = importResults.Any(c => c.Result == ImportResultType.Imported);
            var allEpisodesImportedInHistory = _trackedDownloadAlreadyImported.IsImported(trackedDownload, historyItems);

            if (allEpisodesImportedInHistory)
            {
                var episodes = _episodeService.GetEpisodes(trackedDownload.RemoteEpisode.Episodes.Select(e => e.Id));

                // fork12: history says these episodes were imported, but if any of them currently has NO file on disk
                // (e.g. deleted by a MissingFromDisk wave after the original import), the "already imported" claim is
                // stale. Marking this fresh grab Imported here removes it WITHOUT importing, silently eating a re-grab
                // of a release whose files are gone. Leave it unmarked so the normal import pipeline processes it (its
                // AlreadyImportedSpecification correctly skips the already-imported check for episodes without a file).
                // A genuine duplicate is unaffected: its episodes still have their files.
                if (episodes.Any(e => !e.HasFile))
                {
                    _logger.Debug("History reports '{0}' already imported, but one or more of its episodes have no file on disk now; letting the import pipeline process the fresh grab instead of removing it", trackedDownload.DownloadItem.Title);
                    return false;
                }

                // Log different error messages depending on the circumstances, but treat both as fully imported, because that's the reality.
                // The second message shouldn't be logged in most cases, but continued reporting would indicate an ongoing issue.

                if (atLeastOneEpisodeImported)
                {
                    _logger.Debug("All episodes were imported in history for {0}", trackedDownload.DownloadItem.Title);
                }
                else
                {
                    _logger.ForDebugEvent()
                           .Message("No Episodes were just imported, but all episodes were previously imported, possible issue with download history.")
                           .Property("SeriesId", trackedDownload.RemoteEpisode.Series.Id)
                           .Property("DownloadId", trackedDownload.DownloadItem.DownloadId)
                           .Property("Title", trackedDownload.DownloadItem.Title)
                           .Property("Path", trackedDownload.ImportItem.OutputPath.ToString())
                           .WriteSentryWarn("DownloadHistoryIncomplete")
                           .Log();
                }

                var files = _mediaFileService.GetFiles(episodes.Select(e => e.EpisodeFileId).Where(i => i > 0).Distinct());

                trackedDownload.State = TrackedDownloadState.Imported;
                _eventAggregator.PublishEvent(new DownloadCompletedEvent(trackedDownload, trackedDownload.RemoteEpisode.Series.Id, files, releaseInfo));

                return true;
            }

            _logger.Debug("Not all episodes have been imported for the release '{0}'", trackedDownload.DownloadItem.Title);
            return false;
        }

        private void SetStateToImportBlocked(TrackedDownload trackedDownload)
        {
            trackedDownload.State = TrackedDownloadState.ImportBlocked;

            if (!trackedDownload.HasNotifiedManualInteractionRequired)
            {
                var grabbedHistories = _historyService.FindByDownloadId(trackedDownload.DownloadItem.DownloadId).Where(h => h.EventType == EpisodeHistoryEventType.Grabbed).ToList();

                trackedDownload.HasNotifiedManualInteractionRequired = true;

                var releaseInfo = grabbedHistories.Count > 0 ? new GrabbedReleaseInfo(grabbedHistories) : null;
                var manualInteractionEvent = new ManualInteractionRequiredEvent(trackedDownload, releaseInfo);

                _eventAggregator.PublishEvent(manualInteractionEvent);
            }
        }

        private void SetImportItem(TrackedDownload trackedDownload)
        {
            trackedDownload.ImportItem = _provideImportItemService.ProvideImportItem(trackedDownload.DownloadItem, trackedDownload.ImportItem);
        }

        private bool ValidatePath(TrackedDownload trackedDownload)
        {
            var downloadItemOutputPath = trackedDownload.ImportItem.OutputPath;

            if (downloadItemOutputPath.IsEmpty)
            {
                trackedDownload.Warn("Download doesn't contain intermediate path, Skipping.");
                return false;
            }

            if ((OsInfo.IsWindows && !downloadItemOutputPath.IsWindowsPath) ||
                (OsInfo.IsNotWindows && !downloadItemOutputPath.IsUnixPath))
            {
                trackedDownload.Warn("[{0}] is not a valid local path. You may need a Remote Path Mapping. Check the download troubleshooting entry on the wiki for details.", downloadItemOutputPath);
                return false;
            }

            return true;
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Pending;
using NzbDrone.Core.Lifecycle;
using NzbDrone.Core.MediaFiles.EpisodeImport;
using NzbDrone.Core.Messaging.Events;

namespace NzbDrone.Core.MediaFiles
{
    public interface IScanReapGuard
    {
        bool ReaperEnabled { get; }
        bool ShouldReap(string linkPath);
    }

    // fork5: gate for the dangling-symlink reaper (b) that lives in the DiskScanService size loop. This is a
    // DESTRUCTIVE feature (it deletes symlinks and marks the library file missing), so reaping is only ever
    // allowed when the storage backing the symlink target reads HEALTHY this pass. Health is derived per-link
    // by walking UP from the target toward the filesystem root and deciding at the FIRST ancestor that
    // exists: a populated ancestor means the backing storage is mounted and this one link's target really
    // went away (reap); an empty ancestor (a cleanly-unmounted mountpoint) or a faulting ancestor
    // (ENOTCONN/EIO transport fault) means the whole backing mount is down or degraded (never reap). There is
    // no configured storage root; the anchor is discovered by the walk.
    //
    // The ancestor probe MUST use an errno-preserving enumerate (GetFileSystemEntries ->
    // Directory.EnumerateFileSystemEntries), which THROWS DirectoryNotFoundException for an absent dir and
    // IOException for a transport fault. It must NOT use Directory.Exists / FolderExists / FolderEmpty: those
    // swallow every error and return false, so a faulting mount would look "absent" and the walk would escape
    // UP past the dead mountpoint into the populated host filesystem and reap the whole library.
    //
    // Knob (read once, lazily, cached for the process lifetime):
    //   REAP_DANGLING_SYMLINKS : bool, default FALSE. Master switch for the reaper. The operator sets it true
    //                            to enable; while unset the reaper no-ops.
    public class ScanReapGuard : IScanReapGuard, IHandle<ApplicationStartedEvent>
    {
        private const bool DEFAULT_REAP_ENABLED = false;

        // Ancestor state is cached per distinct dir for a short window so a shared ancestor (e.g. a 63k-entry
        // storage root) is probed at most once per dir per pass rather than once per file.
        private static readonly TimeSpan AncestorStateTtl = TimeSpan.FromSeconds(30);

        private readonly IDiskProvider _diskProvider;
        private readonly Logger _logger;

        private readonly ConcurrentDictionary<string, (AncestorState State, DateTime CheckedUtc)> _ancestorState = new ConcurrentDictionary<string, (AncestorState, DateTime)>();

        private readonly object _initLock = new object();
        private bool _initialized;
        private bool _reaperEnabled;

        public ScanReapGuard(IDiskProvider diskProvider, Logger logger)
        {
            _diskProvider = diskProvider;
            _logger = logger;
        }

        // Classification of a single ancestor directory as seen through an errno-preserving enumerate.
        private enum AncestorState
        {
            Absent,
            Populated,
            Empty,
            Faulting
        }

        public bool ReaperEnabled
        {
            get
            {
                EnsureInitialized();
                return _reaperEnabled;
            }
        }

        // Called when a tracked file's size read threw ENOENT (FileNotFoundException /
        // DirectoryNotFoundException). Returns true (caller reaps) ONLY when the reaper is enabled AND the
        // storage backing the link's target reads healthy via the ancestor walk-up. Reaps on the FIRST ENOENT
        // under healthy storage: no consecutive-pass wait, no strike counting.
        public bool ShouldReap(string linkPath)
        {
            EnsureInitialized();

            if (!_reaperEnabled)
            {
                return false;
            }

            var target = ResolveTarget(linkPath);

            return IsStorageHealthyByWalkUp(target);
        }

        public void Handle(ApplicationStartedEvent message)
        {
            EnsureInitialized();

            // Overlay-loaded proof: this line exists only in the patched core, so the wording is identical
            // across both forks and can be grepped to confirm the overlay loaded.
            _logger.Info("fork33 config: dangling-symlink reaper {0} (storage health via target walk-up, ENOENT-gap aware), cleanup empty-enum bail on, SQLITE_BUSY_TIMEOUT={1}ms, probe kill-on-timeout on (all spawn sites), IMPORT_PROBE_THREADS={2} IMPORT_PROBE_TIMEOUT={3}s IMPORT_PROBE_TIMEOUT_STRIKES={4}; DV enforcement: import gate + reliable remote re-probe + scan backstop (blocklist on exclusion); unparseable-media import refusal on, single-rejection import retry cap on, expired-cache sweep on, history paging index on, shared search episodes on, SABnzbd 503 grab pause on, PENDING_RETRY_LIMIT={5} PENDING_MAX_PER_EPISODE={6}",
                _reaperEnabled ? "ENABLED" : "disabled",
                ConnectionStringFactory.GetBusyTimeout(),
                ImportProbePool.GetDegreeOfParallelism(),
                (int)ImportProbePool.GetTimeout().TotalSeconds,
                ImportProbePool.GetTimeoutStrikes(),
                PendingReleaseService.RetryLimit,
                ProcessDownloadDecisions.MaxParkedPerEpisode);
        }

        private void EnsureInitialized()
        {
            if (_initialized)
            {
                return;
            }

            lock (_initLock)
            {
                if (_initialized)
                {
                    return;
                }

                _reaperEnabled = GetReaperEnabled();
                _initialized = true;
            }
        }

        // Resolves the absolute path the size read was actually pointing at, so the walk-up starts from the
        // real target. LinkTarget is non-throwing and does not follow the link; null means "not a symlink"
        // (a plain file that read ENOENT), in which case the file's own path is the target.
        private string ResolveTarget(string linkPath)
        {
            string linkTarget;

            try
            {
                linkTarget = new FileInfo(linkPath).LinkTarget;
            }
            catch (Exception ex)
            {
                _logger.Trace(ex, "Unable to read link target for {0}", linkPath);
                return null;
            }

            if (linkTarget == null)
            {
                return linkPath;
            }

            if (!Path.IsPathRooted(linkTarget))
            {
                var linkDir = Path.GetDirectoryName(linkPath);
                linkTarget = linkDir == null ? linkTarget : Path.Combine(linkDir, linkTarget);
            }

            return linkTarget;
        }

        // Walk UP from the target's parent looking for a POPULATED ancestor (healthy storage -> reap). Absent
        // ancestors are skipped. An empty ancestor is the ambiguous case: an emptied torrent dir (content gone,
        // storage healthy) vs a cleanly-unmounted mountpoint (storage gone). fork7 Path B disambiguates them by
        // whether an ENOENT gap was crossed to reach it (see the Empty case). A faulting ancestor
        // (ENOTCONN/EIO) always aborts. Stops BEFORE the filesystem/drive root and aborts if the walk reaches
        // it without anchoring.
        //
        // Path A (for a future FLAT layout, where a target sits directly in the mountpoint and Path B's no-gap
        // precondition would silently stop holding): compare a populated ancestor's st_dev to the container
        // host reference stat("/").st_dev (obtained at runtime, no config). Measured in-container topology
        // (radarr-debrid): storage/FUSE dev = 241, container root and /mnt = 203, so an unmounted mountpoint
        // drops 241 -> 203 and is distinguishable from a live mount with no topology assumption. Path A needs
        // P/Invoke stat; decypharr never produces a flat target, so Path B is correct for the current layout.
        private bool IsStorageHealthyByWalkUp(string target)
        {
            var dir = Path.GetDirectoryName(target);
            var sawAbsent = false;

            while (dir != null && Path.GetPathRoot(dir) != dir)
            {
                switch (ProbeAncestor(dir))
                {
                    case AncestorState.Absent:
                        sawAbsent = true;
                        dir = Path.GetDirectoryName(dir);
                        continue;
                    case AncestorState.Populated:
                        // Healthy storage; the file (or its whole torrent dir) genuinely went away -> reap.
                        return true;
                    case AncestorState.Empty:
                        // fork7 Path B: an empty ancestor reached with NO ENOENT gap below it is an emptied
                        // torrent dir (file gone, its directory and the storage above it still mounted) -> keep
                        // climbing to find the populated storage root and reap. An empty ancestor reached
                        // THROUGH an ENOENT gap is a cleanly-unmounted mountpoint (the torrent dir and __all__
                        // are gone before it) -> abort, reap nothing.
                        if (sawAbsent)
                        {
                            return false;
                        }

                        dir = Path.GetDirectoryName(dir);
                        continue;
                    case AncestorState.Faulting:
                        return false;
                }
            }

            return false;
        }

        private AncestorState ProbeAncestor(string dir)
        {
            var now = DateTime.UtcNow;

            if (_ancestorState.TryGetValue(dir, out var cached) && now - cached.CheckedUtc < AncestorStateTtl)
            {
                return cached.State;
            }

            var state = ClassifyAncestor(dir);
            _ancestorState[dir] = (state, now);

            return state;
        }

        // The critical safety point: this uses an errno-preserving enumerate. An absent dir throws
        // DirectoryNotFoundException / FileNotFoundException (ENOENT) and a transport fault throws IOException
        // (ENOTCONN/EIO). A swallowing existence check would report a faulting mount as absent and let the
        // walk escape up past the dead mountpoint into the populated host filesystem.
        private AncestorState ClassifyAncestor(string dir)
        {
            try
            {
                var hasEntry = _diskProvider.GetFileSystemEntries(dir).Any();
                return hasEntry ? AncestorState.Populated : AncestorState.Empty;
            }
            catch (DirectoryNotFoundException)
            {
                return AncestorState.Absent;
            }
            catch (FileNotFoundException)
            {
                return AncestorState.Absent;
            }
            catch (IOException)
            {
                return AncestorState.Faulting;
            }
            catch (UnauthorizedAccessException)
            {
                return AncestorState.Faulting;
            }
        }

        private static bool GetReaperEnabled()
        {
            var raw = Environment.GetEnvironmentVariable("REAP_DANGLING_SYMLINKS");

            if (bool.TryParse(raw, out var enabled))
            {
                return enabled;
            }

            return DEFAULT_REAP_ENABLED;
        }
    }
}

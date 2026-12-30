using System;
using System.Collections.Generic;
using System.Linq;
using NLog;

namespace NzbDrone.Core.Download
{
    public interface IDownloadClientGrabPauseService
    {
        HashSet<int> GetPausedClients();
        void RecordRefused(int downloadClientId);
        void RecordAccepted(int downloadClientId);
    }

    // fork33: growing pauses for a client that answers "can't take anything right now" (HTTP 503) to grabs.
    // DownloadClientStatusService can't hold this: such a client still answers its queue and history calls, and every
    // successful poll (once a minute) clears the back-off there. Only an accepted grab proves that it takes downloads again.
    // Kept in memory on purpose, after a restart the first grab simply finds out again.
    public class DownloadClientGrabPauseService : IDownloadClientGrabPauseService
    {
        private static readonly TimeSpan[] Pauses =
        {
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(15),
            TimeSpan.FromMinutes(30),
            TimeSpan.FromMinutes(60)
        };

        private readonly Dictionary<int, GrabPause> _pauses = new Dictionary<int, GrabPause>();
        private readonly Logger _logger;

        public DownloadClientGrabPauseService(Logger logger)
        {
            _logger = logger;
        }

        protected virtual DateTime UtcNow => DateTime.UtcNow;

        public HashSet<int> GetPausedClients()
        {
            lock (_pauses)
            {
                var now = UtcNow;

                return _pauses.Where(p => p.Value.Until > now).Select(p => p.Key).ToHashSet();
            }
        }

        public void RecordRefused(int downloadClientId)
        {
            lock (_pauses)
            {
                var now = UtcNow;
                var refusals = 0;

                if (_pauses.TryGetValue(downloadClientId, out var current))
                {
                    // Grabs that were already under way when the pause started (or manual ones) must not make it longer.
                    if (current.Until > now)
                    {
                        return;
                    }

                    refusals = current.Refusals;
                }

                var pause = Pauses[Math.Min(refusals, Pauses.Length - 1)];

                _pauses[downloadClientId] = new GrabPause { Refusals = refusals + 1, Until = now + pause };

                _logger.Warn("Download client {0} can't take downloads right now, holding automatic grabs for {1} minute(s)", downloadClientId, pause.TotalMinutes);
            }
        }

        public void RecordAccepted(int downloadClientId)
        {
            lock (_pauses)
            {
                if (_pauses.Remove(downloadClientId))
                {
                    _logger.Info("Download client {0} takes downloads again", downloadClientId);
                }
            }
        }

        private class GrabPause
        {
            public int Refusals { get; set; }
            public DateTime Until { get; set; }
        }
    }
}

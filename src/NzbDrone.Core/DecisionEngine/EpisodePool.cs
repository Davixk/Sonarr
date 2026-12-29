using System.Collections.Generic;
using System.Linq;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.DecisionEngine
{
    // fork32: lets every release evaluated by one search share the same Episode objects.
    //
    // Stock maps each release to freshly queried episodes, and the upgrade specifications then lazy load the EpisodeFile
    // of the episodes they compare, including the raw ffprobe JSON in MediaInfo (tens of KB per file). All of it stays
    // referenced by the decision until the whole search ends, and an anime season search keeps the results of one pass
    // per episode. Measured: 5,358 decisions held 9,356 file copies, and one 13 episode search peaked at 3.3 GB for a
    // series with 10 MB of distinct file data; sharing brings that to 240 MB (upstream #9471). Sharing also loads each
    // file once instead of once per release.
    //
    // The caller still queries the episodes for every release. An episode whose file or monitored state changed since
    // it was pooled replaces the pooled one, so a long search still compares against the current file.
    //
    // Not thread safe: a search evaluates its releases one at a time.
    public class EpisodePool
    {
        private readonly Dictionary<int, Episode> _episodes = new Dictionary<int, Episode>();

        public List<Episode> Share(List<Episode> episodes)
        {
            return episodes.Select(Share).ToList();
        }

        private Episode Share(Episode episode)
        {
            // Not a stored episode, so its id does not identify it.
            if (episode.Id == 0)
            {
                return episode;
            }

            if (_episodes.TryGetValue(episode.Id, out var pooled) &&
                pooled.EpisodeFileId == episode.EpisodeFileId &&
                pooled.Monitored == episode.Monitored)
            {
                return pooled;
            }

            _episodes[episode.Id] = episode;

            return episode;
        }
    }
}

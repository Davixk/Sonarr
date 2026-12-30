using System;

namespace NzbDrone.Core.Download.Clients
{
    // fork33: the client is reachable but says it can't take any download at the moment (HTTP 503).
    public class DownloadClientRefusingException : DownloadClientUnavailableException
    {
        public DownloadClientRefusingException(string message, Exception innerException, params object[] args)
            : base(message, innerException, args)
        {
        }
    }
}

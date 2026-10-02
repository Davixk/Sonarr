using System.IO;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.MediaFiles.EpisodeImport;
using NzbDrone.Core.MediaFiles.EpisodeImport.Specifications;
using NzbDrone.Core.MediaFiles.MediaInfo;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Core.Tv;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles.EpisodeImport.Specifications
{
    [TestFixture]
    public class ParseableMediaSpecificationFixture : CoreTest<ParseableMediaSpecification>
    {
        private const string Reason = "[matroska,webm] EBML header parsing failed; Invalid data found when processing input";

        private LocalEpisode _localEpisode;

        [SetUp]
        public void Setup()
        {
            var series = Builder<Series>.CreateNew()
                                        .With(s => s.SeriesType = SeriesTypes.Standard)
                                        .With(s => s.Path = Path.Combine(@"C:\Test\TV".AsOsAgnostic(), "The Fairly OddParents"))
                                        .Build();

            _localEpisode = new LocalEpisode
                            {
                                Path = @"C:\Test\Unsorted\The.Fairly.OddParents.S05E01.mkv".AsOsAgnostic(),
                                Episodes = Builder<Episode>.CreateListOfSize(1).Build().ToList(),
                                Series = series
                            };
        }

        [Test]
        public void should_reject_with_the_greppable_token_when_the_probe_proved_the_file_is_not_media()
        {
            _localEpisode.MediaInfo = null;
            _localEpisode.UnparseableReason = Reason;

            var result = Subject.IsSatisfiedBy(_localEpisode, null);

            result.Accepted.Should().BeFalse();
            result.Reason.Should().Be(ImportRejectionReason.UnparseableMedia);
            result.Message.Should().StartWith(ParseableMediaSpecification.RejectionToken);
            result.Message.Should().Contain(Reason);
        }

        // A null MediaInfo with no classification is a probe that merely failed (mount fault, timeout, disk image,
        // media info disabled): stock behaviour, never rejected here.
        [Test]
        public void should_accept_when_media_info_is_null_but_the_file_was_not_classified_unparseable()
        {
            _localEpisode.MediaInfo = null;
            _localEpisode.UnparseableReason = null;

            Subject.IsSatisfiedBy(_localEpisode, null).Accepted.Should().BeTrue();
        }

        [Test]
        public void should_accept_when_media_info_is_present()
        {
            _localEpisode.MediaInfo = Builder<MediaInfoModel>.CreateNew().Build();
            _localEpisode.UnparseableReason = Reason;

            Subject.IsSatisfiedBy(_localEpisode, null).Accepted.Should().BeTrue();
        }
    }
}

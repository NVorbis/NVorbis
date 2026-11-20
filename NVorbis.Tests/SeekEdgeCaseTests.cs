using System;
using System.IO;
using Xunit;

namespace NVorbis.Tests
{
    public class SeekEdgeCaseTests
    {
        private static string TestFile(string name) =>
            Path.Combine(AppContext.BaseDirectory, "TestFiles", name);

        // ── SeekOrigin.End ───────────────────────────────────────────────────

        [Fact]
        public void SeekTo_End_ZeroOffset_SeeksToEndOfStream()
        {
            using var reader = new VorbisReader(TestFile("3test.ogg"));
            long total = reader.TotalFrames;
            reader.SeekTo(0L, SeekOrigin.End);
            Assert.Equal(total, reader.FramePosition);
        }

        [Fact]
        public void SeekTo_End_PositiveOffset_SeeksToTotalMinusOffset()
        {
            using var reader = new VorbisReader(TestFile("3test.ogg"));
            long total = reader.TotalFrames;
            long offset = Math.Min(1000L, total);
            reader.SeekTo(offset, SeekOrigin.End);
            Assert.Equal(total - offset, reader.FramePosition);
        }

        [Fact]
        public void SeekTo_End_PositiveOffset_CanReadSamples()
        {
            using var reader = new VorbisReader(TestFile("3test.ogg"));
            long offset = Math.Min(1000L, reader.TotalFrames);
            reader.SeekTo(offset, SeekOrigin.End);
            var buf = new float[offset * reader.Channels];
            Assert.True(reader.ReadSamples(buf, 0, buf.Length) > 0);
        }

        // SeekOrigin.End turns the offset into the frame TotalFrames - offset, so the audio it must deliver
        // is the linear decode's tail -- sample for sample, ending exactly at TotalFrames. This is the
        // SeekOrigin.End twin of the tail-drain checks in Issue84RegressionTests, on fixtures chosen for the
        // position bookkeeping they exercise: a timeline that does not start at granule 0 (issue #35) and a
        // stream with granule holes (issue #39 family).
        [Theory]
        [InlineData("3test.ogg", 1)]
        [InlineData("3test.ogg", 100)]
        [InlineData("issue6test.ogg", 512)]
        [InlineData("resonite6488test.ogg", 2048)]
        public void SeekTo_End_Offset_DeliversTheLinearDecodeTail(string file, int back)
        {
            var path = TestFile(file);
            var linear = SeekFidelity.LinearDecode(path, out var ch);
            long total = linear.Length / ch;

            using var reader = new VorbisReader(path);
            reader.ClipSamples = false;
            reader.SeekTo(back, SeekOrigin.End);
            Assert.Equal(total - back, reader.FramePosition);

            var buf = new float[back * ch];
            var got = 0;
            int n;
            while (got < buf.Length && (n = reader.ReadSamples(buf, got, buf.Length - got)) > 0) got += n;
            Assert.Equal(buf.Length, got);
            Assert.Equal(total, reader.FramePosition);
            // IsEndOfStream is latched by the read that ASKS past the end, so the tail read that fills the
            // caller's buffer exactly is not it: the next read returns 0 and is the one that reports EOS.
            Assert.Equal(0, reader.ReadSamples(buf, 0, buf.Length));
            Assert.True(reader.IsEndOfStream);
            for (var i = 0; i < buf.Length; i++)
            {
                var diff = Math.Abs(linear[(total - back) * ch + i] - buf[i]);
                Assert.True(diff < 1e-5f, $"frame {(total - back) + i / ch}: linear {linear[(total - back) * ch + i]} vs seeked {buf[i]}");
            }
        }

        // ── The granule one past the last sample ───────────────────────────────────

        // Seeking to the stream's end granule asks for the sample at the stream's end: there is no such
        // sample, so the answer is "stop at the end" -- position TotalFrames, reads return 0, IsEndOfStream.
        // That is what a seek one granule further already did, on a different branch of the page lookup.
        // Reaching the last granule walks the pages forward; the walk ran out of pages and handed back the
        // index AFTER the last page, the packet walk failed to read that page, and
        // InvalidDataException "Could not get found page?!" came straight out of VorbisReader.SeekTo.
        //
        // The target is taken from the file's own page table, not from this reader's TotalFrames, and the
        // reader is fresh: that is the shape that reaches the walk.  Asking TotalFrames first forces the
        // container's full page scan, which makes the same seek take the "last page, all pages read"
        // branch; a player that learned the length from container metadata (a stored loop point, a
        // duration from an external tool) seeks on a reader that has read the first pages only, and hit
        // the walk.  Single-data-page fixtures take the begin-of-stream shortcut and never enter it, which
        // is why only multi-page fixtures are listed.
        [Theory]
        [InlineData("3test.ogg")]
        [InlineData("issue6test.ogg")]
        [InlineData("largefirstpage.ogg")]
        [InlineData("resonite6488test.ogg")]
        public void SeekTo_EndGranule_LandsAtEndAndReadsNothing(string file)
        {
            var path = TestFile(file);
            var endGranule = OggPageTable.Read(path).LastGranule;

            using var reader = new VorbisReader(path);
            reader.ClipSamples = false;
            var buf = new float[reader.Channels * 16];

            reader.SeekTo(endGranule, SeekOrigin.Begin);   // fresh reader: only the first pages are read

            Assert.Equal(reader.TotalFrames, reader.FramePosition);
            Assert.Equal(0, reader.ReadSamples(buf, 0, buf.Length));
            Assert.True(reader.IsEndOfStream);
        }

        // ── Negative resulting position ──────────────────────────────────────

        [Fact]
        public void SeekTo_Begin_NegativePosition_Throws()
        {
            using var reader = new VorbisReader(TestFile("3test.ogg"));
            Assert.Throws<ArgumentOutOfRangeException>(() => reader.SeekTo(-1L, SeekOrigin.Begin));
        }

        [Fact]
        public void SeekTo_End_OffsetBeyondTotal_Throws()
        {
            using var reader = new VorbisReader(TestFile("3test.ogg"));
            long overflow = reader.TotalFrames + 1;
            Assert.Throws<ArgumentOutOfRangeException>(() => reader.SeekTo(overflow, SeekOrigin.End));
        }

        [Fact]
        public void SeekTo_Current_NegativeDelta_Throws()
        {
            using var reader = new VorbisReader(TestFile("3test.ogg"));
            Assert.Throws<ArgumentOutOfRangeException>(() => reader.SeekTo(-1L, SeekOrigin.Current));
        }

        // ── FramePosition property setter ───────────────────────────────────

        [Fact]
        public void FramePosition_Setter_UpdatesPosition()
        {
            using var reader = new VorbisReader(TestFile("3test.ogg"));
            reader.FramePosition = 1000L;
            Assert.Equal(1000L, reader.FramePosition);
        }

        [Fact]
        public void FramePosition_Setter_CanReadSamples()
        {
            using var reader = new VorbisReader(TestFile("3test.ogg"));
            reader.FramePosition = 500L;
            var buf = new float[reader.SampleRate * reader.Channels];
            Assert.True(reader.ReadSamples(buf, 0, buf.Length) > 0);
        }

        // ── TimePosition property setter ─────────────────────────────────────

        [Fact]
        public void TimePosition_Setter_UpdatesPosition()
        {
            using var reader = new VorbisReader(TestFile("3test.ogg"));
            var target = TimeSpan.FromSeconds(1);
            reader.TimePosition = target;
            // position may be slightly off due to rounding to nearest packet boundary
            Assert.True(Math.Abs((reader.TimePosition - target).TotalSeconds) < 0.1,
                $"Expected ~1s but got {reader.TimePosition.TotalSeconds:F3}s");
        }

        [Fact]
        public void TimePosition_Getter_ReflectsFramePosition()
        {
            using var reader = new VorbisReader(TestFile("3test.ogg"));
            reader.SeekTo(1000L, SeekOrigin.Begin);
            double expected = 1000.0 / reader.SampleRate;
            Assert.True(Math.Abs(reader.TimePosition.TotalSeconds - expected) < 1e-6,
                $"TimePosition {reader.TimePosition.TotalSeconds} != expected {expected}");
        }

        // ── SeekTo(TimeSpan, SeekOrigin) overload ────────────────────────────

        [Fact]
        public void SeekTo_TimeSpan_Begin_SeeksCorrectly()
        {
            using var reader = new VorbisReader(TestFile("3test.ogg"));
            reader.SeekTo(TimeSpan.FromSeconds(1), SeekOrigin.Begin);
            Assert.True(Math.Abs((reader.TimePosition - TimeSpan.FromSeconds(1)).TotalSeconds) < 0.1);
        }

        [Fact]
        public void SeekTo_TimeSpan_Current_AdvancesPosition()
        {
            using var reader = new VorbisReader(TestFile("3test.ogg"));
            reader.SeekTo(TimeSpan.FromSeconds(1), SeekOrigin.Begin);
            var before = reader.FramePosition;
            reader.SeekTo(TimeSpan.FromSeconds(1), SeekOrigin.Current);
            Assert.True(reader.FramePosition > before);
        }

        [Fact]
        public void SeekTo_TimeSpan_End_SeeksFromEnd()
        {
            using var reader = new VorbisReader(TestFile("3test.ogg"));
            long total = reader.TotalFrames;
            reader.SeekTo(TimeSpan.Zero, SeekOrigin.End);
            Assert.Equal(total, reader.FramePosition);
        }
    }
}

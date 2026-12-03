using System;
using System.IO;
using Xunit;

namespace NVorbis.Tests
{
    // Regression tests for issue #84: "Reads return frames past the end of the stream after seeking
    // into its last packet".
    //
    // Repro from the report (2test.ogg, 315790 frames): seek to TotalFrames - 100, ask for 256 frames,
    // get 256 back and end up at FramePosition 315946 > TotalFrames.
    //
    // Cause: ReadNextPacket trims the stream's last packet with
    //     actualEnd = _currentPosition + bufferedSamples + validLen - startIndex
    // and SeekTo called ResetDecoder() (which zeroes _currentPosition), read the pre-roll and the
    // target packet, and only assigned _currentPosition = framePosition afterwards. So for a target
    // packet at the end of the stream that measure started at the beginning of the stream, the
    // over-count came out >= 0, nothing was trimmed, and the untrimmed tail of the last packet
    // (the MDCT right-overlap no following packet consumes) was emitted past the stream's end.
    //
    // A linear decode is the oracle: it stops at TotalFrames, and a seeked read that ends at
    // TotalFrames must return the same samples and no more.
    public class Issue84RegressionTests
    {
        private static string TestFile(string name) =>
            Path.Combine(AppContext.BaseDirectory, "TestFiles", name);

        [Theory]
        [InlineData("2test.ogg", 100)]   // the issue's own repro
        [InlineData("1test.ogg", 40)]
        [InlineData("pop-2.ogg", 30)]
        [InlineData("3test.ogg", 200)]
        [InlineData("largefirstpage.ogg", 128)]
        // The clamp's measure is `TotalFrames - (_currentPosition + count / _channels)`, so it is only as
        // good as the position the seek left behind. issue6test.ogg's timeline starts at granule 63 (the
        // _granuleOffset path, issue #35) and resonite6488test.ogg's has holes (issue #39 family): on both,
        // a seeked drain must stop at the same TotalFrames a linear decode stops at, not drift by the
        // offset, the hole, or one block.
        [InlineData("issue6test.ogg", 100)]
        [InlineData("resonite6488test.ogg", 300)]
        public void SeekNearEnd_ReadPastTheEnd_StopsAtTotalFrames(string file, int framesWanted)
        {
            var path = TestFile(file);

            // oracle: the linear decode, which by definition stops at the stream's end
            using (var linear = new VorbisReader(path))
            {
                linear.ClipSamples = false;
                var ch = linear.Channels;
                Assert.Equal((int)(linear.TotalFrames * ch), linear.ReadSamples(new float[linear.TotalFrames * ch], 0, (int)(linear.TotalFrames * ch)));
            }

            using var reader = new VorbisReader(path);
            reader.ClipSamples = false;
            var channels = reader.Channels;
            var total = reader.TotalFrames;

            reader.SeekTo(total - framesWanted, SeekOrigin.Begin);
            // One call, asking for every remaining frame: a single Read must deliver the whole tail (the
            // point of the clamp is that the read STOPS there, too -- a short read is as much a symptom as
            // an over-long one).
            // Room past the tail, so an over-long read shows up as got > framesWanted instead of being capped.
            var buf = new float[(framesWanted + 256) * channels];
            var got = reader.ReadSamples(buf, 0, buf.Length);

            Assert.Equal(framesWanted * channels, got);
            Assert.Equal(total, reader.FramePosition);
        }

        // The frames a seeked tail read returns must be the stream's real last frames, not a shifted
        // window, and the tail must line up with the linear decode sample-for-sample.
        [Theory]
        [InlineData("2test.ogg", 100)]
        [InlineData("resonite6488test.ogg", 300)]
        public void SeekNearEnd_TailSamples_MatchLinearDecode(string file, int framesWanted)
        {
            var path = TestFile(file);

            float[] linear;
            int ch;
            using (var l = new VorbisReader(path))
            {
                l.ClipSamples = false;
                ch = l.Channels;
                linear = new float[l.TotalFrames * ch];
                var read = 0;
                int n;
                while (read < linear.Length && (n = l.ReadSamples(linear, read, linear.Length - read)) > 0) read += n;
                Assert.Equal(linear.Length, read);
            }

            using var reader = new VorbisReader(path);
            reader.ClipSamples = false;
            var total = reader.TotalFrames;
            Assert.Equal(linear.Length / ch, total);

            reader.SeekTo(total - framesWanted, SeekOrigin.Begin);
            var buf = new float[framesWanted * ch];
            var got = 0;
            int n2;
            while (got < buf.Length && (n2 = reader.ReadSamples(buf, got, buf.Length - got)) > 0) got += n2;

            Assert.Equal(buf.Length, got);
            Assert.Equal(total, reader.FramePosition);
            for (var i = 0; i < buf.Length; i++)
            {
                var want = linear[(int)(total - framesWanted) * ch + i];
                Assert.True(Math.Abs(want - buf[i]) < 1e-4f, $"frame {i / ch}: linear {want} vs seeked {buf[i]}");
            }
        }
    }
}

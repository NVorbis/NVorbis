using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace NVorbis.Tests
{
    public class TruncatedStreamTests
    {
        private static string TestFile(string name) =>
            Path.Combine(AppContext.BaseDirectory, "TestFiles", name);

        [Fact]
        public void EmptyStream_ThrowsArgumentException()
        {
            using var ms = new MemoryStream(Array.Empty<byte>());
            Assert.Throws<ArgumentException>(() => new VorbisReader(ms, closeOnDispose: false));
        }

        [Fact]
        public void RandomBytes_ThrowsArgumentException()
        {
            var noise = new byte[512];
            new Random(42).NextBytes(noise);
            using var ms = new MemoryStream(noise);
            Assert.Throws<ArgumentException>(() => new VorbisReader(ms, closeOnDispose: false));
        }

        [Fact]
        public void TruncatedStream_AfterHeaders_ReturnsSomeSamples()
        {
            // Cut the file to 25% of its length; headers are still intact so
            // construction succeeds, but decoding stops before the real EOS.
            var bytes = File.ReadAllBytes(TestFile("3test.ogg"));
            var truncated = new byte[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, truncated, 0, truncated.Length);

            using var ms = new MemoryStream(truncated);
            using var reader = new VorbisReader(ms, closeOnDispose: false);

            var buf = new float[4096];
            int total = 0, count;
            while ((count = reader.ReadSamples(buf, 0, buf.Length)) > 0)
                total += count;

            Assert.True(total > 0, "Expected audio samples before the truncation point");
        }

        [Fact]
        public void TruncatedStream_AfterHeaders_FewerSamplesThanFullFile()
        {
            var bytes = File.ReadAllBytes(TestFile("3test.ogg"));

            long fullSamples = CountSamples(bytes, bytes.Length);
            long halfSamples = CountSamples(bytes, bytes.Length / 2);

            Assert.True(halfSamples < fullSamples,
                "Truncated stream should yield fewer samples than the complete file");
        }

        [Fact]
        public void TruncatedStream_ReadAfterEos_ReturnsZero()
        {
            var bytes = File.ReadAllBytes(TestFile("3test.ogg"));
            var truncated = new byte[bytes.Length / 4];
            Buffer.BlockCopy(bytes, 0, truncated, 0, truncated.Length);

            using var ms = new MemoryStream(truncated);
            using var reader = new VorbisReader(ms, closeOnDispose: false);

            var buf = new float[4096];
            while (reader.ReadSamples(buf, 0, buf.Length) > 0) { }

            // After exhausting a truncated stream, further reads must return 0.
            Assert.Equal(0, reader.ReadSamples(buf, 0, buf.Length));
        }

        [Fact]
        public void FullFile_TotalFramesMatchesActualRead()
        {
            using var reader = new VorbisReader(TestFile("3test.ogg"));
            long declared = reader.TotalFrames;

            var buf = new float[4096];
            long actual = 0;
            int count;
            while ((count = reader.ReadSamples(buf, 0, buf.Length)) > 0)
                actual += count / reader.Channels;

            Assert.Equal(declared, actual);
        }

        // ── Seeking in a truncated stream ────────────────────────────────────
        //
        // The tests above cut at a byte fraction and only read forward, which is the shape the original
        // reports described.  Seeking is the shape that broke: cut at a PAGE boundary with the EOS page
        // dropped, the last kept page's last packet is a continuation whose remaining pages never arrive.
        // The linear decode never asks for that packet (GetNextPacket reports "no packet", the decode
        // stops at the page boundary, and TotalFrames -- the last page's granule -- is exactly what it
        // emits), so the file plays fine from the front.  A seek inside that last page made the container's
        // granule walk build that same packet to count its granules, walk off the end of the stream looking
        // for the continuation, and throw InvalidDataException "Could not find end of continuation!"
        // straight out of VorbisReader.SeekTo.
        //
        // A packet's granule count comes from its header, which is in the part that IS present, and a
        // page's granule position counts only the packets that end in it, so the granule math is exact
        // with the missing tail ignored: seeking inside a truncated stream must deliver the audio that
        // exists, and stop at the same TotalFrames the linear decode stops at.

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(100)]
        [InlineData(2048)]
        public void TruncatedStream_SeekNearEnd_ThenDrain_StopsAtTheTruncatedEnd(int framesWanted)
        {
            var (truncated, _) = TruncateBeforeEosPage("3test.ogg");

            float[] linear;
            int ch;
            long total;
            using (var l = new VorbisReader(new MemoryStream(truncated, writable: false), closeOnDispose: false))
            {
                l.ClipSamples = false;
                ch = l.Channels;
                total = l.TotalFrames;
                linear = new float[total * ch];
                var read = 0;
                int n;
                while (read < linear.Length && (n = l.ReadSamples(linear, read, linear.Length - read)) > 0) read += n;
                Assert.Equal(linear.Length, read);   // the linear decode stops exactly at TotalFrames
            }

            using var reader = new VorbisReader(new MemoryStream(truncated, writable: false), closeOnDispose: false);
            reader.ClipSamples = false;
            reader.SeekTo(total - framesWanted, SeekOrigin.Begin);

            var buf = new float[framesWanted * ch];
            var got = 0;
            int c;
            while (got < buf.Length && (c = reader.ReadSamples(buf, got, buf.Length - got)) > 0) got += c;

            // The drain clamp must stop at the same end for a seeked reader as for a linear one.
            Assert.Equal(buf.Length, got);
            Assert.Equal(total, reader.FramePosition);
            // IsEndOfStream is latched by the read that ASKS past the end, so the tail read that fills the
            // caller's buffer exactly is not it: the next read returns 0 and is the one that reports EOS.
            Assert.Equal(0, reader.ReadSamples(buf, 0, buf.Length));
            Assert.True(reader.IsEndOfStream);
            for (var i = 0; i < buf.Length; i++)
            {
                var want = linear[(total - framesWanted) * ch + i];
                Assert.True(Math.Abs(want - buf[i]) < 1e-4f, $"frame {i / ch}: linear {want} vs seeked {buf[i]}");
            }
        }

        [Fact]
        public void TruncatedStream_SeekToEveryPageBoundary_DeliversLinearDecodeSamples()
        {
            var (truncated, pageEndGranules) = TruncateBeforeEosPage("3test.ogg");

            float[] linear;
            int ch;
            long total;
            using (var l = new VorbisReader(new MemoryStream(truncated, writable: false), closeOnDispose: false))
            {
                l.ClipSamples = false;
                ch = l.Channels;
                total = l.TotalFrames;
                linear = new float[total * ch];
                var read = 0;
                int n;
                while (read < linear.Length && (n = l.ReadSamples(linear, read, linear.Length - read)) > 0) read += n;
                Assert.Equal(linear.Length, read);
            }

            var targets = new SortedSet<long>();
            foreach (var g in pageEndGranules) { if (g - 1 >= 0 && g - 1 < total) targets.Add(g - 1); if (g / 2 < total) targets.Add(g / 2); }
            Assert.True(targets.Count >= 8, "expected a multi-page fixture to give a useful set of targets");

            using var reader = new VorbisReader(new MemoryStream(truncated, writable: false), closeOnDispose: false);
            reader.ClipSamples = false;
            foreach (var target in targets)
            {
                reader.SeekTo(target, SeekOrigin.Begin);
                var landed = reader.FramePosition;
                Assert.True(landed >= target && landed <= total, $"seek to {target} landed at {landed} (total {total})");

                var want = (int)Math.Min(64, total - landed) * ch;
                var probe = new float[want];
                var got = 0;
                int c;
                while (got < want && (c = reader.ReadSamples(probe, got, want - got)) > 0) got += c;
                Assert.Equal(want, got);
                for (var i = 0; i < want; i++)
                {
                    var diff = Math.Abs(linear[landed * ch + i] - probe[i]);
                    Assert.True(diff < 1e-5f, $"seek to {target} (landed {landed}) frame {i / ch}: linear {linear[landed * ch + i]} vs seeked {probe[i]}");
                }
            }
        }

        [Fact]
        public void TruncatedStream_SeekAtAndPastTheTruncatedEnd_LandsAtEndAndReadsNothing()
        {
            var (truncated, _) = TruncateBeforeEosPage("3test.ogg");
            using var reader = new VorbisReader(new MemoryStream(truncated, writable: false), closeOnDispose: false);
            reader.ClipSamples = false;
            var total = reader.TotalFrames;
            var buf = new float[reader.Channels * 16];

            // The last page's granule is the truncated stream's declared end; the sample at that granule
            // does not exist, so these are all "stop at the end" seeks, not errors.
            foreach (var target in new[] { total, total + 1, total + 1000, total * 3 })
            {
                reader.SeekTo(target, SeekOrigin.Begin);
                Assert.Equal(total, reader.FramePosition);
                Assert.Equal(0, reader.ReadSamples(buf, 0, buf.Length));
                Assert.True(reader.IsEndOfStream);
            }

            // ...and the last sample that does exist is delivered.
            reader.SeekTo(total - 1, SeekOrigin.Begin);
            Assert.Equal(reader.Channels, reader.ReadSamples(buf, 0, reader.Channels));
            Assert.Equal(total, reader.FramePosition);
        }

        // A cut live recording: no EOS page, and the last page ends on a COMPLETE packet (or mid-packet, the
        // 3test row: there the seek walks used to look for the missing continuation page). On a fresh reader
        // (no TotalFrames, so the page scan is not marked complete) a seek just short of the end reads the
        // last page; a seek to its exact granule then hit FindPage's "last read page ends on the target"
        // branch, which answered one page past the last and threw "Could not get found page?!". That
        // granule is the stream's end, so it must land there and read nothing, as a cold seek does.
        [Theory]
        [InlineData("2test.ogg", false)]
        [InlineData("issue40test.ogg", false)]
        [InlineData("3test.ogg", true)]
        public void StreamCutBeforeEos_SeekNearEndThenToEnd_LandsAtEnd(string file, bool endsMidPacket)
        {
            var (truncated, pageEndGranules) = TruncateBeforeEosPage(file, endsMidPacket);
            var end = pageEndGranules[pageEndGranules.Length - 1];

            using var reader = new VorbisReader(new MemoryStream(truncated, writable: false), closeOnDispose: false);
            var buf = new float[reader.Channels * 16];
            reader.SeekTo(end - 1, SeekOrigin.Begin);
            reader.SeekTo(end, SeekOrigin.Begin);

            Assert.Equal(end, reader.FramePosition);
            Assert.Equal(0, reader.ReadSamples(buf, 0, buf.Length));
            Assert.Equal(end, reader.TotalFrames);
        }

        /// <summary>
        /// The bytes of <paramref name="file"/> up to (not including) its EOS page -- a stream that ends
        /// mid-packet and never says "end of stream" -- plus every kept page's end granule.  Asserts that
        /// the page the cut falls on really does end on an unfinished packet (lacing value 255), so these
        /// tests cannot silently stop testing the bug they were written for.
        /// </summary>
        private static (byte[] truncated, long[] pageEndGranules) TruncateBeforeEosPage(string file, bool endsMidPacket = true)
        {
            var bytes = File.ReadAllBytes(TestFile(file));
            var granules = new List<long>();
            uint? serial = null;
            int pos = 0, lastDataPageStart = -1, lastDataPageSegments = 0;
            while (pos + 27 <= bytes.Length && bytes[pos] == 'O' && bytes[pos + 1] == 'g' && bytes[pos + 2] == 'g' && bytes[pos + 3] == 'S')
            {
                var flags = bytes[pos + 5];
                var granule = BitConverter.ToInt64(bytes, pos + 6);
                var pageSerial = BitConverter.ToUInt32(bytes, pos + 14);
                int segments = bytes[pos + 26];
                int body = 0;
                for (var i = 0; i < segments; i++) body += bytes[pos + 27 + i];
                serial ??= pageSerial;
                if (pageSerial == serial.Value)
                {
                    if ((flags & 0x04) != 0)
                    {
                        Assert.True(lastDataPageStart >= 0, "fixture has no data page before the EOS page");
                        // the last kept page must end on an unfinished packet (lacing 255), or a complete one (< 255)
                        var lastLacing = bytes[lastDataPageStart + 27 + lastDataPageSegments - 1];
                        Assert.Equal(endsMidPacket, lastLacing == 255);
                        var truncated = new byte[pos];
                        Buffer.BlockCopy(bytes, 0, truncated, 0, pos);
                        return (truncated, granules.ToArray());
                    }
                    if (granule > 0) { granules.Add(granule); lastDataPageStart = pos; lastDataPageSegments = segments; }
                }
                pos += 27 + segments + body;
            }
            throw new InvalidOperationException($"{file}: no EOS page found");
        }

        private static long CountSamples(byte[] source, int length)
        {
            var truncated = new byte[length];
            Buffer.BlockCopy(source, 0, truncated, 0, length);
            using var ms = new MemoryStream(truncated);
            using var reader = new VorbisReader(ms, closeOnDispose: false);
            var buf = new float[4096];
            long total = 0;
            int count;
            while ((count = reader.ReadSamples(buf, 0, buf.Length)) > 0)
                total += count / reader.Channels;
            return total;
        }
    }
}

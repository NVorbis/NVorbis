using System;
using System.IO;
using Xunit;

namespace NVorbis.Tests
{
    // Regression tests for Yellow-Dog-Man/Resonite-Issues#6488: a user-submitted .ogg clip that
    // deadlocked Resonite's audio engine while generating a waveform preview. The clip carries the
    // same class of granule-timeline defect as issue #39 (a real hole, not corruption); before that
    // fix, seeking into the hole threw "GranulePos mismatch" from PacketProvider.FindPacket, which
    // Resonite's waveform generator (many small seeked reads spread across the file) hit reliably.
    public class Issue6488RegressionTests
    {
        private const string FixtureName = "resonite6488test.ogg";
        private static string TestFile(string name) =>
            Path.Combine(AppContext.BaseDirectory, "TestFiles", name);

        // Hang guard: a seek loop that spins would otherwise hang the whole run; the shared
        // SeekFidelity.WithTimeout bound the wait and reports the hang as a failed test.
        private const int WatchdogMs = 15000;
        private static void WithinWatchdog(Action body) => SeekFidelity.WithTimeout(() => { body(); return 0; }, WatchdogMs);

        [Fact]
        public void RandomSeek_Fuzz_DoesNotHangOrThrow()
        {
            WithinWatchdog(() =>
            {
                const int seed = 6488;
                const int iterations = 1000;
                var rand = new Random(seed);

                using var reader = new VorbisReader(TestFile(FixtureName));
                long total = reader.TotalFrames;
                var buf = new float[reader.Channels * 4096];

                for (int i = 0; i < iterations; i++)
                {
                    // Mix uniform-random targets with edge-biased targets (start, end, near-EOS tail).
                    long target;
                    switch (rand.Next(4))
                    {
                        case 0: target = 0; break;
                        case 1: target = Math.Max(0, total - rand.Next(1, 200)); break;
                        default: target = (long)(rand.NextDouble() * total); break;
                    }

                    reader.SeekTo(target, SeekOrigin.Begin);
                    Assert.True(reader.FramePosition >= target);
                    reader.ReadSamples(buf, 0, rand.Next(1, buf.Length + 1));
                }
            });
        }

        [Fact]
        public void RandomSeek_RepeatedTailReSeek_DoesNotHang()
        {
            WithinWatchdog(() =>
            {
                using var reader = new VorbisReader(TestFile(FixtureName));
                long target = Math.Max(0, reader.TotalFrames - 40);
                var buf = new float[reader.Channels * 4096];

                for (int i = 0; i < 10; i++)
                {
                    reader.SeekTo(target, SeekOrigin.Begin);
                    reader.ReadSamples(buf, 0, buf.Length);
                }
            });
        }

        // Mimics Resonite's AudioWaveformTexture: many small seeked reads spread evenly across
        // the file, which is exactly the access pattern that surfaced the GranulePos mismatch.
        [Fact]
        public void WaveformStyleScan_DoesNotThrow()
        {
            using var reader = new VorbisReader(TestFile(FixtureName));
            long total = reader.TotalFrames;

            const int buckets = 512;
            var buf = new float[reader.Channels];
            for (int i = 0; i < buckets; i++)
            {
                long pos = total * i / buckets;
                reader.SeekTo(pos, SeekOrigin.Begin);
                reader.ReadSamples(buf, 0, buf.Length);
            }
        }

        [Fact]
        public void LinearDecode_DoesNotThrow()
        {
            using var reader = new VorbisReader(TestFile(FixtureName));
            var buf = new float[reader.Channels * 4096];
            long total = 0;
            int count;
            while ((count = reader.ReadSamples(buf, 0, buf.Length)) > 0)
            {
                total += count;
            }
            Assert.Equal(reader.TotalFrames * reader.Channels, total);
        }
    }
}

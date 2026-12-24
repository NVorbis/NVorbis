using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace NVorbis.Tests
{
    public class MdctTests
    {
        // Smallest legal Vorbis block size; keeps test execution fast.
        private const int N = 64;

        private static float[] MakeInput(int n, float seed = 1f)
        {
            var buf = new float[n];
            for (int i = 0; i < n; i++)
                buf[i] = (float)Math.Sin(seed * (i + 1));
            return buf;
        }

        private static float[] RunReverse(int n, float seed = 1f)
        {
            var mdct = new Mdct();
            var buf = MakeInput(n, seed);
            mdct.Reverse(buf, n);
            return buf;
        }

        // Item 7: repeated calls must produce identical results (buffer reuse must not bleed state)
        [Fact]
        public void Reverse_RepeatedCalls_ProduceSameResult()
        {
            var mdct = new Mdct();

            var buf1 = MakeInput(N);
            var buf2 = MakeInput(N);

            mdct.Reverse(buf1, N);
            mdct.Reverse(buf2, N);

            Assert.Equal(buf1, buf2);
        }

        // Item 7: alternating between two block sizes must not corrupt results
        [Fact]
        public void Reverse_AlternatingBlockSizes_ProducesConsistentResults()
        {
            var mdct = new Mdct();
            const int N2 = 128;

            var small1 = MakeInput(N);
            var large1 = MakeInput(N2);
            mdct.Reverse(small1, N);
            mdct.Reverse(large1, N2);

            var small2 = MakeInput(N);
            var large2 = MakeInput(N2);
            mdct.Reverse(small2, N);
            mdct.Reverse(large2, N2);

            Assert.Equal(small1, small2);
            Assert.Equal(large1, large2);
        }

        // Item 8 + item 7: concurrent calls on the same Mdct instance must not corrupt results
        [Fact]
        public void Reverse_ConcurrentCalls_ProduceCorrectIndependentResults()
        {
            var mdct = new Mdct();

            // Compute reference output single-threaded.
            var reference = RunReverse(N);

            const int threadCount = 8;
            var results = new float[threadCount][];
            var errors = new Exception[threadCount];

            var barrier = new Barrier(threadCount);
            var threads = Enumerable.Range(0, threadCount).Select(i => new Thread(() =>
            {
                try
                {
                    var buf = MakeInput(N);
                    barrier.SignalAndWait(); // all threads start Reverse simultaneously
                    mdct.Reverse(buf, N);
                    results[i] = buf;
                }
                catch (Exception ex)
                {
                    errors[i] = ex;
                }
            })).ToArray();

            foreach (var t in threads) t.Start();
            foreach (var t in threads) t.Join();

            for (int i = 0; i < threadCount; i++)
            {
                Assert.Null(errors[i]);
                Assert.Equal(reference, results[i]);
            }
        }

        // Reference implementation: direct O(n²) inverse MDCT per Vorbis I spec §1.3.2
        // (same formula as stb_vorbis's inverse_mdct_slow debug reference).
        private static double[] NaiveImdct(float[] spectrum, int n)
        {
            var y = new double[n];
            for (int j = 0; j < n; j++)
            {
                double sum = 0;
                for (int k = 0; k < n / 2; k++)
                    sum += spectrum[k] * Math.Cos(Math.PI / (2.0 * n) * (2 * j + 1 + n / 2.0) * (2 * k + 1));
                y[j] = sum;
            }
            return y;
        }

        // Kept for reference-decode golden hashes (AUDIT finding 12); not used by MdctTests anymore.
        private static ulong Fnv1aHash(float[] data)
        {
            ulong h = 14695981039346656037UL;
            foreach (var f in data)
            {
                var bits = BitConverter.ToUInt32(BitConverter.GetBytes(f), 0);
                for (int s = 0; s < 32; s += 8)
                {
                    h ^= (bits >> s) & 0xFF;
                    h *= 1099511628211UL;
                }
            }
            return h;
        }

        // Output must be the actual inverse MDCT defined by the Vorbis spec, not merely
        // self-consistent. Catches the (upstream stb_vorbis) small-block bug where the
        // fixed step-3 iteration 0/1 calls overlap the combined final three FFT stages
        // for n < 256, producing garbage for legal block sizes 64 and 128.
        //
        // Covers every legal Vorbis block size (64..8192), replacing the bit-exact golden
        // hashes that used to sit next to this test (AUDIT finding 2): the hashes pinned
        // ~4-float-ULP rounding that is not reproducible off the machine that generated
        // them, while this comparison (max deviation ~2.4e-7 relative, tolerance 5e-5) is
        // platform-independent by construction.
        [Theory]
        [InlineData(64, 1f)]
        [InlineData(64, 2.5f)]
        [InlineData(128, 1f)]
        [InlineData(128, 2.5f)]
        [InlineData(256, 1f)]
        [InlineData(256, 2.5f)]
        [InlineData(512, 1f)]
        [InlineData(512, 2.5f)]
        [InlineData(1024, 1f)]
        [InlineData(1024, 2.5f)]
        [InlineData(2048, 1f)]
        [InlineData(2048, 2.5f)]
        [InlineData(4096, 1f)]
        [InlineData(8192, 1f)]
        public void Reverse_MatchesNaiveSpecImdct(int n, float seed)
        {
            var buf = MakeInput(n, seed);
            var spectrum = new float[n / 2];
            Array.Copy(buf, spectrum, n / 2);

            new Mdct().Reverse(buf, n);
            var reference = NaiveImdct(spectrum, n);

            double maxRef = 0;
            for (int j = 0; j < n; j++)
                maxRef = Math.Max(maxRef, Math.Abs(reference[j]));

            for (int j = 0; j < n; j++)
                Assert.True(Math.Abs(buf[j] - reference[j]) <= 5e-5 * maxRef,
                    $"n={n} seed={seed} j={j}: got {buf[j]}, expected {reference[j]}");
        }

        // Issue #83: MdctImpl writes its caller's buffer through Unsafe.Add cursors, so the
        // only memory the transform may touch is the sampleCount samples it was handed. Every
        // offset derives from n (validated above) — never from stream data — and the scratch
        // buffer is sized from n. Sentinel elements past sampleCount catch any write outside
        // the declared range for every legal block size, including the real decode case where
        // the caller's buffer is the larger of the two block sizes. One shared Mdct walks the
        // sizes largest-first so the [ThreadStatic] scratch is the oversized, reused one.
        [Theory]
        [InlineData(64)]
        [InlineData(128)]
        [InlineData(256)]
        [InlineData(512)]
        [InlineData(1024)]
        [InlineData(2048)]
        [InlineData(4096)]
        [InlineData(8192)]
        public void Reverse_NeverWritesOutsideSampleCount(int n)
        {
            const float Sentinel = 12345f;
            const int Pad = 8; // caller buffer longer than sampleCount, as in StreamDecoder

            var mdct = new Mdct();
            var grow = MakeInput(8192);
            mdct.Reverse(grow, 8192); // grow the reused [ThreadStatic] scratch to its largest size first

            var buf = new float[n + Pad];
            for (int i = 0; i < buf.Length; i++) buf[i] = Sentinel;
            var input = MakeInput(n);
            Array.Copy(input, buf, n);

            mdct.Reverse(buf, n);

            for (int i = n; i < buf.Length; i++)
                Assert.True(buf[i] == Sentinel, $"n={n} wrote past sampleCount at index {i}: {buf[i]}");

            var reference = RunReverse(n);
            for (int i = 0; i < n; i++)
                Assert.Equal(reference[i], buf[i]);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(32)]     // below Vorbis minimum
        [InlineData(96)]     // not a power of two
        [InlineData(16384)]  // above Vorbis maximum
        [InlineData(-64)]
        public void Reverse_InvalidSampleCount_Throws(int n)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new Mdct().Reverse(new float[16384], n));
        }

        [Fact]
        public void Reverse_BufferTooSmall_Throws()
        {
            Assert.Throws<ArgumentException>(() => new Mdct().Reverse(new float[64], 128));
        }

        [Fact]
        public void Reverse_NullBuffer_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => new Mdct().Reverse(null, 128));
        }

        // Item 8: Reverse called concurrently with a new sampleCount must not corrupt cache
        [Fact]
        public void Reverse_ConcurrentNewSampleCounts_CachePopulatesSafely()
        {
            // Two threads simultaneously hit Reverse with block sizes not yet in the cache.
            const int Na = 64;
            const int Nb = 128;

            var refA = RunReverse(Na);
            var refB = RunReverse(Nb);

            const int iterations = 20;
            for (int iter = 0; iter < iterations; iter++)
            {
                var mdct = new Mdct(); // fresh cache each iteration
                float[] resultA = null, resultB = null;
                Exception exA = null, exB = null;

                var barrier = new Barrier(2);
                var tA = new Thread(() =>
                {
                    try { var b = MakeInput(Na); barrier.SignalAndWait(); mdct.Reverse(b, Na); resultA = b; }
                    catch (Exception ex) { exA = ex; }
                });
                var tB = new Thread(() =>
                {
                    try { var b = MakeInput(Nb); barrier.SignalAndWait(); mdct.Reverse(b, Nb); resultB = b; }
                    catch (Exception ex) { exB = ex; }
                });

                tA.Start(); tB.Start();
                tA.Join(); tB.Join();

                Assert.Null(exA);
                Assert.Null(exB);
                Assert.Equal(refA, resultA);
                Assert.Equal(refB, resultB);
            }
        }
    }
}

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace NVorbis.Tests
{
    /// <summary>
    /// Allocation gate (issue #85). A game streaming ambience on an audio thread cares about gen0 garbage, so
    /// "a warm read and a warm seek allocate nothing" is now part of the contract, and this is the test that keeps
    /// it true: every earlier session's "tests pass" says nothing about bytes allocated.
    ///
    /// WHAT IS MEASURED. <see cref="GC.GetAllocatedBytesForCurrentThread"/> around a full sequential decode and
    /// around seeks, on a stream that has already been through three warm-up passes: the JIT has tiered up, both
    /// block sizes' MDCT tables exist, and the page index is built. It counts every byte the thread allocates
    /// (the reused page buffer, the floor data, the residue scratch), so a regression anywhere in the decode path
    /// shows up here.
    ///
    /// WHY THE SHARED POOL IS EMPTIED FIRST. A decoder that rents from ArrayPool.Shared only looks allocation-free
    /// while the pool has a buffer to spare. On .NET Framework the pool is one set of buckets for the whole process,
    /// so whether it does depends on the other threads: this test used to fail at random with 280 bytes when other
    /// tests were decoding at the same time (#89). With the pool empty, any rent in the measured pass allocates.
    ///
    /// WHY EXACTLY ZERO. ShyRed/NVorbis' fix/no-garbage-per-packet branch measured 0 bytes per warm read on 25
    /// files, and that is the number this port reaches on all the fixtures here (per read, per seek, mono, stereo,
    /// chained, first-page-packed, granule-hole and truncated-tail fixtures alike). Any non-zero result names the
    /// size, so a future laziness is a red test, not a code comment.
    /// </summary>
    public class AllocationTests
    {
        private static string TestFile(string name) => Path.Combine(AppContext.BaseDirectory, "TestFiles", name);

        [Theory]
        [InlineData("1test.ogg")]
        [InlineData("2test.ogg")]
        [InlineData("3test.ogg")]
        [InlineData("issue28test.ogg")]
        [InlineData("issue37test.ogg")]
        [InlineData("issue40test.ogg")]
        [InlineData("issue6test.ogg")]
        [InlineData("largefirstpage.ogg")]
        [InlineData("pop-2.ogg")]
        [InlineData("resonite6488test.ogg")]
        [InlineData("silentchannels30.ogg")]
        [InlineData("surround51.ogg")]
        public void WarmReadsAndWarmSeeks_DoNotAllocate(string file)
        {
            using var reader = new VorbisReader(TestFile(file));
            var buffer = new float[1024 * reader.Channels];
            var total = reader.TotalFrames;

            void ReadAll()
            {
                while (reader.ReadSamples(buffer, 0, buffer.Length) > 0) { }
            }

            // Warm up: JIT tiering, MDCT setup for both block sizes, the page index, and every seek shape the
            // measured pass runs (stream start, middle, and one whose pre-roll crosses a page boundary).
            for (var pass = 0; pass < 3; pass++)
            {
                reader.SeekTo(0);
                ReadAll();
                reader.SeekTo(total / 2);
                reader.ReadSamples(buffer, 0, buffer.Length);
                reader.SeekTo(total - 1);
                reader.ReadSamples(buffer, 0, buffer.Length);
            }

            reader.SeekTo(0);

            // After the seek, which decodes too and would leave its own buffers behind.
            var held = new List<object>();
            EmptySharedPool<int>(held);
            EmptySharedPool<int[]>(held);
            EmptySharedPool<float>(held);
            EmptySharedPool<byte>(held);

            var before = GC.GetAllocatedBytesForCurrentThread();
            ReadAll();
            reader.SeekTo(0);
            ReadAll();
            reader.SeekTo(total / 2);
            reader.ReadSamples(buffer, 0, buffer.Length);
            reader.SeekTo(total - 1);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            reader.ReadSamples(buffer, 0, buffer.Length);

            GC.KeepAlive(held);
            Assert.Equal(0, allocated);
        }

        // Rents every size a decode could use until the pool has to allocate, and keeps what it rented.
        private static void EmptySharedPool<T>(List<object> held)
        {
            for (var size = 16; size <= 8192; size *= 2)
            {
                long allocated;
                do
                {
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    var array = ArrayPool<T>.Shared.Rent(size);
                    allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                    held.Add(array);
                }
                while (allocated == 0);
            }
        }
    }
}

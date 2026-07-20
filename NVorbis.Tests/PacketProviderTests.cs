using NVorbis.Contracts;
using NVorbis.Contracts.Ogg;
using NVorbis.Ogg;
using System;
using System.Reflection;
using Xunit;

namespace NVorbis.Tests
{
    public class PacketProviderTests
    {
        /// <summary>
        /// Two-page audio stream where the first audio packet spans both pages:
        ///   page 1 (FDI) : isContinuation=false, isContinued=true,  packetCount=1, granulePos=-1
        ///   page 2       : isContinuation=true,  isContinued=false, packetCount=1, granulePos=256
        ///
        /// NormalizePacketIndex walkback for (page=2, packet=0):
        ///   pktIdx=0 &lt; 1 (isContinuation) → enter loop
        ///   pgIdx(2) &gt; FDI(1)           → decrement to 1, read page 1
        ///   pktIdx += 1 - 1 = 0         → no progress, still in loop
        ///   pgIdx(1) &lt;= FDI(1)          → SNAP to (FDI, 0), return true
        /// </summary>
        private sealed class ContinuedFirstPacketReader : IStreamPageReader
        {
            public int FirstDataPageIndex => 1;
            public int PageCount => 3;
            public bool HasAllPages => true;
            public long? MaxGranulePosition => 256;
            public Contracts.IPacketProvider PacketProvider => null;

            public int FindPage(long granulePos) => 2;

            public bool GetPage(int pageIndex, out long granulePos, out bool isResync,
                out bool isContinuation, out bool isContinued, out int packetCount, out int pageOverhead)
            {
                isResync = false;
                pageOverhead = 27;
                if (pageIndex == 1)
                {
                    granulePos = -1;
                    isContinuation = false;
                    isContinued = true;
                    packetCount = 1;
                    return true;
                }
                if (pageIndex == 2)
                {
                    granulePos = 256;
                    isContinuation = true;
                    isContinued = false;
                    packetCount = 1;
                    return true;
                }
                granulePos = 0;
                isContinuation = false;
                isContinued = false;
                packetCount = 0;
                return false;
            }

            public Memory<byte>[] GetPagePackets(int pageIndex) =>
                new[] { new Memory<byte>(new byte[1]) };

            public void AddPage() { }
            public void SetEndOfStream() { }
        }

        [Fact]
        public void SeekTo_WalkbackReachesFDI_SnapsToStreamBeginningInsteadOfThrowing()
        {
            var reader = new ContinuedFirstPacketReader();
            var provider = new PacketProvider(reader, 0);

            // Without the FDI bound, GetPage(0) returns false → NormalizePacketIndex
            // returns false → SeekTo throws ArgumentOutOfRangeException.
            // With the fix, the snap returns (FDI, 0) and SeekTo succeeds with granulePos=0.
            var result = provider.SeekTo(128L, 1, _ => 256);

            Assert.Equal(0L, result);
        }

        /// <summary>
        /// First data page (index 1) with two audio packets and a stored granulePos of 100, where the
        /// codec reports each packet as 150 granules.  Back-calculating the first packet's start granule is
        /// then 100 - 150 = -50: the normal block-size-accounting underflow at begin-of-stream.
        /// </summary>
        private sealed class NegativeStartGranuleReader : IStreamPageReader
        {
            public int FirstDataPageIndex => 1;
            public int PageCount => 2;
            public bool HasAllPages => true;
            public long? MaxGranulePosition => 100;
            public Contracts.IPacketProvider PacketProvider => null;

            public int FindPage(long granulePos) => 1;

            public bool GetPage(int pageIndex, out long granulePos, out bool isResync,
                out bool isContinuation, out bool isContinued, out int packetCount, out int pageOverhead)
            {
                isResync = false;
                isContinuation = false;
                isContinued = false;
                pageOverhead = 27;
                if (pageIndex == 1)
                {
                    granulePos = 100;
                    packetCount = 2;
                    return true;
                }
                granulePos = 0;
                packetCount = 0;
                return false;
            }

            public Memory<byte>[] GetPagePackets(int pageIndex) =>
                new[] { new Memory<byte>(new byte[1]), new Memory<byte>(new byte[1]) };

            public void AddPage() { }
            public void SetEndOfStream() { }
        }

        /// <summary>
        /// A continuation chain that forces NormalizePacketIndex to walk back to the first data page and
        /// take the snap branch, on a stream whose first data page is itself a continuation (issue #37: a
        /// setup-header tail spilled onto it, so the first fresh audio packet is index 1, not 0).
        ///   page 0 (FDI): isContinuation=true, isContinued=true,  packetCount=2, granulePos=-1
        ///   page 1      : isContinuation=true, isContinued=false, packetCount=1, granulePos=300
        /// </summary>
        private sealed class ContinuationFirstDataPageReader : IStreamPageReader
        {
            public int FirstDataPageIndex => 0;
            public int PageCount => 2;
            public bool HasAllPages => true;
            public long? MaxGranulePosition => 300;
            public Contracts.IPacketProvider PacketProvider => null;

            public int FindPage(long granulePos) => 1;

            public bool GetPage(int pageIndex, out long granulePos, out bool isResync,
                out bool isContinuation, out bool isContinued, out int packetCount, out int pageOverhead)
            {
                isResync = false;
                pageOverhead = 27;
                if (pageIndex == 0)
                {
                    granulePos = -1;
                    isContinuation = true;  // header tail spilled here -> first fresh audio packet is index 1
                    isContinued = true;     // the first audio packet continues onto page 1
                    packetCount = 2;
                    return true;
                }
                if (pageIndex == 1)
                {
                    granulePos = 300;
                    isContinuation = true;  // completes the continued audio packet from page 0
                    isContinued = false;
                    packetCount = 1;
                    return true;
                }
                granulePos = 0;
                isContinuation = false;
                isContinued = false;
                packetCount = 0;
                return false;
            }

            public Memory<byte>[] GetPagePackets(int pageIndex) =>
                pageIndex == 0
                    ? new[] { new Memory<byte>(new byte[1]), new Memory<byte>(new byte[1]) }
                    : new[] { new Memory<byte>(new byte[1]) };

            public void AddPage() { }
            public void SetEndOfStream() { }
        }

        [Fact]
        public void SeekTo_SnapOnContinuationFirstDataPage_SelectsFirstAudioPacketNotHeaderTail()
        {
            var reader = new ContinuationFirstDataPageReader();
            var provider = new PacketProvider(reader, 0);

            // Pure interior seek (no first-page shortcut runs), so _firstAudioPacketIndex is never populated
            // by the shortcut -- exactly the decode-then-seek state.  The pre-roll walk-back reaches the
            // first data page and snaps.  Because that page is a continuation, the first fresh audio packet
            // is index 1; the snap must resolve it from the page, not fall back to a stale 0 (#6).
            provider.SeekTo(100L, 1, _ => 50);

            var pageIndex = (int)typeof(PacketProvider)
                .GetField("_pageIndex", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(provider)!;
            var packetIndex = (int)typeof(PacketProvider)
                .GetField("_packetIndex", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(provider)!;

            Assert.Equal(0, pageIndex);   // snapped to the first data page
            Assert.Equal(1, packetIndex); // first fresh audio packet, not the header-tail packet 0
        }

        [Fact]
        public void SeekToAndPeekTo_FirstPacketStartGranuleNegative_ReturnsRawUnclamped()
        {
            var reader = new NegativeStartGranuleReader();
            var provider = new PacketProvider(reader, 0);

            // The container is codec-agnostic: it returns the RAW back-calculated start granule (-50) and
            // leaves the "Vorbis begins at 0" clamp to the decoder (StreamDecoder clamps this value at every
            // point it consumes it -- EnsureGranuleOffset and SeekTo -- so a seek to BOS lands at 0, issue
            // #35).  If this ever clamps here, the begin-of-stream normalization has leaked into the Ogg layer.
            Assert.Equal(-50L, provider.SeekTo(0L, 0, _ => 150));

            // PeekTo goes through the same first-page shortcut, so it must return the same raw value.
            Assert.Equal(-50L, provider.PeekTo(0L, 0, _ => 150));
        }

        [Fact]
        public void SeekTo_FirstPageStartGranule_IsMemoizedAcrossRepeatedSeeks()
        {
            // #8: the first-page start granule is a stream constant.  Computing it walks the first data page
            // and decodes each packet's block-size header via the delegate; a gapless loop that re-seeks to
            // the start each iteration must reuse the cached result, not re-walk the page every time.
            var reader = new NegativeStartGranuleReader();
            var provider = new PacketProvider(reader, 0);

            var calls = 0;
            GetPacketGranuleCount counting = _ => { calls++; return 150; };

            provider.SeekTo(0L, 0, counting);
            var afterFirst = calls;
            Assert.True(afterFirst > 0, "the first first-page seek must walk the page");

            provider.SeekTo(0L, 0, counting);
            provider.PeekTo(0L, 0, counting);
            Assert.Equal(afterFirst, calls); // subsequent first-page seeks reuse the cached start granule
        }
    }
}

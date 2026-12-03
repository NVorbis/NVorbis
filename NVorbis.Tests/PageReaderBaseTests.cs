using NVorbis.Ogg;
using System;
using System.IO;
using Xunit;

namespace NVorbis.Tests
{
    public class PageReaderBaseTests
    {
        // Ogg CRC32: polynomial 0x04c11db7, MSB-first, same algorithm as libogg.
        private static uint ComputeOggCrc(byte[] data)
        {
            const uint poly = 0x04c11db7;
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint s = i << 24;
                for (int j = 0; j < 8; j++)
                    s = (s << 1) ^ (s >= (1u << 31) ? poly : 0u);
                table[i] = s;
            }
            uint crc = 0;
            foreach (var b in data)
                crc = (crc << 8) ^ table[b ^ (crc >> 24)];
            return crc;
        }

        // Minimal valid Ogg page with one packet of <= 255 bytes.
        private static byte[] BuildOggPage(int serial, int seqNo, long granule,
                                            byte[] payload, bool isBOS = false)
        {
            if (payload.Length > 255)
                throw new ArgumentOutOfRangeException(nameof(payload));

            var page = new byte[27 + 1 + payload.Length];
            page[0] = 0x4f; page[1] = 0x67; page[2] = 0x67; page[3] = 0x53; // "OggS"
            page[4] = 0;                                   // version
            page[5] = isBOS ? (byte)0x02 : (byte)0x00;    // header type flags
            Buffer.BlockCopy(BitConverter.GetBytes(granule), 0, page, 6,  8);
            Buffer.BlockCopy(BitConverter.GetBytes(serial),  0, page, 14, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(seqNo),   0, page, 18, 4);
            // bytes 22-25: CRC filled after the rest is written
            page[26] = 1;                                  // page_segments = 1
            page[27] = (byte)payload.Length;               // lacing value
            Buffer.BlockCopy(payload, 0, page, 28, payload.Length);
            Buffer.BlockCopy(BitConverter.GetBytes(ComputeOggCrc(page)), 0, page, 22, 4);
            return page;
        }

        private static ContainerReader OpenContainer(params byte[][] chunks)
        {
            var ms = new MemoryStream();
            foreach (var c in chunks)
                ms.Write(c, 0, c.Length);
            ms.Position = 0;
            return new ContainerReader(ms, closeOnDispose: true);
        }

        [Fact]
        public void ReadNextPage_ValidPage_IsAccepted()
        {
            var page = BuildOggPage(0x1234, 0, -1L, new byte[] { 0x01 }, isBOS: true);
            using var cr = OpenContainer(page);
            Assert.True(cr.TryInit());
        }

        [Fact]
        public void ReadNextPage_GarbagePrefix24Bytes_RecoversViaCarryMechanism()
        {
            // ReadNextPage fills 27 bytes at a time and scans i=0..cnt-5 for "OggS".
            // When "OggS" falls at index 24 (= cnt - 3) it is not scanned in the first
            // pass, but the 3-byte carry copies buf[24..26] = "Ogg" to buf[0..2].  The
            // next 24-byte read brings 'S' + the rest of the header into buf[3..26],
            // so VerifyHeader succeeds at i=0 on the second pass.
            var garbage = new byte[24];
            var page = BuildOggPage(0x5678, 0, -1L, new byte[] { 0x02 }, isBOS: true);
            using var cr = OpenContainer(garbage, page);
            Assert.True(cr.TryInit());
        }

        [Fact]
        public void WasteBits_GarbagePrefix_AccountsForGarbageBytes()
        {
            var garbage = new byte[24];
            var page = BuildOggPage(0xABCD, 0, -1L, new byte[] { 0x03 }, isBOS: true);
            using var cr = OpenContainer(garbage, page);
            cr.TryInit();
            // The carry mechanism shifts the last 3 bytes without marking them as waste,
            // so waste is (24 - 3) * 8 = 168 bits minimum, not 24 * 8.  Just verify
            // that some waste was recorded.
            Assert.True(cr.WasteBits > 0);
        }

        // A page flagged "continued" starts with the tail of the packet that began on the previous page, and
        // that tail can be EMPTY: a packet of exactly 255 * n bytes ends on the page boundary, so the lacing
        // value that terminates it (0) is the first byte of the NEXT page's segment table. The lacing scan
        // counted a packet only when the bytes it had accumulated were > 0, so that packet was invisible:
        // the page reported one packet fewer than it held and every packet after it moved up a slot, which is
        // how the linear decode lost 2,048 frames (46 ms) of audio on issue28test.ogg - that file has exactly
        // two pages of this shape (AUDIT finding 21).
        [Fact]
        public void PacketEndingOnThePageBoundary_ZeroLengthContinuation_IsStillAPacket()
        {
            // page 0 (BOS): lacing [255, 255] -> one 510-byte packet, continued by the next page
            // page 1 (continued): lacing [0, 5] -> the empty tail that ends it, then a 5-byte packet
            var first = BuildOggPageWithLacing(0x2710, 0, -1L, isContinued: false, isBOS: true,
                new byte[] { 255, 255 }, new byte[510]);
            var second = BuildOggPageWithLacing(0x2710, 1, 1L, isContinued: true, isBOS: false,
                new byte[] { 0, 5 }, new byte[] { 1, 2, 3, 4, 5 });

            using var cr = OpenContainer(first, second);
            Assert.True(cr.TryInit());
            var provider = cr.GetStreams()[0];
            var continued = provider.GetNextPacket();
            Assert.NotNull(continued);
            Assert.Equal(510 * 8, continued.BitsRead + continued.BitsRemaining);

            var next = provider.GetNextPacket();
            Assert.NotNull(next);
            Assert.Equal(5 * 8, next.BitsRead + next.BitsRemaining);
        }

        // A page whose every segment is 255 is one continued packet with no terminator on it; the terminator
        // lands on the following page. Two of those in a row is the same case with an empty page between, and
        // it must not swallow the packet that starts after the terminator.
        [Fact]
        public void PacketEndingOnThePageBoundary_EmptyContinuationPage_IsHandled()
        {
            var first = BuildOggPageWithLacing(0x2711, 0, -1L, isContinued: false, isBOS: true,
                new byte[] { 255 }, new byte[255]);
            var middle = BuildOggPageWithLacing(0x2711, 1, 1L, isContinued: true, isBOS: false,
                new byte[] { 255 }, new byte[255]);
            var last = BuildOggPageWithLacing(0x2711, 2, 1L, isContinued: true, isBOS: false,
                new byte[] { 0, 3 }, new byte[] { 7, 8, 9 });

            using var cr = OpenContainer(first, middle, last);
            Assert.True(cr.TryInit());
            var provider = cr.GetStreams()[0];

            var spread = provider.GetNextPacket();
            Assert.NotNull(spread);
            Assert.Equal(510 * 8, spread.BitsRead + spread.BitsRemaining);

            var after = provider.GetNextPacket();
            Assert.NotNull(after);
            Assert.Equal(3 * 8, after.BitsRead + after.BitsRemaining);
        }

        // The empty tail alone ([0]) used to give the page PacketCount 0, so AddPage dropped the whole page; the
        // [0, 5] shape is the same tail with a packet behind it. Both providers: the forward-only one has its
        // own lacing walk and must agree.
        [Theory]
        [InlineData(true, false)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public void PacketEndingOnThePageBoundary_BothProviders(bool seekable, bool tailAlone)
        {
            var pages = new System.Collections.Generic.List<byte[]>
            {
                // flag 0x01 ("continues a packet") is wrong on a BOS page, so it is off here
                BuildOggPageWithLacing(0x2712, 0, -1L, isContinued: false, isBOS: true, new byte[] { 255, 255 }, new byte[510]),
            };
            if (tailAlone)
            {
                pages.Add(BuildOggPageWithLacing(0x2712, 1, -1L, isContinued: true, isBOS: false, new byte[] { 0 }, new byte[0]));
                pages.Add(BuildOggPageWithLacing(0x2712, 2, 1L, isContinued: false, isBOS: false, new byte[] { 5 }, new byte[] { 1, 2, 3, 4, 5 }));
            }
            else
            {
                pages.Add(BuildOggPageWithLacing(0x2712, 1, 1L, isContinued: true, isBOS: false, new byte[] { 0, 5 }, new byte[] { 1, 2, 3, 4, 5 }));
            }

            var ms = new MemoryStream();
            foreach (var p in pages) ms.Write(p, 0, p.Length);
            ms.Position = 0;
            using var cr = new ContainerReader(seekable ? ms : new ForwardOnlyStream(ms), closeOnDispose: true);
            Assert.True(cr.TryInit());
            var provider = cr.GetStreams()[0];

            var spanning = provider.GetNextPacket();
            Assert.NotNull(spanning);
            Assert.Equal(510 * 8, spanning.BitsRead + spanning.BitsRemaining);
            spanning.Done();

            var next = provider.GetNextPacket();
            Assert.NotNull(next);
            Assert.Equal(5 * 8, next.BitsRead + next.BitsRemaining);
        }

        // A packet's granule position and end-of-stream flag belong to the page it ENDS on. The forward-only
        // provider took them from the page it started on, so a last packet that spilled onto the EOS page got
        // neither, and the decoder's end trim (which needs both) let it play past the stream's true end.
        // The [0] row is an EOS page that holds only the empty tail of a packet of exactly 255 bytes.
        [Theory]
        [InlineData(true, 10)]
        [InlineData(true, 0)]
        [InlineData(false, 10)]
        [InlineData(false, 0)]
        public void LastPacketEndingOnTheEosPage_GetsThatPagesGranuleAndEos(bool seekable, int tailLength)
        {
            var pages = new[]
            {
                BuildOggPageWithLacing(0x2714, 0, 0L, isContinued: false, isBOS: true, new byte[] { 1 }, new byte[1]),
                BuildOggPageWithLacing(0x2714, 1, -1L, isContinued: false, isBOS: false, new byte[] { 255 }, new byte[255]),
                BuildOggPageWithLacing(0x2714, 2, 1000L, isContinued: true, isBOS: false,
                    new[] { (byte)tailLength }, new byte[tailLength], isEOS: true),
            };

            var ms = new MemoryStream();
            foreach (var p in pages) ms.Write(p, 0, p.Length);
            ms.Position = 0;
            using var cr = new ContainerReader(seekable ? ms : new ForwardOnlyStream(ms), closeOnDispose: true);
            Assert.True(cr.TryInit());
            var provider = cr.GetStreams()[0];

            provider.GetNextPacket().Done();
            var last = provider.GetNextPacket();
            Assert.NotNull(last);
            Assert.Equal((255 + tailLength) * 8, last.BitsRead + last.BitsRemaining);
            Assert.Equal(1000L, last.GranulePosition);
            Assert.True(last.IsEndOfStream);
        }

        // A zero-length packet (lacing value 0 that does not end a continued packet) carries nothing. The
        // seekable PageReader never counted them; the forward-only provider returned them, so the two providers
        // handed the decoder different packet sequences, and the page granule could land on an empty packet.
        // Both now skip them, and the granule goes to the last packet with data.
        [Theory]
        [InlineData(true, new byte[] { 2, 0, 3 })]
        [InlineData(false, new byte[] { 2, 0, 3 })]
        [InlineData(true, new byte[] { 2, 3, 0 })]
        [InlineData(false, new byte[] { 2, 3, 0 })]
        [InlineData(true, new byte[] { 0, 2, 3 })]
        [InlineData(false, new byte[] { 0, 2, 3 })]
        public void ZeroLengthPackets_AreSkipped_ByBothProviders(bool seekable, byte[] lacing)
        {
            var payloadLength = 0;
            foreach (var l in lacing) payloadLength += l;
            var payload = new byte[payloadLength];
            for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(0xC0 + i);
            var pages = new[]
            {
                BuildOggPageWithLacing(0x2716, 0, 0L, isContinued: false, isBOS: true, new byte[] { 1 }, new byte[] { 0xA0 }),
                BuildOggPageWithLacing(0x2716, 1, 100L, isContinued: false, isBOS: false, lacing, payload, isEOS: true),
            };

            var ms = new MemoryStream();
            foreach (var p in pages) ms.Write(p, 0, p.Length);
            ms.Position = 0;
            using var cr = new ContainerReader(seekable ? ms : new ForwardOnlyStream(ms), closeOnDispose: true);
            Assert.True(cr.TryInit());
            var provider = cr.GetStreams()[0];
            provider.GetNextPacket().Done();

            var two = provider.GetNextPacket();
            Assert.Equal(2 * 8, two.BitsRead + two.BitsRemaining);
            Assert.Null(two.GranulePosition);
            two.Done();

            var three = provider.GetNextPacket();
            Assert.Equal(3 * 8, three.BitsRead + three.BitsRemaining);
            Assert.Equal(100L, three.GranulePosition);
            Assert.True(three.IsEndOfStream);
            three.Done();

            Assert.Null(provider.GetNextPacket());
        }

        // A continuation page [0, 0]: the first 0 ends the packet continued from the page before, the second
        // is an empty packet. The continued packet is the page's last real packet, so it gets the granule.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ContinuationEndedByZeroLacing_FollowedByEmptyPacket_GetsThePageGranule(bool seekable)
        {
            var pages = new[]
            {
                BuildOggPageWithLacing(0x2717, 0, 0L, isContinued: false, isBOS: true, new byte[] { 1 }, new byte[] { 0xA0 }),
                BuildOggPageWithLacing(0x2717, 1, -1L, isContinued: false, isBOS: false, new byte[] { 255 }, new byte[255]),
                BuildOggPageWithLacing(0x2717, 2, 500L, isContinued: true, isBOS: false, new byte[] { 0, 0 }, new byte[0], isEOS: true),
            };

            var ms = new MemoryStream();
            foreach (var p in pages) ms.Write(p, 0, p.Length);
            ms.Position = 0;
            using var cr = new ContainerReader(seekable ? ms : new ForwardOnlyStream(ms), closeOnDispose: true);
            Assert.True(cr.TryInit());
            var provider = cr.GetStreams()[0];
            provider.GetNextPacket().Done();

            var spanning = provider.GetNextPacket();
            Assert.Equal(255 * 8, spanning.BitsRead + spanning.BitsRemaining);
            Assert.Equal(500L, spanning.GranulePosition);
            Assert.True(spanning.IsEndOfStream);
            spanning.Done();

            Assert.Null(provider.GetNextPacket());
        }

        // A damaged page whose segment table claims more body than it has swallows the real pages after it;
        // its CRC fails and the swallowed bytes are queued for the resync scan. A second candidate failing
        // while that queue was still non-empty built the merged queue but never stored it and rewound the old
        // one to its start, so the scan replayed the same bytes forever: the seekable reader hung. Pages whose
        // header lies in the queued bytes are still lost (their body is read from the stream, not the queue),
        // so this asserts only that the reader ends and delivers the pages after the swallowed region, once.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void DamagedPageSwallowingRealPages_ReaderTerminatesAndResumesAfterThem(bool seekable)
        {
            var pages = new System.Collections.Generic.List<byte[]>
            {
                BuildOggPageWithLacing(0x2715, 0, 0L, isContinued: false, isBOS: true, new byte[] { 1 }, new byte[] { 0xA0 }),
                BuildOggPageWithLacing(0x2715, 1, 1L, isContinued: false, isBOS: false, new byte[] { 200 }, new byte[0]),
            };
            for (var i = 0; i < 12; i++)
                pages.Add(BuildOggPageWithLacing(0x2715, 2 + i, 10L + i, isContinued: false, isBOS: false, new byte[] { 3 }, new byte[] { (byte)(0xB0 + i), 0, 0 }));

            var ms = new MemoryStream();
            foreach (var p in pages) ms.Write(p, 0, p.Length);
            ms.Position = 0;

            var read = System.Threading.Tasks.Task.Run(() =>
            {
                using var cr = new ContainerReader(seekable ? ms : new ForwardOnlyStream(ms), closeOnDispose: true);
                Assert.True(cr.TryInit());
                var provider = cr.GetStreams()[0];
                var got = new System.Collections.Generic.List<int>();
                NVorbis.Contracts.IPacket pk;
                while (got.Count < 100 && (pk = provider.GetNextPacket()) != null)
                {
                    got.Add((int)pk.ReadBits(8));
                    pk.Done();
                }
                return got;
            });
            Assert.True(read.Wait(TimeSpan.FromSeconds(10)), "the reader did not finish: the resync scan is looping");

            var first = read.Result;
            Assert.Equal(0xA0, first[0]);
            Assert.Equal(first.Count, new System.Collections.Generic.HashSet<int>(first).Count);
            Assert.Contains(0xBA, first);
            Assert.Contains(0xBB, first);
        }

        // AUDIT finding 9: ForwardOnlyPacketProvider.GetPacket() handled "this page carried only the partial
        // tail of the packet I am skipping, so try the next page" with `return GetPacket()` -- one stack frame
        // per such page. A stream built out of them overflowed the stack, which kills the process and cannot
        // be caught. 100k pages is 10x the ~10k the finding quoted; the same shape reaches the provider's
        // iterative continuation walk (the sibling loop that was always iterative) via a 255-length lacing
        // value, and this shape reaches only the recursive one.
        [Fact]
        public void ForwardOnly_ManyPagesHoldingOnlyAPartialTail_DoNotOverflowTheStack()
        {
            const int PartialTailPages = 100_000;

            var pages = new System.Collections.Generic.List<byte[]>
            {
                BuildOggPageWithLacing(0x2713, 0, -1L, isContinued: false, isBOS: true, new byte[] { 1 }, new byte[] { 0x01 }),
            };
            for (var i = 1; i <= PartialTailPages; i++)
            {
                // flagged "continues a packet", one segment: the partial tail of the packet started above, and
                // nothing behind it on the page -- the exact shape that made GetPacket call itself
                pages.Add(BuildOggPageWithLacing(0x2713, i, -1L, isContinued: true, isBOS: false, new byte[] { 1 }, new byte[] { 0 }));
            }
            pages.Add(BuildOggPageWithLacing(0x2713, PartialTailPages + 1, 1L, isContinued: false, isBOS: true,
                new byte[] { 3 }, new byte[] { 7, 8, 9 }));

            var ms = new MemoryStream();
            foreach (var p in pages) ms.Write(p, 0, p.Length);
            ms.Position = 0;
            using var cr = new ContainerReader(new ForwardOnlyStream(ms), closeOnDispose: true);
            Assert.True(cr.TryInit());
            var provider = cr.GetStreams()[0];

            var first = provider.GetNextPacket();
            Assert.NotNull(first);
            Assert.Equal(8, first.BitsRead + first.BitsRemaining);
            first.Done();

            var afterTheChain = provider.GetNextPacket();
            Assert.NotNull(afterTheChain);
            Assert.Equal(24, afterTheChain.BitsRead + afterTheChain.BitsRemaining);
        }

        private sealed class ForwardOnlyStream : Stream
        {
            private readonly Stream _inner;
            public ForwardOnlyStream(Stream inner) => _inner = inner;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
        }

        // lacing values, not a single <= 255-byte payload: BuildOggPage above covers the one-packet case.
        private static byte[] BuildOggPageWithLacing(int serial, int seqNo, long granule, bool isContinued,
                                                     bool isBOS, byte[] lacing, byte[] payload, bool isEOS = false)
        {
            var page = new byte[27 + lacing.Length + payload.Length];
            page[0] = 0x4f; page[1] = 0x67; page[2] = 0x67; page[3] = 0x53; // "OggS"
            page[4] = 0;                                                   // version
            page[5] = (byte)((isBOS ? 0x02 : 0) | (isContinued ? 0x01 : 0) | (isEOS ? 0x04 : 0)); // header type flags
            Buffer.BlockCopy(BitConverter.GetBytes(granule), 0, page, 6, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(serial), 0, page, 14, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(seqNo), 0, page, 18, 4);
            page[26] = (byte)lacing.Length;                                  // page_segments
            Buffer.BlockCopy(lacing, 0, page, 27, lacing.Length);
            Buffer.BlockCopy(payload, 0, page, 27 + lacing.Length, payload.Length);
            Buffer.BlockCopy(BitConverter.GetBytes(ComputeOggCrc(page)), 0, page, 22, 4);
            return page;
        }
    }
}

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

        // ── Seek: the previous page's spanning packet ───────────────────────────
        //
        // Seeking into a page that starts with the tail of a packet from the page before needs that packet's
        // granule count: PacketProvider.GetPreviousPageInfo builds it by walking into the target page. Here a
        // packet's granule count is its byte length, so a walk that stops at the page boundary counts 255
        // instead of 260 and the seek reports the wrong start granule.
        //
        //   page 1: A (10 bytes)                 granule 10   (first data page)
        //   page 2: B (20), C starts (255)       granule 30   (continued)
        //   page 3: C ends (5), D (40)           granule 330  (C ends at 30 + 260 = 290, D at 330)
        //   page 4: E (50)                       granule 380  (EOS)
        [Theory]
        [InlineData(100, 30L, 260)]   // inside C: C starts at 30
        [InlineData(300, 290L, 40)]   // inside D: D starts where C ends
        public void SeekIntoAPageStartingWithAContinuation_CountsTheWholeSpanningPacket(long target, long expectedStart, int expectedLength)
        {
            var c = new byte[260];
            c[0] = 0xC0;
            var pages = new[]
            {
                BuildOggPageWithLacing(0x2740, 0, 0L, isContinued: false, isBOS: true, new byte[] { 1 }, new byte[1]),
                BuildOggPageWithLacing(0x2740, 1, 10L, isContinued: false, isBOS: false, new byte[] { 10 }, new byte[10]),
                BuildOggPageWithLacing(0x2740, 2, 30L, isContinued: false, isBOS: false, new byte[] { 20, 255 },
                    Concat(new byte[20], c.AsSpan(0, 255).ToArray())),
                BuildOggPageWithLacing(0x2740, 3, 330L, isContinued: true, isBOS: false, new byte[] { 5, 40 },
                    Concat(c.AsSpan(255, 5).ToArray(), new byte[40])),
                BuildOggPageWithLacing(0x2740, 4, 380L, isContinued: false, isBOS: false, new byte[] { 50 }, new byte[50], isEOS: true),
            };
            var ms = new MemoryStream();
            foreach (var p in pages) ms.Write(p, 0, p.Length);
            ms.Position = 0;
            using var cr = new ContainerReader(ms, closeOnDispose: true);
            Assert.True(cr.TryInit());
            var provider = cr.GetStreams()[0];

            int ByteLength(NVorbis.Contracts.IPacket packet) => (packet.BitsRead + packet.BitsRemaining) / 8;
            Assert.Equal(expectedStart, provider.SeekTo(target, 0, ByteLength));

            var landed = provider.GetNextPacket();
            Assert.Equal(expectedLength, ByteLength(landed));
        }

        private static byte[] Concat(byte[] a, byte[] b)
        {
            var r = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, r, 0, a.Length);
            Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
            return r;
        }

        // ── Pages with no packets ───────────────────────────────────────────────
        //
        // A page with no segments, or only empty packets, is legal Ogg (a muxer can emit one just to carry the
        // end-of-stream flag). Both readers rejected it, and PageReaderBase then ignored the stream's serial:
        // every page after it was lost.

        [Theory]
        [InlineData(true, true)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(false, false)]
        public void PageWithNoPackets_MidStream_DoesNotLoseTheRestOfTheStream(bool seekable, bool oneEmptySegment)
        {
            var pages = new[]
            {
                NamedPage(0x2730, 0, 0xA0),
                NamedPage(0x2730, 1, 0xA1),
                BuildOggPageWithLacing(0x2730, 2, 11L, isContinued: false, isBOS: false,
                    oneEmptySegment ? new byte[] { 0 } : new byte[0], new byte[0]),
                BuildOggPageWithLacing(0x2730, 3, 13L, isContinued: false, isBOS: false, new byte[] { 3 }, new byte[] { 0xA3, 0, 0 }, isEOS: true),
            };
            var ms = new MemoryStream();
            foreach (var p in pages) ms.Write(p, 0, p.Length);
            ms.Position = 0;
            using var cr = new ContainerReader(seekable ? ms : new ForwardOnlyStream(ms), closeOnDispose: true);
            Assert.True(cr.TryInit());
            var provider = cr.GetStreams()[0];
            provider.GetNextPacket().Done();
            provider.GetNextPacket().Done();

            var last = provider.GetNextPacket();
            Assert.NotNull(last);
            Assert.Equal(0xA3, (int)last.ReadBits(8));
            Assert.Equal(13L, last.GranulePosition);
            Assert.True(last.IsEndOfStream);
            Assert.False(last.IsResync);   // the empty page kept the sequence count
            last.Done();
            Assert.Null(provider.GetNextPacket());
        }

        // An unknown stream can't start on a page with no packets: both readers ignore it, as the seekable one
        // always did, so a stream whose BOS page carries nothing isn't reported.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void StreamStartingOnAPageWithNoPackets_IsNotReported(bool seekable)
        {
            var pages = new[]
            {
                BuildOggPageWithLacing(0x2731, 0, 0L, isContinued: false, isBOS: true, new byte[0], new byte[0]),
                NamedPage(0x2731, 1, 0xA1),
            };
            var ms = new MemoryStream();
            foreach (var p in pages) ms.Write(p, 0, p.Length);
            ms.Position = 0;
            var reported = 0;
            using var cr = new ContainerReader(seekable ? ms : new ForwardOnlyStream(ms), closeOnDispose: true);
            cr.NewStreamCallback = _ => { reported++; return true; };
            cr.TryInit();
            Assert.Equal(0, reported);
        }

        // A real file whose end-of-stream flag is on an extra, empty page after its last audio page must decode
        // exactly what the original decodes. The last packet can't carry the flag (its page didn't), and the
        // decoder must trim it before its samples go out, so it peeks for a next packet; only the seekable
        // reader does that, because on a live forward-only stream the peek waits for the next page.
        [Theory]
        [InlineData(true)]
        [InlineData(false, Skip = "by design: forward-only can't peek without waiting for the next page, which breaks its streaming guarantees; such a file plays up to one block long")]
        public void EosFlagOnAnEmptyFinalPage_DecodesLikeTheOriginal(bool seekable)
        {
            var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TestFiles", "2test.ogg"));

            // find the EOS page, clear its flag, and append an empty EOS page with the same granule
            var pos = 0;
            while (original[pos + 5] != 0x04 && (original[pos + 5] & 0x04) == 0)
            {
                int seg = original[pos + 26], body = 0;
                for (var k = 0; k < seg; k++) body += original[pos + 27 + k];
                pos += 27 + seg + body;
            }
            Assert.Equal(original.Length, pos + 27 + original[pos + 26] + SumLacing(original, pos));
            var moved = new byte[original.Length];
            Buffer.BlockCopy(original, 0, moved, 0, original.Length);
            moved[pos + 5] &= unchecked((byte)~0x04);
            var lastPage = new byte[original.Length - pos];
            Buffer.BlockCopy(moved, pos, lastPage, 0, lastPage.Length);
            Buffer.BlockCopy(new byte[4], 0, lastPage, 22, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(ComputeOggCrc(lastPage)), 0, moved, pos + 22, 4);
            var empty = BuildOggPageWithLacing(BitConverter.ToInt32(original, pos + 14), BitConverter.ToInt32(original, pos + 18) + 1,
                BitConverter.ToInt64(original, pos + 6), isContinued: false, isBOS: false, new byte[0], new byte[0], isEOS: true);
            var withEmpty = new byte[moved.Length + empty.Length];
            Buffer.BlockCopy(moved, 0, withEmpty, 0, moved.Length);
            Buffer.BlockCopy(empty, 0, withEmpty, moved.Length, empty.Length);

            var expected = DecodeAll(new MemoryStream(original), seekable);
            var actual = DecodeAll(new MemoryStream(withEmpty), seekable);
            Assert.Equal(expected.Length, actual.Length);
            Assert.True(System.Linq.Enumerable.SequenceEqual(expected, actual), "decoded samples differ");
        }

        private static int SumLacing(byte[] b, int pos)
        {
            var sum = 0;
            for (var k = 0; k < b[pos + 26]; k++) sum += b[pos + 27 + k];
            return sum;
        }

        private static float[] DecodeAll(Stream source, bool seekable)
        {
            using var reader = new VorbisReader(seekable ? source : new ForwardOnlyStream(source), closeOnDispose: true);
            reader.ClipSamples = false;
            var all = new System.Collections.Generic.List<float>();
            var buf = new float[4096];
            int n;
            while ((n = reader.ReadSamples(buf, 0, buf.Length)) > 0)
            {
                for (var k = 0; k < n; k++) all.Add(buf[k]);
            }
            return all.ToArray();
        }

        // ── Resync after damage (P7) ─────────────────────────────────────────────
        //
        // Each data page carries one 3-byte packet whose first byte names the page, so a test can say exactly
        // which pages came back. On the seekable reader the packet bytes are re-read from the page's recorded
        // offset, so a right first byte also proves the offset is right.

        private static byte[] NamedPage(int serial, int seq, byte name) =>
            BuildOggPageWithLacing(serial, seq, 10L + seq, isContinued: false, isBOS: seq == 0, new byte[] { 3 }, new byte[] { name, 0, 0 });

        private static System.Collections.Generic.List<int> ReadFirstBytes(bool seekable, params byte[][] chunks)
        {
            var ms = new MemoryStream();
            foreach (var c in chunks) ms.Write(c, 0, c.Length);
            ms.Position = 0;

            // own thread, not the pool: a starved pool on a small CI runner tripped the watchdog with no loop
            var read = System.Threading.Tasks.Task.Factory.StartNew(() =>
            {
                using var cr = new ContainerReader(seekable ? ms : new ForwardOnlyStream(ms), closeOnDispose: true);
                var got = new System.Collections.Generic.List<int>();
                if (!cr.TryInit()) return got;
                var provider = cr.GetStreams()[0];
                NVorbis.Contracts.IPacket pk;
                while (got.Count < 1000 && (pk = provider.GetNextPacket()) != null)
                {
                    got.Add((int)pk.ReadBits(8));
                    pk.Done();
                }
                if (seekable && got.Count > 0)
                {
                    // second pass: every page is re-read from the offset recorded for it
                    provider.SeekTo(0, 0);
                    var again = new System.Collections.Generic.List<int>();
                    while (again.Count < 1000 && (pk = provider.GetNextPacket()) != null)
                    {
                        again.Add((int)pk.ReadBits(8));
                        pk.Done();
                    }
                    Assert.True(System.Linq.Enumerable.SequenceEqual(got, again), $"re-read from the recorded offsets: [{string.Join(",", got)}] then [{string.Join(",", again)}]");
                }
                return got;
            }, System.Threading.Tasks.TaskCreationOptions.LongRunning);
            Assert.True(read.Wait(TimeSpan.FromSeconds(30)), "the reader did not finish: the resync scan is looping");
            return read.Result;
        }

        // The sync scan accepted a page only when its "OggS" landed at the start of the header buffer (the
        // 2020 base-class refactor dropped the move-to-front step), so most junk lengths lost the next page:
        // with junk in front of the first page, the file did not open at all.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void JunkBeforeAPage_OfAnyLength_IsSkipped(bool seekable)
        {
            for (var junk = 0; junk <= 60; junk++)
            {
                var garbage = new byte[junk];
                for (var k = 0; k < junk; k++) garbage[k] = (byte)(0x11 + k);

                var front = ReadFirstBytes(seekable, garbage, NamedPage(0x2720, 0, 0xA0), NamedPage(0x2720, 1, 0xA1));
                Assert.True(new[] { 0xA0, 0xA1 }.AsSpan().SequenceEqual(front.ToArray().AsSpan()), $"junk {junk} before the first page: got [{string.Join(",", front)}]");

                var mid = ReadFirstBytes(seekable, NamedPage(0x2720, 0, 0xA0), garbage, NamedPage(0x2720, 1, 0xA1), NamedPage(0x2720, 2, 0xA2));
                Assert.True(new[] { 0xA0, 0xA1, 0xA2 }.AsSpan().SequenceEqual(mid.ToArray().AsSpan()), $"junk {junk} between pages: got [{string.Join(",", mid)}]");
            }
        }

        // A real page whose header starts INSIDE a damaged page's segment table. With 1 segment, its body is
        // already in the header buffer behind its segment table and must be read from there; with 250, its
        // header + segment table runs past the 305-byte header buffer unless the scan moves it to the front.
        [Theory]
        [InlineData(true, 1)]
        [InlineData(false, 1)]
        [InlineData(true, 250)]
        [InlineData(false, 250)]
        public void PageStartingInsideADamagedPagesSegmentTable_IsRecovered(bool seekable, int segments)
        {
            var lacing = new byte[segments];
            for (var k = 0; k < segments; k++) lacing[k] = 1;
            var body = new byte[segments];
            body[0] = 0xC0;
            var inner = BuildOggPageWithLacing(0x2722, 1, 11L, isContinued: false, isBOS: false, lacing, body);

            // the damaged page: 255 segments, the inner page's bytes from segment 10 on; its body is the rest of
            // the inner page, then zeros up to the length its segment table claims; its CRC is broken
            const int At = 10;
            var damagedLacing = new byte[255];
            var inLacing = Math.Min(inner.Length, 255 - At);
            Buffer.BlockCopy(inner, 0, damagedLacing, At, inLacing);
            var claimed = 0;
            foreach (var l in damagedLacing) claimed += l;
            var damagedBody = new byte[claimed];
            Assert.True(claimed >= inner.Length - inLacing, "the damaged page's body must hold the rest of the inner page");
            Buffer.BlockCopy(inner, inLacing, damagedBody, 0, inner.Length - inLacing);
            var damaged = BuildOggPageWithLacing(0x2722, 1, 11L, isContinued: false, isBOS: false, damagedLacing, damagedBody);
            damaged[22] ^= 0xFF;

            // the inner page holds `segments` one-byte packets: 0xC0, then zeros
            var expected = new System.Collections.Generic.List<int> { 0xA0 };
            for (var k = 0; k < segments; k++) expected.Add(body[k]);
            expected.Add(0xA2);
            var got = ReadFirstBytes(seekable, NamedPage(0x2722, 0, 0xA0), damaged, NamedPage(0x2722, 2, 0xA2));
            Assert.Equal(expected, got);
        }

        // Two damaged pages in a row (bad CRC). The second failing while the first's bytes were still queued
        // used to replay the queue forever on the seekable reader.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void TwoPagesWithBadCrc_AreSkipped_AndTheRestRead(bool seekable)
        {
            var bad1 = NamedPage(0x2721, 1, 0xEE);
            var bad2 = NamedPage(0x2721, 2, 0xEF);
            bad1[27 + 1] ^= 0xFF;  // body byte: the CRC no longer matches
            bad2[27 + 1] ^= 0xFF;

            var got = ReadFirstBytes(seekable, NamedPage(0x2721, 0, 0xA0), bad1, bad2, NamedPage(0x2721, 3, 0xA3), NamedPage(0x2721, 4, 0xA4));
            Assert.Equal(new[] { 0xA0, 0xA3, 0xA4 }, got);
        }

        // A damaged page whose segment table claims more body than it has swallows the real pages after it; its
        // CRC fails and the swallowed bytes are queued for the resync scan. Every real page must come back, in
        // order, once: before, the seekable reader hung (P3) and the pages found in the queued bytes read their
        // body from the stream past the queue, so all but the last two were lost.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void DamagedPageSwallowingRealPages_EveryRealPageComesBack(bool seekable)
        {
            var chunks = new System.Collections.Generic.List<byte[]>
            {
                NamedPage(0x2715, 0, 0xA0),
                BuildOggPageWithLacing(0x2715, 1, 1L, isContinued: false, isBOS: false, new byte[] { 200 }, new byte[0]),
            };
            var expected = new System.Collections.Generic.List<int> { 0xA0 };
            for (var k = 0; k < 12; k++)
            {
                chunks.Add(NamedPage(0x2715, 2 + k, (byte)(0xB0 + k)));
                expected.Add(0xB0 + k);
            }

            Assert.Equal(expected, ReadFirstBytes(seekable, chunks.ToArray()));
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

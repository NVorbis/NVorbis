using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using NVorbis.Contracts;
using NVorbis.Ogg;
using Xunit;

namespace NVorbis.Tests
{
    // Targets the malformed-input handling that no real .ogg fixture exercises (every fixture is a valid
    // Vorbis stream). Header packets are hand-built here down to the individual codebook fields; the
    // setup-stage guards drive the internal Init/Unpack/Apply entry points directly, because synthesizing
    // a whole valid setup header would mean writing an encoder. Every guard in the header, books and
    // floor/residue setup paths has a test here: a guard proven only by reading is a guard a future
    // refactor deletes.
    public class StreamDecoderTests
    {
        private static string TestFile(string name) =>
            Path.Combine(AppContext.BaseDirectory, "TestFiles", name);

        // Packs fields LSB-first within each byte, matching DataPacket's bit order.
        private class BitWriter
        {
            private readonly List<byte> _bytes = new();
            private ulong _bucket;
            private int _bucketBits;

            public BitWriter Write(ulong value, int bits)
            {
                _bucket |= (value & (bits == 64 ? ulong.MaxValue : (1UL << bits) - 1)) << _bucketBits;
                _bucketBits += bits;
                while (_bucketBits >= 8)
                {
                    _bytes.Add((byte)(_bucket & 0xFF));
                    _bucket >>= 8;
                    _bucketBits -= 8;
                }
                return this;
            }

            public BitWriter WriteBytes(params byte[] bytes)
            {
                foreach (var b in bytes) Write(b, 8);
                return this;
            }

            public byte[] ToArray()
            {
                var result = new List<byte>(_bytes);
                if (_bucketBits > 0)
                {
                    result.Add((byte)(_bucket & 0xFF));
                }
                return result.ToArray();
            }
        }

        private class ByteArrayPacket : DataPacket
        {
            private readonly byte[] _data;
            private int _pos;

            public ByteArrayPacket(byte[] data) => _data = data;

            protected override int TotalBits => _data.Length * 8;
            protected override int ReadNextByte() => _pos < _data.Length ? _data[_pos++] : -1;

            public override void Reset()
            {
                base.Reset();
                _pos = 0;
            }
        }

        // Minimal in-order IPacketProvider over a fixed list of header packets.
        private class FakeHeaderPacketProvider : IPacketProvider
        {
            private readonly List<IPacket> _packets;
            private int _index;

            public FakeHeaderPacketProvider(params IPacket[] packets) => _packets = new List<IPacket>(packets);

            public bool CanSeek => false;
            public int StreamSerial => 0;
            public int CurrentPage => throw new NotSupportedException();
            public int CurrentPacket => throw new NotSupportedException();
            public IPacket PeekNextPacket() => _index < _packets.Count ? _packets[_index] : null;
            public IPacket GetNextPacket() => _index < _packets.Count ? _packets[_index++] : null;
            public long SeekTo(long granulePos, int preRoll, GetPacketGranuleCount getPacketGranuleCount) =>
                throw new NotSupportedException();
            public long PeekTo(long granulePos, int preRoll, GetPacketGranuleCount getPacketGranuleCount) =>
                throw new NotSupportedException();
            public void SeekTo(int pageIndex, int packetIndex) =>
                throw new NotSupportedException();
            public long PeekTo(int pageIndex, int packetIndex, GetPacketGranuleCount getPacketGranuleCount) =>
                throw new NotSupportedException();
            public void SetContentStart(int pageIndex, int packetIndex) =>
                throw new NotSupportedException();
            public long GetGranuleCount() => throw new NotSupportedException();
            public Func<GranuleDiscrepancy, GranuleDiscrepancyResolution?> GranuleDiscrepancyHandler { get; set; }
        }

        private static byte[] StreamHeaderWithBlockSizes(int block0Exp, int block1Exp, int channels = 2, int sampleRate = 44100) =>
            new BitWriter()
                .WriteBytes(0x01, 0x76, 0x6f, 0x72, 0x62, 0x69, 0x73, 0x00, 0x00, 0x00, 0x00) // "\x01vorbis\0\0\0\0"
                .Write((ulong)channels, 8) // channels
                .Write((ulong)sampleRate, 32) // sample rate
                .Write(0, 32)           // upper bitrate
                .Write(128000, 32)      // nominal bitrate
                .Write(0, 32)           // lower bitrate
                .Write((ulong)block0Exp, 4)
                .Write((ulong)block1Exp, 4)
                .ToArray();

        private static readonly byte[] ValidStreamHeader = StreamHeaderWithBlockSizes(8, 11); // 256/2048

        private static byte[] ValidCommentsHeader(string vendor = "", int commentCount = 0) =>
            new BitWriter()
                .WriteBytes(0x03, 0x76, 0x6f, 0x72, 0x62, 0x69, 0x73) // "\x03vorbis"
                .Write((ulong)vendor.Length, 32)
                .WriteBytes(System.Text.Encoding.UTF8.GetBytes(vendor))
                .Write((ulong)commentCount, 32)
                .ToArray();

        private static byte[] InvalidSignaturePacket(params byte[] bytes) => new BitWriter().WriteBytes(bytes).ToArray();

        private static Exception ConstructAndCapture(params byte[][] packets)
        {
            var provider = new FakeHeaderPacketProvider(Array.ConvertAll(packets, p => (IPacket)new ByteArrayPacket(p)));
            try
            {
                new StreamDecoder(provider);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        // ── Non-Vorbis codec detection (GetInvalidStreamException) ────────────
        // These magic numbers are read as a single 64-bit LSB-first value, matching how real
        // OpusHead/fLaC/Speex/fishead/theora identification headers begin.

        [Fact]
        public void FirstPacket_OpusMagic_ThrowsWithOpusMessage()
        {
            var ex = ConstructAndCapture(new BitWriter().Write(0x646165487375704ful, 64).ToArray());
            Assert.IsType<ArgumentException>(ex);
            Assert.Contains("OPUS", ex.Message);
        }

        [Fact]
        public void FirstPacket_FlacMagic_ThrowsWithFlacMessage()
        {
            // Only the low byte (0x7F) is checked.
            var ex = ConstructAndCapture(new BitWriter().Write(0x7F, 8).Write(0, 56).ToArray());
            Assert.IsType<ArgumentException>(ex);
            Assert.Contains("FLAC", ex.Message);
        }

        [Fact]
        public void FirstPacket_SpeexMagic_ThrowsWithSpeexMessage()
        {
            var ex = ConstructAndCapture(new BitWriter().Write(0x2020207865657053ul, 64).ToArray());
            Assert.IsType<ArgumentException>(ex);
            Assert.Contains("Speex", ex.Message);
        }

        [Fact]
        public void FirstPacket_SkeletonMagic_ThrowsWithSkeletonMessage()
        {
            var ex = ConstructAndCapture(new BitWriter().Write(0x0064616568736966ul, 64).ToArray());
            Assert.IsType<ArgumentException>(ex);
            Assert.Contains("Skeleton", ex.Message);
        }

        [Fact]
        public void FirstPacket_TheoraMagic_ThrowsWithTheoraMessage()
        {
            var ex = ConstructAndCapture(new BitWriter().Write(0x61726f65687400ul, 64).ToArray());
            Assert.IsType<ArgumentException>(ex);
            Assert.Contains("Theora", ex.Message);
        }

        [Fact]
        public void FirstPacket_UnrecognizedGarbage_ThrowsGenericMessage()
        {
            var ex = ConstructAndCapture(new BitWriter().Write(0xDEADBEEFCAFEBABEul, 64).ToArray());
            Assert.IsType<ArgumentException>(ex);
            Assert.Contains("Could not find Vorbis data", ex.Message);
        }

        [Fact]
        public void FirstPacket_TooShortForSniff_DoesNotThrowUnrelatedException()
        {
            // Fewer than 64 bits available -- ReadBits returns a truncated value; must still
            // resolve to a clean ArgumentException, not something like an IndexOutOfRange.
            var ex = ConstructAndCapture(new BitWriter().Write(0x01, 8).ToArray());
            Assert.IsType<ArgumentException>(ex);
        }

        // ── Header-stage validation and short packet sequences ────────────────

        [Fact]
        public void CommentsPacket_BadSignature_ThrowsArgumentException()
        {
            var ex = ConstructAndCapture(ValidStreamHeader, InvalidSignaturePacket(0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF));
            Assert.IsType<ArgumentException>(ex);
        }

        [Fact]
        public void BooksPacket_BadSignature_ThrowsArgumentException()
        {
            var ex = ConstructAndCapture(ValidStreamHeader, ValidCommentsHeader(), InvalidSignaturePacket(0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF));
            Assert.IsType<ArgumentException>(ex);
        }

        [Fact]
        public void BooksPacket_Missing_ThrowsArgumentException()
        {
            // Only 2 of the 3 required header packets are available.
            var ex = ConstructAndCapture(ValidStreamHeader, ValidCommentsHeader());
            Assert.IsType<ArgumentException>(ex);
        }

        [Fact]
        public void CommentsPacket_EmptyVendorString_DoesNotThrowFromReadString()
        {
            // Exercises ReadString's zero-length fast path; construction still fails afterward
            // (no valid books header supplied), but that failure must come from the books stage,
            // not from an exception inside comments parsing.
            var ex = ConstructAndCapture(ValidStreamHeader, ValidCommentsHeader(vendor: ""), InvalidSignaturePacket(0xFF));
            Assert.IsType<ArgumentException>(ex);
        }

        [Fact]
        public void CommentsPacket_VendorStringLongerThanPacket_ThrowsInvalidDataException()
        {
            // Declares a 100-byte vendor string but supplies none -- Extensions.Read comes back
            // short, and ReadString must surface that as a clean InvalidDataException rather
            // than silently truncating or throwing something unrelated.
            var packet = new BitWriter()
                .WriteBytes(0x03, 0x76, 0x6f, 0x72, 0x62, 0x69, 0x73)
                .Write(100, 32)
                .ToArray();

            var ex = ConstructAndCapture(ValidStreamHeader, packet);
            Assert.IsType<InvalidDataException>(ex);
        }

        // ── Block-size validation ──────────────────────────────────────────────
        // Vorbis I spec §4.2.2: legal block sizes are 64..8192 with blocksize[0] <= blocksize[1].
        // The 4-bit exponent field can encode 1..32768, so out-of-range values must be rejected
        // at the header instead of reaching Mdct (where e.g. n < 64 corrupts its setup tables).

        [Theory]
        [InlineData(5, 11)]     // block0 = 32, below minimum
        [InlineData(0, 11)]     // block0 = 1
        [InlineData(8, 14)]     // block1 = 16384, above maximum
        [InlineData(11, 8)]     // block0 > block1
        [InlineData(15, 15)]    // both 32768
        public void StreamHeader_IllegalBlockSizes_ThrowsArgumentException(int block0Exp, int block1Exp)
        {
            var ex = ConstructAndCapture(StreamHeaderWithBlockSizes(block0Exp, block1Exp));
            Assert.IsType<ArgumentException>(ex);
        }

        [Theory]
        [InlineData(6, 6)]      // 64/64 — smallest legal
        [InlineData(6, 13)]     // 64/8192 — full legal span
        [InlineData(13, 13)]    // 8192/8192 — largest legal
        public void StreamHeader_LegalBlockSizes_PassesHeaderStage(int block0Exp, int block1Exp)
        {
            // Follow the header with a comments packet that declares a vendor string longer
            // than the packet. That stage throws InvalidDataException -- so seeing it proves
            // the stream header stage accepted these block sizes (rejection would surface as
            // ArgumentException before the comments packet is ever parsed).
            var badComments = new BitWriter()
                .WriteBytes(0x03, 0x76, 0x6f, 0x72, 0x62, 0x69, 0x73) // "\x03vorbis"
                .Write(100, 32)
                .ToArray();

            var ex = ConstructAndCapture(StreamHeaderWithBlockSizes(block0Exp, block1Exp), badComments);
            Assert.IsType<InvalidDataException>(ex);
        }

        // ── Public single-argument constructor (delegates to the internal one) ─

        [Fact]
        public void PublicConstructor_DelegatesAndSurfacesSameFailure()
        {
            var provider = new FakeHeaderPacketProvider(new ByteArrayPacket(InvalidSignaturePacket(0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF)));
            Assert.Throws<ArgumentException>(() => new StreamDecoder(provider));
        }

        // ── Disposed-instance access, using a real (valid) fixture ────────────

        private static IPacketProvider GetRealPacketProvider(string fileName, out ContainerReader containerReader)
        {
            var stream = File.OpenRead(TestFile(fileName));
            containerReader = new ContainerReader(stream, closeOnDispose: true);
            Assert.True(containerReader.TryInit());
            return containerReader.GetStreams()[0];
        }

        [Fact]
        public void TotalFrames_AfterDispose_ThrowsObjectDisposedException()
        {
            var provider = GetRealPacketProvider("3test.ogg", out var containerReader);
            using (containerReader)
            {
                var decoder = new StreamDecoder(provider);
                decoder.Dispose();
                Assert.Throws<ObjectDisposedException>(() => _ = decoder.TotalFrames);
            }
        }

        [Fact]
        public void TotalTime_MatchesTotalFramesAndSampleRate()
        {
            var provider = GetRealPacketProvider("3test.ogg", out var containerReader);
            using (containerReader)
            {
                var decoder = new StreamDecoder(provider);
                var expected = TimeSpan.FromSeconds((double)decoder.TotalFrames / decoder.SampleRate);
                Assert.Equal(expected, decoder.TotalTime);
            }
        }

        [Fact]
        public void SeekTo_InvalidSeekOrigin_ThrowsArgumentOutOfRangeException()
        {
            var provider = GetRealPacketProvider("3test.ogg", out var containerReader);
            using (containerReader)
            {
                var decoder = new StreamDecoder(provider);
                Assert.Throws<ArgumentOutOfRangeException>(() => decoder.SeekTo(0L, (SeekOrigin)99));
            }
        }

        // ── Header / setup guards: the malformed-packet paths no fixture reaches ─────
        //
        // One test per guard (audit findings 1, 3, 4, 5, 6, 7, 8 and the InitTree hang). The
        // identification, comments and books headers are built here and driven through the real
        // constructor; floor1 / residue0 guards call their internal Init (and Unpack/Apply) directly,
        // with a stub codebook list, because reaching them through the constructor means writing a whole
        // valid setup header.

        // A books ("\x05vorbis") packet: the signature, codebook_count - 1 (8 bits), then one header each.
        private static byte[] MakeBooksPacket(params Action<BitWriter>[] codebooks)
        {
            var w = new BitWriter().WriteBytes(0x05, 0x76, 0x6f, 0x72, 0x62, 0x69, 0x73)
                                   .Write((ulong)(codebooks.Length - 1), 8);
            foreach (var writeCodebook in codebooks)
            {
                writeCodebook(w);
            }
            return w.ToArray();
        }

        // Codebook header prefix (spec §4.3): signature, dimensions (16), entries (24).
        private static BitWriter CodebookHeader(BitWriter w, int dimensions, int entries) =>
            w.Write(0x564342, 24).Write((ulong)dimensions, 16).Write((ulong)entries, 24);

        // The comments header with a caller-chosen vendor length and comment count, so a test can declare
        // more than the packet can hold.
        private static byte[] CommentsHeaderWithCounts(int vendorLength, int commentCount) =>
            new BitWriter().WriteBytes(0x03, 0x76, 0x6f, 0x72, 0x62, 0x69, 0x73)
                           .Write((ulong)vendorLength, 32)
                           .Write((ulong)commentCount, 32)
                           .ToArray();

        // Codebook count / dimension pairs libvorbis rejects (codebook.c: ilog(dim) + ilog(entries) > 24).
        // The first is the 128 MB allocation case, the second the one whose Entries * Dimensions product
        // wraps int at InitLookupTable.
        [Theory]
        [InlineData(1, 16_777_215)]
        [InlineData(65_535, 131_072)]
        [InlineData(32_768, 256)]   // ilog sum 16 + 9 = 25, one past the limit
        public void Codebook_ImplausibleDimensionsTimesEntries_RejectedBeforeAllocating(int dimensions, int entries)
        {
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var ex = ConstructAndCapture(ValidStreamHeader, ValidCommentsHeader(),
                MakeBooksPacket(w => CodebookHeader(w, dimensions, entries)));
            Assert.IsType<InvalidDataException>(ex);
            Assert.Contains("implausible entry count", ex.Message);
            // The unbounded version allocated 128 MB here; the guard fires before any per-book array.
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - allocated < 1 << 20,
                "guard allocated " + (GC.GetAllocatedBytesForCurrentThread() - allocated) + " bytes");
        }

        // The spec's dimensions field is 16 bits and its only count bound is libvorbis's ilog sum. (libvorbis
        // itself stores dim in a signed char, so it misreads anything over 127; NVorbis follows the spec.)
        [Theory]
        [InlineData(8, 16_384)]
        [InlineData(33, 2)]         // over the 32-dimension cap NVorbis used to apply
        [InlineData(32_768, 255)]   // ilog sum 16 + 8 = 24, exactly the limit
        public void Codebook_CountsTheSpecAllows_AreNotRejectedByTheBound(int dimensions, int entries)
        {
            // The header passes the count bound, then runs out of packet in the length tree, so the packet
            // fails at the *next* guard -- proving the count guard let it through.
            var ex = ConstructAndCapture(ValidStreamHeader, ValidCommentsHeader(),
                MakeBooksPacket(w => CodebookHeader(w, dimensions, entries)));
            Assert.IsType<InvalidDataException>(ex);
            Assert.DoesNotContain("implausible entry count", ex.Message);
        }

        [Fact]
        public void CommentsPacket_VendorLengthPastEndOfPacket_ThrowsInvalidDataException()
        {
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var ex = ConstructAndCapture(ValidStreamHeader, CommentsHeaderWithCounts(268_369_920, 0));
            Assert.IsType<InvalidDataException>(ex);
            Assert.Contains("String length exceeds packet", ex.Message);
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - allocated < 1 << 20,
                "guard allocated " + (GC.GetAllocatedBytesForCurrentThread() - allocated) + " bytes");
        }

        [Fact]
        public void CommentsPacket_CommentCountPastEndOfPacket_ThrowsInvalidDataException()
        {
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var ex = ConstructAndCapture(ValidStreamHeader, CommentsHeaderWithCounts(0, 268_369_920));
            Assert.IsType<InvalidDataException>(ex);
            Assert.Contains("Comment count exceeds packet", ex.Message);
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - allocated < 1 << 20,
                "guard allocated " + (GC.GetAllocatedBytesForCurrentThread() - allocated) + " bytes");
        }

        [Theory]
        [InlineData(0, 44100)] // channels = 0: Read() computes count / _channels
        [InlineData(2, 0)]     // sample rate = 0: TotalTime divides by it
        public void StreamHeader_ZeroChannelsOrSampleRate_ThrowsArgumentException(int channels, int sampleRate)
        {
            // The trailing comments packet declares a vendor string longer than the packet, so a header
            // that is *accepted* surfaces as InvalidDataException from the comments stage: seeing
            // ArgumentException instead proves the identification header rejected channels / rate.
            var ex = ConstructAndCapture(StreamHeaderWithBlockSizes(8, 11, channels, sampleRate),
                CommentsHeaderWithCounts(100, 0));
            Assert.IsType<ArgumentException>(ex);
            Assert.Contains("Vorbis", ex.Message);
        }

        // ── Codebook.InitTree's ordered length tree (audit finding 1A: hang, not throw) ─

        [Fact]
        public void Codebook_OrderedLengthsTruncated_ThrowsInsteadOfSpinningForever()
        {
            // Ordered tree: starting length (5 bits) then, per run, ilog(entries - i) bits of count.
            // DataPacket.ReadBits returns 0 past the end of the packet, so before the guard the count read
            // as 0, filled nothing, advanced nothing -- an infinite loop on the caller's thread (a hang no
            // catch can reach), which is why this test has no timeout: run it against the unfixed decoder
            // and the whole test host has to be killed.
            var packet = new ByteArrayPacket(
                CodebookHeader(new BitWriter(), 1, 1000).Write(1, 1 /* ordered */).Write(1, 5 /* length 2 */)
                    .Write(1, Utils.ilog(1000) /* one entry at that length */).ToArray());
            var ex = Assert.Throws<InvalidDataException>(() => new Codebook().Init(packet, new Factory().CreateHuffman()));
            Assert.Contains("truncated", ex.Message);
        }

        [Theory]
        [InlineData(3)] // a run longer than the entries remaining
        public void Codebook_OrderedLengthCountOutOfRange_Throws(int count)
        {
            var packet = new ByteArrayPacket(
                CodebookHeader(new BitWriter(), 1, 2).Write(1, 1 /* ordered */).Write(1, 5 /* length 2 */)
                    .Write((ulong)count, Utils.ilog(2)).ToArray());
            var ex = Assert.Throws<InvalidDataException>(() => new Codebook().Init(packet, new Factory().CreateHuffman()));
            Assert.Contains("length count out of range", ex.Message);
        }

        [Fact]
        public void Codebook_OrderedZeroLengthRuns_AreLegal()
        {
            // A count of 0 in an ordered tree means "no codeword has this length" and the length counter
            // still increments: libvorbis's ordered case checks only num > entries - i (codebook.c), and
            // that is how its encoder writes an ordered book that skips a length. Rejecting 0, as the first
            // draft of the truncation fix did, rejects files the reference decoder plays.
            // Here: entries 2, lengths 2 and 3 empty, both codewords at length 4.
            var header = CodebookHeader(new BitWriter(), 1, 2)
                .Write(1, 1 /* ordered */)
                .Write(1, 5 /* starting length 2 */)
                .Write(0, Utils.ilog(2))
                .Write(0, Utils.ilog(2))
                .Write(2, Utils.ilog(2))
                .Write(0, 4 /* no lookup table */)
                .ToArray();
            var book = new Codebook();
            book.Init(new ByteArrayPacket(header), new Factory().CreateHuffman());

            // canonical codes for lengths [4, 4] = 0b0000 and 0b1000, peeks read LSB-first
            Assert.Equal(0, book.DecodeScalar(new ByteArrayPacket(new byte[] { 0b0000_0000 })));
            Assert.Equal(1, book.DecodeScalar(new ByteArrayPacket(new byte[] { 0b0000_1000 })));
            Assert.Equal(-1, book.DecodeScalar(new ByteArrayPacket(new byte[] { 0b0000_0011 }))); // Kraft 2/16
        }

        [Fact]
        public void Codebook_CodewordLength32_IsBuiltAndDecoded()
        {
            // 32 is the longest legal codeword (5-bit length field + 1) and libvorbis's codeword table is
            // marker[33] (sharedbook.c _make_words). Two bugs lived here: ComputeCodewords' available[]
            // was 32 long (IndexOutOfRangeException while reading the setup header), and Huffman built the
            // overflow mask as (1 << 32) - 1, which is 0 in C# - a 32-bit code then matched every peek.
            var header = CodebookHeader(new BitWriter(), 1, 2)
                .Write(0, 1)         // unordered
                .Write(0, 1)         // no unused entries
                .Write(31, 5)        // length 32
                .Write(31, 5)        // length 32
                .Write(0, 4)         // no lookup table
                .ToArray();
            var book = new Codebook();
            book.Init(new ByteArrayPacket(header), new Factory().CreateHuffman());

            // canonical codes for two 32-bit codes: all zeros, and 1 << 31 (peeks are LSB-first, so the
            // high bit arrives in the fourth byte)
            Assert.Equal(0, book.DecodeScalar(new ByteArrayPacket(new byte[4])));
            Assert.Equal(1, book.DecodeScalar(new ByteArrayPacket(new byte[] { 0, 0, 0, 0x80 })));
            Assert.Equal(-1, book.DecodeScalar(new ByteArrayPacket(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF })));
        }

        [Fact]
        public void Codebook_OrderedRunAtLength32_IsAccepted()
        {
            // The length cap is checked BEFORE the run is written (libvorbis's order), not after: a book
            // whose single run sits at the longest legal length, 32, is complete and must be accepted.
            // Checking the cap after filling, as the first draft of this guard did, refused it.
            var w = CodebookHeader(new BitWriter(), 1, 1).Write(1, 1 /* ordered */).Write(0, 5 /* start at 1 */);
            for (var length = 1; length < 32; length++)
            {
                w.Write(0, Utils.ilog(1)); // lengths 1..31: no codewords at that length
            }
            w.Write(1, Utils.ilog(1)).Write(0, 4); // the one entry, at length 32

            var book = new Codebook();
            book.Init(new ByteArrayPacket(w.ToArray()), new Factory().CreateHuffman());

            Assert.Equal(0, book.DecodeScalar(new ByteArrayPacket(new byte[4]))); // the canonical 32-bit code
        }

        [Fact]
        public void Codebook_OrderedLengthPast32_Throws()
        {
            // Reaching length 33 takes 32 empty runs. The cap is checked before the run is written, so the
            // entries at length 32 are legal and only the step past it is refused.
            var w = CodebookHeader(new BitWriter(), 1, 1).Write(1, 1 /* ordered */).Write(0, 5 /* start at 1 */);
            for (var length = 1; length <= 32; length++)
            {
                w.Write(0, Utils.ilog(1));
            }
            w.Write(1, Utils.ilog(1)).Write(0, 4);

            var ex = Assert.Throws<InvalidDataException>(
                () => new Codebook().Init(new ByteArrayPacket(w.ToArray()), new Factory().CreateHuffman()));
            Assert.Contains("codeword too long", ex.Message);
        }

        [Fact]
        public void Codebook_IncompleteCode_ReturnsExhaustedSignalInsteadOfNullReference()
        {
            // One entry, code length 2: Kraft sum 0.25, so 3 of the 4 two-bit peeks name no code and the
            // prefix table has nothing to return. _overflowList stays null (no code is longer than the
            // table), and -1 is the existing "book exhausted, packet is bad" signal every caller handles.
            var header = CodebookHeader(new BitWriter(), 1, 1)
                .Write(0, 1)  // unordered
                .Write(0, 1)  // not sparse
                .Write(1, 5)  // one length: 1 + 1 = 2 bits
                .Write(0, 4)  // map type 0 (no lookup table)
                .ToArray();
            var book = new Codebook();
            book.Init(new ByteArrayPacket(header), new Factory().CreateHuffman());

            Assert.Equal(0, book.DecodeScalar(new ByteArrayPacket(new byte[] { 0b00 })));  // the defined code
            Assert.Equal(-1, book.DecodeScalar(new ByteArrayPacket(new byte[] { 0b01 })));
            Assert.Equal(-1, book.DecodeScalar(new ByteArrayPacket(new byte[] { 0b10 })));
            Assert.Equal(-1, book.DecodeScalar(new ByteArrayPacket(new byte[] { 0b11 })));
        }

        // ── Codebook.InitLookupTable's value bounds (audit finding 11: non-finite audio) ─────

        // The Vorbis 32-bit float encoding (spec §8.4): sign(1) | exponent(11, biased 788) | mantissa(21),
        // value = mantissa * 2^power. power 128 is float infinity, 127 the largest finite value the field can
        // name, and mantissa 0 at power 128 gives 0 * infinity = NaN.
        private static uint VorbisFloat(int power, uint mantissa, bool negative = false) =>
            ((uint)(power + 788) << 21) | mantissa | (negative ? 0x8000_0000u : 0u);

        private static byte[] CodebookWithLookupTable(uint minValueBits, uint deltaValueBits) =>
            CodebookHeader(new BitWriter(), 1, 1)
                .Write(0, 1)                        // unordered
                .Write(0, 1)                        // not sparse
                .Write(1, 5)                        // one length: 1 + 1 = 2 bits
                .Write(2, 4)                        // map type 2 (direct, no vector lookup)
                .Write(minValueBits, 32)            // min_value
                .Write(deltaValueBits, 32)          // delta_value
                .Write(0, 4)                        // value_bits - 1 = 0, so 1-bit multiplicands
                .Write(0, 1)                        // not sequential
                .Write(1, 1)                        // entry 1's multiplicand
                .ToArray();

        [Theory]
        [InlineData(128, 0u, 0, 1u)]   // min_value = 0 * 2^128 = NaN
        [InlineData(128, 1u, 0, 1u)]   // min_value = +Infinity
        [InlineData(128, 1u, 128, 1u)] // min_value = +Infinity, delta_value = -Infinity
        public void Codebook_NonFiniteLookupTableBounds_AreRejected(int minPower, uint minMantissa, int deltaPower, uint deltaMantissa)
        {
            // Every value of the table is min_value + n * delta_value, so a non-finite bound makes the whole
            // book non-finite and the NaN reaches the output samples, where it survived clipping (the finding)
            // and most audio backends turn it into a hard fault on every channel.
            var ex = Assert.Throws<InvalidDataException>(() => new Codebook().Init(
                new ByteArrayPacket(CodebookWithLookupTable(VorbisFloat(minPower, minMantissa), VorbisFloat(deltaPower, deltaMantissa))),
                new Factory().CreateHuffman()));
            Assert.Contains("not finite", ex.Message);
        }

        [Theory]
        [InlineData(127, 1u, 127, 1u)] // min_value = delta_value = 2^127: the largest finite the field encodes
        [InlineData(127, 1u, -788, 1u)] // min_value = 2^127, delta_value = 2^-788 (the smallest the field names)
        public void Codebook_FiniteLookupTableBounds_AreAccepted(int minPower, uint minMantissa, int deltaPower, uint deltaMantissa)
        {
            // The legal boundary: a book at the top of the field's finite range must build, so nobody
            // re-tightens the guard to a magic exponent. libvorbis's reader has no bound here at all.
            var book = new Codebook();
            book.Init(new ByteArrayPacket(CodebookWithLookupTable(VorbisFloat(minPower, minMantissa), VorbisFloat(deltaPower, deltaMantissa))),
                new Factory().CreateHuffman());
            var table = (float[])typeof(Codebook).GetField("_lookupTable", BindingFlags.NonPublic | BindingFlags.Instance)!
                            .GetValue(book)!;
            Assert.Single(table);
            // Both terms at 2^127 sum to 2^128, which overflows float to +Infinity at the cast, and libvorbis
            // computes the same sum the same way. That is the half of finding 11 ClipValue owns: the value
            // reaching the output is clamped into range and reported as clipped.
            Assert.True(float.IsFinite(table[0]) || float.IsInfinity(table[0]));
        }

        // ── Floor1 / Residue0 setup guards ─────────────────────────────────────────

        // Codebook stub: floor/residue Init only asks for Dimensions, Entries and MapType.
        private class StubBook : ICodebook
        {
            public int Dimensions { get; set; } = 1;
            public int Entries { get; set; } = 1;
            public int MapType { get; set; } = 1;
            public float this[int entry, int dim] => 0f;
            public void Init(IPacket packet, IHuffman huffman) { }
            public int DecodeScalar(IPacket packet) => 0;
        }

        // floor1 setup packet (spec §7.2.2): partition classes, one class definition per class index
        // (dimensions - 1, subclasses, the masterbook index for a subclassed class, and always
        // 2^subclasses subclass book indices - libvorbis reads those even at subclass 0, where the value
        // must be 0 = "no book"), range/multiplier, range bits, then the x list. Book values are the raw
        // 8-bit stream fields.
        private static byte[] Floor1SetupPacket(int[] partitions, int[] classDims, int[] classSubclasses,
            int[] masterBooks, int[][] subclassBooks, int rangeMultiplierIndex, int rangeBits, int[] xPoints)
        {
            var w = new BitWriter().Write((ulong)partitions.Length, 5);
            foreach (var p in partitions) w.Write((ulong)p, 4);
            for (var i = 0; i < classDims.Length; i++)
            {
                w.Write((ulong)(classDims[i] - 1), 3);
                w.Write((ulong)classSubclasses[i], 2);
                if (classSubclasses[i] > 0)
                {
                    w.Write((ulong)masterBooks[i], 8);
                }
                foreach (var b in subclassBooks[i]) w.Write((ulong)b, 8);
            }
            w.Write((ulong)rangeMultiplierIndex, 2);
            w.Write((ulong)rangeBits, 4);
            foreach (var x in xPoints) w.Write((ulong)x, rangeBits);
            return w.ToArray();
        }

        private static int[][] NoBooks(int classes)
        {
            var books = new int[classes][];
            for (var i = 0; i < classes; i++) books[i] = new[] { 0 }; // 0 = "no book"
            return books;
        }

        private static int[] Sequence(int first, int count)
        {
            var values = new int[count];
            for (var i = 0; i < count; i++) values[i] = first + i;
            return values;
        }

        // 2 endpoints + `extraPoints` more. 65 (extraPoints = 63) is the most the spec allows (§7.2.2,
        // = libvorbis's VIF_POSIT 63 + the two endpoints); the x values stay below the 2^7 range so every
        // point is distinct, which the duplicate check in Init also enforces.
        private static byte[] Floor1PacketWithPoints(int extraPoints)
        {
            var eights = extraPoints / 8;
            var singles = extraPoints % 8;
            var partitions = new int[eights + singles];
            for (var i = 0; i < partitions.Length; i++) partitions[i] = i < eights ? 1 : 2;
            var classDims = singles > 0 ? new[] { 1, 8, 1 } : new[] { 1, 8 };
            return Floor1SetupPacket(partitions, classDims, new int[classDims.Length],
                null, NoBooks(classDims.Length), 0, 7, Sequence(1, extraPoints));
        }

        [Theory]
        [InlineData(63)] // 65 points: legal, must be accepted
        [InlineData(64)] // 66 points: one past the cap
        [InlineData(80)] // the 10×8 case the audit measured (82 points)
        public void Floor1_PointCountAgainstTheSpecCap(int extraPoints)
        {
            var floor = new Floor1();
            var ex = Record.Exception(() => floor.Init(
                new ByteArrayPacket(Floor1PacketWithPoints(extraPoints)), 1, 64, 64, new ICodebook[] { new StubBook() }));
            if (extraPoints == 63)
            {
                Assert.Null(ex); // the 65-point stream libvorbis decodes must not be rejected
            }
            else
            {
                Assert.IsType<InvalidDataException>(ex);
                Assert.Contains("too many points", ex.Message);
            }
        }

        [Theory]
        [InlineData(true)]  // partition class masterbook index
        [InlineData(false)] // subclass book index
        public void Floor1_CodebookIndexPastTheBookList_ThrowsInvalidDataException(bool masterBook)
        {
            // _classSubclasses > 0 makes Init read the masterbook index, then 2^subclasses book indices.
            var floor = new Floor1();
            var packet = new ByteArrayPacket(Floor1SetupPacket(
                partitions: new[] { 1 }, classDims: new[] { 1, 1 }, classSubclasses: new[] { 0, 1 },
                masterBooks: new[] { 0, masterBook ? 200 : 0 },
                subclassBooks: new[] { new[] { 0 }, new[] { 200, 0 } },
                rangeMultiplierIndex: 0, rangeBits: 4, xPoints: new[] { 8 }));

            var ex = Assert.Throws<InvalidDataException>(() => floor.Init(packet, 1, 64, 64, new ICodebook[] { new StubBook() }));
            Assert.Contains("codebook that does not exist", ex.Message);
        }

        [Fact]
        public void Floor1_PostsPastTheRange_AreClampedToTheDbTable()
        {
            // Range/multiplier pair 3 (index 2): _range = 86, multiplier = 3, so a post of 100 indexes
            // inverse_dB_table[300] -- IndexOutOfRangeException out of Apply, i.e. out of ReadSamples.
            // Clamped to _range - 1 = 85, 85 × 3 = 255 is the last table entry, inverse_dB_table[255] = 1.0f.
            var floor = new Floor1();
            floor.Init(new ByteArrayPacket(Floor1SetupPacket(
                partitions: new[] { 1 }, classDims: new[] { 1, 1 }, classSubclasses: new[] { 0, 0 },
                masterBooks: new[] { 0, 0 }, subclassBooks: NoBooks(2),
                rangeMultiplierIndex: 2, rangeBits: 4, xPoints: new[] { 8 })), 1, 64, 64, new ICodebook[] { new StubBook() });

            // Amplitude present, then the two endpoint posts; the one partition's single post has no book,
            // so it reads as 0 ("no change, copy the interpolated prediction").
            var data = floor.Unpack(new ByteArrayPacket(
                new BitWriter().Write(1, 1).Write(100, 7).Write(100, 7).ToArray()), 64, 0);

            var residue = new float[32];
            for (var i = 0; i < residue.Length; i++) residue[i] = 1f;
            var ex = Record.Exception(() => floor.Apply(data, 64, residue));

            Assert.Null(ex);
            Assert.All(residue, v => Assert.Equal(1f, v)); // every bin multiplied by table[255] == 1.0f
        }

        [Theory]
        [InlineData(true)]  // the class book
        [InlineData(false)] // a cascade book
        public void Residue0_CodebookIndexPastTheBookList_ThrowsInvalidDataException(bool classBook)
        {
            // begin(24), end(24), partition_size - 1(24), classifications - 1(6), class book(8),
            // then per class: low_bits(3), high-present(1) [+ high_bits(5)], then the cascade book indices.
            var w = new BitWriter().Write(0, 24).Write(0, 24).Write(0, 24).Write(0, 6);
            if (classBook)
            {
                w.Write(200, 8);
            }
            else
            {
                w.Write(0, 8);           // class book 0 exists
                w.Write(1, 3).Write(0, 1); // one cascade stage set -> one book index follows
                w.Write(200, 8);
            }

            var residue = new Residue0();
            var ex = Assert.Throws<InvalidDataException>(() => residue.Init(new ByteArrayPacket(w.ToArray()), 1, new ICodebook[] { new StubBook() }));
            Assert.Contains("codebook that does not exist", ex.Message);
        }

        // ── The decode path's mode index (audit finding 3) ────────────────────────

        [Theory]
        [InlineData(5)]  // first index past a 5-mode stream: _modeFieldBits = ilog(4) = 3 encodes 0..7
        [InlineData(7)]
        public void DecodeNextPacket_ModeIndexPastTheModeArray_IsABadPacket(int modeIndex)
        {
            // The seek path (GetPacketGranules) has always had this guard; the decode path read
            // _modes[modeIndex] straight. Built by hand because reaching it through the constructor needs a
            // full valid setup header; a stream with a non-power-of-two mode count is not something an
            // encoder emits, so no fixture can carry one.
            var decoder = (StreamDecoder)RuntimeHelpers.GetUninitializedObject(typeof(StreamDecoder));
            SetDecoderField(decoder, "_modes", new IMode[5]);
            SetDecoderField(decoder, "_modeFieldBits", 3);
            SetDecoderField(decoder, "_packetProvider",
                new FakeHeaderPacketProvider(new ByteArrayPacket(
                    new BitWriter().Write(0, 1 /* audio packet */).Write((ulong)modeIndex, 3).ToArray())));

            var decode = typeof(StreamDecoder).GetMethod("DecodeNextPacket", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var args = new object[8];
            var result = decode.Invoke(decoder, args);

            Assert.Null(result); // the "bad packet" answer, same as a failed mode.Decode
        }

        static void SetDecoderField(object target, string name, object value) =>
            typeof(StreamDecoder).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(target, value);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using NVorbis.Contracts;
using NVorbis.Ogg;
using Xunit;

namespace NVorbis.Tests
{
    // Regression tests for the seek/read robustness fixes made after reviewing master against
    // v0.10.5.  These exercise the recovery paths that no valid .ogg fixture can reach on its own,
    // by wrapping a real (decodable) packet provider in a decorator that injects a single, targeted
    // fault -- so the Vorbis headers and audio stay real while the specific failure is simulated.
    public class ReviewRegressionTests
    {
        private static string TestFile(string name) =>
            Path.Combine(AppContext.BaseDirectory, "TestFiles", name);

        private static IPacketProvider GetRealPacketProvider(string fileName, out ContainerReader containerReader)
        {
            var stream = File.OpenRead(TestFile(fileName));
            containerReader = new ContainerReader(stream, closeOnDispose: true);
            Assert.True(containerReader.TryInit());
            return containerReader.GetStreams()[0];
        }

        // A packet whose first (LSB-first) bit is 1: DecodeNextPacket treats "leads with a 1 bit" as
        // a bad/non-audio packet and returns null WITHOUT flagging end-of-stream -- exactly the
        // mid-stream corrupt-packet case that must not force a full read to EOF.
        private sealed class LeadOneBitPacket : DataPacket
        {
            private bool _read;
            protected override int TotalBits => 8;
            protected override int ReadNextByte() { if (_read) return -1; _read = true; return 0x01; }
            public override void Reset() { base.Reset(); _read = false; }
        }

        // Delegates everything to a real provider, but can (a) override SeekTo to simulate a
        // provider that rejects a particular seek, (b) splice in one corrupt packet mid-stream, and
        // (c) count GetGranuleCount calls (the expensive "read to EOF" path we must avoid).
        private sealed class FaultInjectingPacketProvider : IPacketProvider
        {
            private readonly IPacketProvider _inner;
            private bool _injectPending;

            public FaultInjectingPacketProvider(IPacketProvider inner) => _inner = inner;

            public Func<long, int, GetPacketGranuleCount, long> SeekToOverride;
            public int GetGranuleCountCalls;
            public bool BadPacketConsumed { get; private set; }

            public void InjectBadPacketNext() => _injectPending = true;

            public bool CanSeek => _inner.CanSeek;
            public int StreamSerial => _inner.StreamSerial;
            public int CurrentPage => _inner.CurrentPage;
            public int CurrentPacket => _inner.CurrentPacket;
            public IPacket PeekNextPacket() => _inner.PeekNextPacket();

            // Injects a fault into the codec-driven begin-of-stream peek (the ctor's offset resolution).
            public Func<int, int, GetPacketGranuleCount, long> PeekToPacketOverride;

            public IPacket GetNextPacket()
            {
                if (_injectPending)
                {
                    _injectPending = false;
                    BadPacketConsumed = true;
                    return new LeadOneBitPacket();
                }
                return _inner.GetNextPacket();
            }

            public long SeekTo(long granulePos, int preRoll, GetPacketGranuleCount getPacketGranuleCount) =>
                SeekToOverride != null
                    ? SeekToOverride(granulePos, preRoll, getPacketGranuleCount)
                    : _inner.SeekTo(granulePos, preRoll, getPacketGranuleCount);

            public long PeekTo(long granulePos, int preRoll, GetPacketGranuleCount getPacketGranuleCount) =>
                SeekToOverride != null
                    ? SeekToOverride(granulePos, preRoll, getPacketGranuleCount)
                    : _inner.PeekTo(granulePos, preRoll, getPacketGranuleCount);

            public void SeekTo(int pageIndex, int packetIndex) =>
                _inner.SeekTo(pageIndex, packetIndex);

            public void SetContentStart(int pageIndex, int packetIndex) =>
                _inner.SetContentStart(pageIndex, packetIndex);

            public long PeekTo(int pageIndex, int packetIndex, GetPacketGranuleCount getPacketGranuleCount) =>
                PeekToPacketOverride != null
                    ? PeekToPacketOverride(pageIndex, packetIndex, getPacketGranuleCount)
                    : _inner.PeekTo(pageIndex, packetIndex, getPacketGranuleCount);

            public long GetGranuleCount()
            {
                GetGranuleCountCalls++;
                return _inner.GetGranuleCount();
            }

            // Forward to the inner provider so the decoder's discrepancy policy reaches the real seek path.
            public Func<GranuleDiscrepancy, GranuleDiscrepancyResolution?> GranuleDiscrepancyHandler
            {
                get => _inner.GranuleDiscrepancyHandler;
                set => _inner.GranuleDiscrepancyHandler = value;
            }
        }

        // #4: a corrupt packet mid-stream makes ReadNextPacket return false with EOS unset.  The
        // drain path must NOT query TotalFrames there -- with HasAllPages still false that forces
        // GetPage(int.MaxValue), reading the whole remainder to EOF on the first glitch.
        [Fact]
        public void Read_MidStreamBadPacket_DoesNotForceReadToEof_AndKeepsPlaying()
        {
            var inner = GetRealPacketProvider("3test.ogg", out var cr);
            using (cr)
            {
                var prov = new FaultInjectingPacketProvider(inner);
                var decoder = new StreamDecoder(prov);

                var buf = new float[decoder.Channels * 128];

                // prime: decode some real audio (leaves HasAllPages false -- we never query the total)
                Assert.True(decoder.Read(buf) > 0);

                // splice in one corrupt packet as the next packet, then measure the read that drains it
                prov.InjectBadPacketNext();
                prov.GetGranuleCountCalls = 0;

                var guard = 0;
                while (guard++ < 50)
                {
                    var n = decoder.Read(buf);
                    Assert.True(n > 0, "decode stalled or stopped at the mid-stream glitch instead of recovering");
                    Assert.Equal(0, prov.GetGranuleCountCalls); // no forced read-to-EOF while draining mid-stream
                    if (prov.BadPacketConsumed) break;
                }

                Assert.True(prov.BadPacketConsumed, "the injected corrupt packet was never consumed");
                // recovery continues after the glitch, still without forcing the total
                Assert.True(decoder.Read(buf) > 0);
                Assert.Equal(0, prov.GetGranuleCountCalls);
            }
        }

        // #8: an interior seek whose one-packet pre-roll can't be walked (resync/continuation
        // boundary on a damaged stream) must keep playing by retrying without the pre-roll, not
        // strand the decoder at EOS.
        [Fact]
        public void SeekTo_InteriorTargetWithUnwalkablePreRoll_KeepsPlaying()
        {
            var inner = GetRealPacketProvider("3test.ogg", out var cr);
            using (cr)
            {
                var prov = new FaultInjectingPacketProvider(inner);
                var decoder = new StreamDecoder(prov);
                var total = decoder.TotalFrames;
                Assert.True(total > 4);

                // Reject only the pre-rolled seek (preRoll > 0), as if its walk-back crossed a
                // boundary; the no-pre-roll retry the fix performs must still land the seek.
                prov.SeekToOverride = (g, preRoll, f) =>
                    preRoll > 0
                        ? throw new ArgumentOutOfRangeException(nameof(g))
                        : inner.SeekTo(g, preRoll, f);

                var target = total / 2;
                decoder.SeekTo(target, SeekOrigin.Begin);

                // not stranded at EOS: a valid position and audio still decodes
                Assert.InRange(decoder.FramePosition, 0, total);
                Assert.True(decoder.Read(new float[decoder.Channels * 128]) > 0,
                    "seek stranded the decoder at end-of-stream instead of recovering");
            }
        }

        // #3: when the one-packet pre-roll can't be walked, the recovery must still emit the TARGET packet
        // (accepting a fade-in transient from the missing overlap) and land on the requested frame -- not
        // consume the target as priming and resume a block later.  Discriminated by frame count: dropping
        // the target packet yields fewer frames to EOS than a normal (pre-rolled) seek to the same target,
        // even though both report the same post-seek position.
        [Fact]
        public void SeekTo_UnwalkablePreRoll_EmitsTargetPacket_NotOneBlockLate()
        {
            // Reference: a normal (pre-rolled) seek to the target, decoded to end-of-stream.
            long total, refPos, refFrames;
            var refInner = GetRealPacketProvider("3test.ogg", out var crRef);
            using (crRef)
            {
                var decoder = new StreamDecoder(refInner);
                total = decoder.TotalFrames;
                decoder.SeekTo(total / 2, SeekOrigin.Begin);
                refPos = decoder.FramePosition;
                refFrames = DrainToEnd(decoder);
            }

            // Same target, but the pre-rolled seek is rejected (as if its walk-back crossed a resync
            // boundary), so the decoder must recover without pre-roll.
            long npPos, npFrames;
            var npInner = GetRealPacketProvider("3test.ogg", out var crNp);
            using (crNp)
            {
                var prov = new FaultInjectingPacketProvider(npInner);
                var decoder = new StreamDecoder(prov);
                var target = decoder.TotalFrames / 2;
                prov.SeekToOverride = (g, preRoll, f) =>
                    preRoll > 0
                        ? throw new ArgumentOutOfRangeException(nameof(g))
                        : npInner.SeekTo(g, preRoll, f);

                decoder.SeekTo(target, SeekOrigin.Begin);
                npPos = decoder.FramePosition;
                npFrames = DrainToEnd(decoder);
            }

            Assert.Equal(total / 2, refPos);
            Assert.Equal(total / 2, npPos);       // position is accurate in both
            Assert.Equal(refFrames, npFrames);    // no-pre-roll emits the target packet, not a block late
        }

        // #6 (consistency guard): on an issue #37 stream a decode-first-then-seek must produce the same audio
        // as a fresh seek to the same position.  The two paths resolve the granule offset differently (inline
        // decode vs. the seek shortcut), so the first-audio-packet index must be derived from the first data
        // page either way -- not from a field only the shortcut populates.  The specific snap-selects-packet-1
        // regression is pinned deterministically by
        // PacketProviderTests.SeekTo_SnapOnContinuationFirstDataPage_SelectsFirstAudioPacketNotHeaderTail;
        // this end-to-end check guards the broader decode-vs-seek invariant on a real file.
        [Theory]
        [InlineData(64)]
        [InlineData(256)]
        [InlineData(1024)]
        public void Seek_AfterDecodingFromStart_MatchesFreshSeek_Issue37(long target)
        {
            float[] FreshSeek()
            {
                using var reader = new VorbisReader(File.OpenRead(TestFile("issue37test.ogg")), closeOnDispose: true);
                reader.SeekTo(target, SeekOrigin.Begin);
                var buf = new float[reader.Channels * 256];
                var n = reader.ReadSamples(buf, 0, buf.Length);
                return buf.AsSpan(0, n).ToArray();
            }

            float[] DecodeThenSeek()
            {
                using var reader = new VorbisReader(File.OpenRead(TestFile("issue37test.ogg")), closeOnDispose: true);
                reader.ReadSamples(new float[reader.Channels * 512], 0, reader.Channels * 512); // decode from start first
                reader.SeekTo(target, SeekOrigin.Begin);
                var buf = new float[reader.Channels * 256];
                var n = reader.ReadSamples(buf, 0, buf.Length);
                return buf.AsSpan(0, n).ToArray();
            }

            Assert.Equal(FreshSeek(), DecodeThenSeek());
        }

        private static long DrainToEnd(StreamDecoder decoder)
        {
            var buf = new float[decoder.Channels * 1024];
            long frames = 0;
            int n;
            while ((n = decoder.Read(buf)) > 0) frames += n / decoder.Channels;
            return frames;
        }

        // Codec-driven begin-of-stream: after consuming the header packets the provider cursor sits on the
        // first audio packet; CurrentPage/CurrentPacket expose it, PeekTo(page,packet) reads its start granule
        // without moving, and SeekTo(page,packet) returns to it -- the container never infers where audio
        // begins.
        [Fact]
        public void CurrentPagePacket_ExposeCursor_AndPagePacketSeekReturnsToIt()
        {
            var provider = GetRealPacketProvider("3test.ogg", out var cr);
            using (cr)
            {
                // consume the three Vorbis headers; the cursor then sits on the first audio packet
                for (var i = 0; i < 3; i++) provider.GetNextPacket().Done();
                var page = provider.CurrentPage;
                var packet = provider.CurrentPacket;
                Assert.True(page >= 0 && packet >= 0);

                // PeekTo(page, packet) must not move the cursor
                provider.PeekTo(page, packet, _ => 0);
                Assert.Equal(page, provider.CurrentPage);
                Assert.Equal(packet, provider.CurrentPacket);

                // advance, then SeekTo(page, packet) must reposition back exactly to the captured position
                provider.GetNextPacket().Done();
                provider.GetNextPacket().Done();
                provider.SeekTo(page, packet);
                Assert.Equal(page, provider.CurrentPage);
                Assert.Equal(packet, provider.CurrentPacket);
            }
        }

        // #9: the begin-of-stream offset probe must not fail construction if the first data page is damaged
        // (provider throws InvalidDataException); 0.10.5 opened such streams and tolerated the problem later.
        // The constructor now resolves the offset eagerly via PeekTo(firstAudioPage, firstAudioPacket); the
        // exception must be swallowed there (offset pinned to 0), not surface, and the stream must stay usable.
        [Fact]
        public void GranuleOffsetProbeThrowsInvalidData_IsTolerated_AndStreamIsUsable()
        {
            var inner = GetRealPacketProvider("3test.ogg", out var cr);
            using (cr)
            {
                var prov = new FaultInjectingPacketProvider(inner)
                {
                    // the ctor's begin-of-stream peek hits a "damaged first page"
                    PeekToPacketOverride = (page, packet, f) => throw new InvalidDataException("damaged first data page")
                };

                var decoder = new StreamDecoder(prov); // must not throw: the probe fault is swallowed, offset -> 0
                Assert.NotNull(decoder);

                var total = decoder.TotalFrames;
                Assert.True(total > 0);

                // and the stream still decodes
                Assert.True(decoder.Read(new float[decoder.Channels * 128]) > 0);
            }
        }

        // #1 (most severe): querying TotalFrames/TotalTime mid-decode must not reposition the shared
        // packet provider.  The Total* getters resolve the stream's begin-of-stream offset lazily; before
        // the fix they did so with a *repositioning* PacketProvider.SeekTo(0, 0).  Reaching them while the
        // offset was still unresolved -- a small first read that hadn't yet decoded a granule-bearing
        // packet -- rewound the provider's cursor, so the next Read re-decoded consumed packets and emitted
        // garbled audio with a backward position jump.  PeekTo resolves the offset without moving the
        // cursor, so an interleaved Total* query is now inert.
        [Fact]
        public void TotalFramesQueriedMidDecode_DoesNotCorruptSubsequentReads()
        {
            // Straight decode in small chunks, no interleaved queries -- the reference output.
            var reference = DecodeAllInChunks("3test.ogg", queryTotalsEachChunk: false);

            // Same decode, but query TotalFrames + TotalTime after every chunk.  The first query lands
            // while the begin-of-stream offset is still unresolved: the exact corruption window.
            var withQueries = DecodeAllInChunks("3test.ogg", queryTotalsEachChunk: true);

            Assert.Equal(reference.Count, withQueries.Count);
            Assert.Equal(reference, withQueries); // bit-identical: no rewind, no duplicated/garbled samples
        }

        // #2: a seek to begin-of-stream must land exactly at frame 0 and reproduce the same leading samples
        // as a fresh decode.  The container returns the raw (possibly negative) BOS start granule; the
        // decoder's >= 0 clamp keeps SeekTo(0) from rolling forward past the start (issue #35).
        [Fact]
        public void SeekToZero_LandsAtStart_MatchesFreshDecode()
        {
            float[] fresh;
            var innerA = GetRealPacketProvider("3test.ogg", out var crA);
            using (crA)
            {
                var decoder = new StreamDecoder(innerA);
                var buf = new float[decoder.Channels * 256];
                var n = decoder.Read(buf);
                fresh = buf.AsSpan(0, n).ToArray();
            }

            var innerB = GetRealPacketProvider("3test.ogg", out var crB);
            using (crB)
            {
                var decoder = new StreamDecoder(innerB);
                decoder.Read(new float[decoder.Channels * 512]); // advance, then seek back to the start
                decoder.SeekTo(0L, SeekOrigin.Begin);

                Assert.Equal(0L, decoder.FramePosition);
                var afterSeek = new float[fresh.Length];
                var n = decoder.Read(afterSeek);
                Assert.Equal(fresh.Length, n);
                Assert.Equal(fresh, afterSeek);
            }
        }

        private static List<float> DecodeAllInChunks(string fileName, bool queryTotalsEachChunk)
        {
            var provider = GetRealPacketProvider(fileName, out var cr);
            using (cr)
            {
                var decoder = new StreamDecoder(provider);
                var all = new List<float>();

                // Deliberately tiny: the first read decodes only the leading packet(s) of the first data
                // page, so the begin-of-stream offset stays unresolved when the first Total* query fires.
                var buf = new float[decoder.Channels * 16];
                var lastPosition = -1L;
                int read;
                while ((read = decoder.Read(buf)) > 0)
                {
                    for (var i = 0; i < read; i++) all.Add(buf[i]);

                    if (queryTotalsEachChunk)
                    {
                        _ = decoder.TotalFrames;
                        _ = decoder.TotalTime;
                    }

                    // A rewind surfaces as a backward position jump; position must only advance.
                    Assert.True(decoder.FramePosition >= lastPosition);
                    lastPosition = decoder.FramePosition;
                }

                return all;
            }
        }
    }
}

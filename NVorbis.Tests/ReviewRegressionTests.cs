using System;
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
            public IPacket PeekNextPacket() => _inner.PeekNextPacket();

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

        // #9: the ctor's granule-offset probe SeekTo(0, 0) must not fail construction if the first
        // data page is damaged (provider throws InvalidDataException); 0.10.5 opened such streams.
        [Fact]
        public void Constructor_SeekProbeThrowsInvalidData_DoesNotThrow_AndStreamIsUsable()
        {
            var inner = GetRealPacketProvider("3test.ogg", out var cr);
            using (cr)
            {
                var prov = new FaultInjectingPacketProvider(inner)
                {
                    // the (0, 0) probe hits a "damaged first page"; other seeks pass through
                    SeekToOverride = (g, preRoll, f) =>
                        g == 0
                            ? throw new InvalidDataException("damaged first data page")
                            : inner.SeekTo(g, preRoll, f)
                };

                var decoder = new StreamDecoder(prov); // must not throw
                Assert.NotNull(decoder);

                // offset defaults to 0 and decoding proceeds normally
                Assert.True(decoder.Read(new float[decoder.Channels * 128]) > 0);
            }
        }
    }
}

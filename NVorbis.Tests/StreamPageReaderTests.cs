using NVorbis.Contracts;
using NVorbis.Contracts.Ogg;
using NVorbis.Ogg;
using System;
using Xunit;

namespace NVorbis.Tests
{
    public class StreamPageReaderTests
    {
        private sealed class MockPageData : IPageData
        {
            public int ReadPageAtCallCount;
            public int GetPacketCallCount;

            // Fixed page state: a single non-continued audio page at offset 100
            public long PageOffset => 100;
            public int StreamSerial => 0x1234;
            public int SequenceNumber => 1;
            public PageFlags PageFlags => PageFlags.None;
            public long GranulePosition => 1024;
            public short PacketCount => 1;
            public bool? IsResync => false;
            public bool IsContinued => false;
            public int PageOverhead => 27;
            public int FirstPacketLength => 2;
            public long ContainerBits => 0;
            public long WasteBits => 0;

            public void Lock() { }
            public bool Release() => true;
            public bool ReadNextPage() => false;
            public bool ReadPageAt(long offset) { ReadPageAtCallCount++; return true; }
            public Memory<byte> GetPacket(int packetIndex)
            {
                GetPacketCallCount++;
                return packetIndex == 0 ? new Memory<byte>(new byte[] { 0x01, 0x02 }) : Memory<byte>.Empty;
            }
            public void Dispose() { }
        }

        [Fact]
        public void GetPage_ReadsHeaderOnly_GetPagePacketAsksForBytesOnDemand()
        {
            var mock = new MockPageData();
            var spr = new StreamPageReader(mock, mock.StreamSerial);

            // register the page (uses current mock state — no ReadPageAt)
            spr.AddPage();

            // GetPage fetches header/metadata only.  It must NOT read the page body: seek walks
            // touch pages for their granule/flags and never consume packets, so forcing a body
            // read here would add avoidable I/O per walked page.
            spr.GetPage(0, out _, out _, out _, out _, out _, out _);
            Assert.Equal(0, mock.GetPacketCallCount);

            // GetPagePacket is what asks the page reader for packet bytes.
            spr.GetPagePacket(0, 0);
            Assert.Equal(1, mock.GetPacketCallCount);
        }

        [Fact]
        public void GetPagePackets_AfterGetPage_ReturnsCorrectData()
        {
            var mock = new MockPageData();
            var spr = new StreamPageReader(mock, mock.StreamSerial);
            spr.AddPage();

            spr.GetPage(0, out _, out _, out _, out _, out _, out _);
            var packet = spr.GetPagePacket(0, 0);

            Assert.Equal(new byte[] { 0x01, 0x02 }, packet.ToArray());
            Assert.True(spr.GetPagePacket(0, 1).IsEmpty); // no such packet on the page
        }
    }
}

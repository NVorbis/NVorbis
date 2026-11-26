using NVorbis.Contracts;
using NVorbis.Contracts.Ogg;
using NVorbis.Ogg;
using System;
using System.Collections.Generic;
using Xunit;

namespace NVorbis.Tests
{
    public class PacketTests
    {
        private sealed class StubPacketReader : IPacketReader
        {
            private readonly Dictionary<int, byte[]> _pages;
            internal StubPacketReader(Dictionary<int, byte[]> pages) => _pages = pages;
            public Memory<byte> GetPacketData(int key) => _pages[key];
            public void InvalidatePacketCache(IPacket packet) { }
        }

        // Mirrors how PacketProvider builds a packet on a reused instance: Init, add the parts, report the byte
        // count. The data itself is fetched lazily from the reader when the packet is read.
        private static Packet MakePacket(StubPacketReader reader, int[] keys, byte[][] parts, bool isResync = false, Packet reuse = null)
        {
            var packet = reuse ?? new Packet(reader);
            packet.Init(isResync);
            var bytes = 0;
            for (var i = 0; i < keys.Length; i++)
            {
                packet.DataParts.Add(keys[i]);
                bytes += parts[i].Length;
            }
            packet.SetDataByteCount(bytes);
            return packet;
        }

        private static ulong ReadByte(IPacket p) => p.ReadBits(8);

        // ── single-page ──────────────────────────────────────────────────────

        [Fact]
        public void SinglePage_BitsRemaining_MatchesDataLength()
        {
            var data = new byte[] { 1, 2, 3, 4 };
            var reader = new StubPacketReader(new Dictionary<int, byte[]> { [0] = data });
            IPacket packet = MakePacket(reader, new[] { 0 }, new[] { data });

            Assert.Equal(data.Length * 8, packet.BitsRemaining);
        }

        [Fact]
        public void SinglePage_ReadBits_ReturnsCorrectSequence()
        {
            var data = new byte[] { 0xAB, 0xCD, 0xEF };
            var reader = new StubPacketReader(new Dictionary<int, byte[]> { [0] = data });
            IPacket packet = MakePacket(reader, new[] { 0 }, new[] { data });

            Assert.Equal(0xABu, ReadByte(packet));
            Assert.Equal(0xCDu, ReadByte(packet));
            Assert.Equal(0xEFu, ReadByte(packet));
            Assert.Equal(0, packet.BitsRemaining);
        }

        [Fact]
        public void SinglePage_ReadBitsAtEnd_ReturnsZeroCount()
        {
            var data = new byte[] { 0xFF };
            var reader = new StubPacketReader(new Dictionary<int, byte[]> { [0] = data });
            var packet = MakePacket(reader, new[] { 0 }, new[] { data });

            ReadByte(packet); // exhaust
            var val = packet.TryPeekBits(8, out var bitsRead);
            Assert.Equal(0, bitsRead);
        }

        [Fact]
        public void SinglePage_Reset_RestartsReadPosition()
        {
            var data = new byte[] { 0x42, 0x99 };
            var reader = new StubPacketReader(new Dictionary<int, byte[]> { [0] = data });
            IPacket packet = MakePacket(reader, new[] { 0 }, new[] { data });

            ReadByte(packet); // consume first byte
            packet.Reset();

            Assert.Equal(0x42u, ReadByte(packet));
        }

        // ── multi-page ───────────────────────────────────────────────────────

        [Fact]
        public void MultiPage_ReadBits_SpansPageBoundary()
        {
            const int key0 = (0 << 8) | 0;
            const int key1 = 1 << 8;
            var part0 = new byte[] { 0xAA, 0xBB };
            var part1 = new byte[] { 0xCC, 0xDD };
            var reader = new StubPacketReader(new Dictionary<int, byte[]>
            {
                [key0] = part0,
                [key1] = part1,
            });
            IPacket packet = MakePacket(reader, new[] { key0, key1 }, new[] { part0, part1 });

            // total spans both parts up front, before any continuation body is read
            Assert.Equal((part0.Length + part1.Length) * 8, packet.BitsRemaining);

            Assert.Equal(0xAAu, ReadByte(packet));
            Assert.Equal(0xBBu, ReadByte(packet));
            Assert.Equal(0xCCu, ReadByte(packet));
            Assert.Equal(0xDDu, ReadByte(packet));
            Assert.Equal(0, packet.BitsRemaining);
        }

        [Fact]
        public void MultiPage_ThreePages_ReadsBeyondSecondPageBoundary()
        {
            const int key0 = (0 << 8) | 0;
            const int key1 = 1 << 8;
            const int key2 = 2 << 8;
            var part0 = new byte[] { 0x01 };
            var part1 = new byte[] { 0x02 };
            var part2 = new byte[] { 0x03 };
            var reader = new StubPacketReader(new Dictionary<int, byte[]>
            {
                [key0] = part0,
                [key1] = part1,
                [key2] = part2,
            });
            IPacket packet = MakePacket(reader, new[] { key0, key1, key2 }, new[] { part0, part1, part2 });

            // total spans all three parts up front, before any continuation body is read
            Assert.Equal((part0.Length + part1.Length + part2.Length) * 8, packet.BitsRemaining);

            Assert.Equal(0x01u, ReadByte(packet));
            Assert.Equal(0x02u, ReadByte(packet));
            Assert.Equal(0x03u, ReadByte(packet));
            Assert.Equal(0, packet.BitsRemaining);
        }

        [Fact]
        public void MultiPage_Reset_RestartsReadPosition()
        {
            const int key0 = (0 << 8) | 0;
            const int key1 = 1 << 8;
            var part0 = new byte[] { 0x11, 0x22 };
            var part1 = new byte[] { 0x33, 0x44 };
            var reader = new StubPacketReader(new Dictionary<int, byte[]>
            {
                [key0] = part0,
                [key1] = part1,
            });
            IPacket packet = MakePacket(reader, new[] { key0, key1 }, new[] { part0, part1 });

            ReadByte(packet);
            ReadByte(packet);
            ReadByte(packet);
            ReadByte(packet);
            Assert.Equal(0, packet.BitsRemaining);

            // Reset must restore the full total, not a value that drifted while reading
            packet.Reset();
            Assert.Equal((part0.Length + part1.Length) * 8, packet.BitsRemaining);

            Assert.Equal(0x11u, ReadByte(packet));
        }

        // A packet that ends exactly on a page boundary (255 * n bytes) has a ZERO-LENGTH part on the
        // continuation page (finding 21, issue28test.ogg has two such pages). The part-walk loop must step over
        // it: reading the bytes that exist works, and reading past the end says "no bits" instead of indexing
        // an empty span.
        [Fact]
        public void MultiPage_EmptyContinuationTail_ReadsTheBytesThatExist()
        {
            const int key0 = (0 << 8) | 0;
            const int key1 = 1 << 8;
            var part0 = new byte[] { 0x5A, 0xA5 };
            var part1 = Array.Empty<byte>();
            var reader = new StubPacketReader(new Dictionary<int, byte[]>
            {
                [key0] = part0,
                [key1] = part1,
            });
            IPacket packet = MakePacket(reader, new[] { key0, key1 }, new[] { part0, part1 });

            Assert.Equal(part0.Length * 8, packet.BitsRemaining);
            Assert.Equal(0x5Au, ReadByte(packet));
            Assert.Equal(0xA5u, ReadByte(packet));
            Assert.Equal(0, packet.BitsRemaining);

            // reading past the end reports the truth, it does not throw
            packet.TryPeekBits(8, out var bitsRead);
            Assert.Equal(0, bitsRead);
        }

        // The provider hands out the same instance for consecutive packets (see PacketProvider.CreatePacket),
        // so Init must reset everything a previous packet left behind: read position, the part list, the total,
        // and the granule / end-of-stream / resync state.
        [Fact]
        public void ReusedInstance_ReadsTheNewPacketOnly()
        {
            const int key0 = (0 << 8) | 0;
            const int key1 = 1 << 8;
            var first = new byte[] { 0x01, 0x02, 0x03, 0x04 };
            var tail = new byte[] { 0x05, 0x06 };
            var reader = new StubPacketReader(new Dictionary<int, byte[]>
            {
                [key0] = first,
                [key1] = tail,
            });

            var packet = MakePacket(reader, new[] { key0, key1 }, new[] { first, tail });
            packet.GranulePosition = 4096L;
            packet.IsEndOfStream = true;
            packet.ContainerOverheadBits = 216;
            for (var i = 0; i < 3; i++) ReadByte(packet);

            var reused = MakePacket(reader, new[] { key1 }, new[] { tail }, isResync: true, reuse: packet);
            Assert.True(ReferenceEquals(packet, reused));

            // nothing of the previous packet leaks through
            Assert.Null(reused.GranulePosition);
            Assert.False(reused.IsEndOfStream);
            Assert.Equal(0, reused.ContainerOverheadBits);
            Assert.True(((DataPacket)reused).IsResync);
            Assert.Equal(tail.Length * 8, reused.BitsRemaining);
            Assert.Equal(0x05u, ReadByte(reused));
            Assert.Equal(0x06u, ReadByte(reused));
            Assert.Equal(0, reused.BitsRemaining);
        }

        // Data is fetched when the packet is read, not when it is created: the pages a packet spans are read
        // after it was built (a continued packet walks its continuation pages), so the bytes must not be
        // captured up front.
        [Fact]
        public void DataIsFetchedOnRead_NotOnCreate()
        {
            var counting = new CountingPacketReader();
            var packet = new Packet(counting);
            packet.Init(false);
            packet.DataParts.Add(0);
            packet.SetDataByteCount(4);

            Assert.Equal(0, counting.FetchCount);

            ((IPacket)packet).ReadBits(8);
            Assert.Equal(1, counting.FetchCount);
        }

        private sealed class CountingPacketReader : IPacketReader
        {
            internal int FetchCount;
            public Memory<byte> GetPacketData(int key)
            {
                FetchCount++;
                return new Memory<byte>(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD });
            }
            public void InvalidatePacketCache(IPacket packet) { }
        }
    }
}

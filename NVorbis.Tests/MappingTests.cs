using System;
using System.Collections.Generic;
using System.IO;
using Xunit;
using NVorbis.Contracts;

namespace NVorbis.Tests
{
    public class MappingTests
    {
        // Minimal DataPacket backed by a fixed byte array.
        // Vorbis reads bits LSB-first; DataPacket handles the bit unpacking.
        private class ByteArrayPacket : DataPacket
        {
            private readonly byte[] _data;
            private int _pos;

            public ByteArrayPacket(byte[] data) => _data = data;

            protected override int TotalBits => _data.Length * 8;
            protected override int ReadNextByte() => _pos < _data.Length ? _data[_pos++] : -1;
        }

        // Builds a two-byte mapping header for a 2-channel, 2-submap stream
        // with no coupling and the given mux[0] value (4 bits, LSB-first).
        //
        // Bit layout (LSB-first within each byte):
        //   byte 0: bit0=1 (hasSubmaps), bits1-4=0001 (submapCount-1=1→count=2),
        //           bit5=0 (noCoupling), bits6-7=00 (reserved)
        //   byte 1: bits8-11=mux[0], bits12-15=mux[1]=0
        private static byte[] MuxHeader(int mux0Value)
        {
            // byte 0 = 0b00000011 = 3 (fixed for this configuration)
            // byte 1: mux[0] in bits 0-3
            return new byte[] { 0x03, (byte)(mux0Value & 0x0F) };
        }

        [Fact]
        public void MuxEqualToSubmapCount_ThrowsInvalidDataException()
        {
            // mux[0] = 2, submapCount = 2  →  index equals the array length: OOB
            var packet = new ByteArrayPacket(MuxHeader(mux0Value: 2));
            var mapping = new Mapping();

            Assert.Throws<InvalidDataException>(() =>
                mapping.Init(packet, channels: 2,
                    floors: new IFloor[0], residues: new IResidue[0], mdct: null));
        }

        [Fact]
        public void MuxGreaterThanSubmapCount_ThrowsInvalidDataException()
        {
            // mux[0] = 3, submapCount = 2  →  was already caught before the fix
            var packet = new ByteArrayPacket(MuxHeader(mux0Value: 3));
            var mapping = new Mapping();

            Assert.Throws<InvalidDataException>(() =>
                mapping.Init(packet, channels: 2,
                    floors: new IFloor[0], residues: new IResidue[0], mdct: null));
        }

        private class StubFloorData : IFloorData
        {
            private readonly bool _hasEnergy;
            public StubFloorData(bool hasEnergy) => _hasEnergy = hasEnergy;
            public bool ExecuteChannel => (ForceEnergy || _hasEnergy) && !ForceNoEnergy;
            public bool ForceEnergy { get; set; }
            public bool ForceNoEnergy { get; set; }
        }

        // reports energy only for the channels it is given
        private class StubFloor : IFloor
        {
            private readonly int[] _channelsWithEnergy;
            public StubFloor(params int[] channelsWithEnergy) => _channelsWithEnergy = channelsWithEnergy;
            public void Init(IPacket packet, int channels, int block0Size, int block1Size, ICodebook[] codebooks) { }
            public IFloorData Unpack(IPacket packet, int blockSize, int channel) =>
                new StubFloorData(Array.IndexOf(_channelsWithEnergy, channel) != -1);
            public void Apply(IFloorData floorData, int blockSize, float[] residue) { }
        }

        private class RecordingResidue : IResidue
        {
            public float[][] Buffer;
            public bool[] DoNotDecode;
            public void Init(IPacket packet, int channels, ICodebook[] codebooks) { }
            public void Decode(IPacket packet, bool[] doNotDecodeChannel, int blockSize, float[][] buffer)
            {
                Buffer = (float[][])buffer.Clone();
                DoNotDecode = (bool[])doNotDecodeChannel.Clone();
            }
        }

        private class StubMdct : IMdct
        {
            public void Reverse(float[] samples, int sampleCount) { }
        }

        // packs (value, bitCount) pairs LSB-first, the order Vorbis reads them in
        private static byte[] Pack(params (int Value, int Bits)[] fields)
        {
            var bits = new List<bool>();
            foreach (var (value, count) in fields)
            {
                for (var i = 0; i < count; i++) bits.Add((value >> i & 1) != 0);
            }
            var bytes = new byte[(bits.Count + 7) / 8];
            for (var i = 0; i < bits.Count; i++)
            {
                if (bits[i]) bytes[i / 8] |= (byte)(1 << i % 8);
            }
            return bytes;
        }

        [Fact]
        public void EachSubmapDecodesOnlyItsOwnChannels()
        {
            // 4 channels: 0 and 2 are coupled and in submap 0 with silent channel 3; 1 is in submap 1.
            var header = Pack(
                (1, 1), (1, 4),                         // two submaps
                (1, 1), (0, 8), (0, 2), (2, 2),         // one coupling step: magnitude 0, angle 2
                (0, 2),                                 // reserved
                (0, 4), (1, 4), (0, 4), (0, 4),         // mux
                (0, 8), (0, 8), (0, 8),                 // submap 0: floor 0, residue 0
                (0, 8), (0, 8), (1, 8));                // submap 1: floor 0, residue 1
            var residues = new[] { new RecordingResidue(), new RecordingResidue() };
            var mapping = new Mapping();
            mapping.Init(new ByteArrayPacket(header), 4, new IFloor[] { new StubFloor(0, 1) }, residues, new StubMdct());

            var buffer = new[] { new float[8], new float[8], new float[8], new float[8] };
            mapping.DecodePacket(null, 8, 4, buffer);

            Assert.Equal(3, residues[0].Buffer.Length);
            Assert.Same(buffer[0], residues[0].Buffer[0]);
            Assert.Same(buffer[2], residues[0].Buffer[1]);
            Assert.Same(buffer[3], residues[0].Buffer[2]);
            // channel 2 has no energy of its own, but its coupled partner does, so its residue is in the packet
            Assert.Equal(new[] { false, false, true }, residues[0].DoNotDecode);

            Assert.Same(buffer[1], Assert.Single(residues[1].Buffer));
            Assert.Equal(new[] { false }, residues[1].DoNotDecode);
        }
    }
}

using NVorbis.Contracts;

namespace NVorbis
{
    class StreamStats : IStreamStats
    {
        private int _sampleRate;

        // Each slot packs (bits: int hi, samples: int lo) so a reader gets a consistent pair from a
        // single 64-bit read -- never (bits from one packet, samples from another).
        private long _packetSlot0;
        private long _packetSlot1;
        private int _packetIndex;

        private long _totalSamples;
        private long _audioBits;
        private long _headerBits;
        private long _containerBits;
        private long _wasteBits;
        private int _packetCount;

        // Threading model: AddPacket/ResetStats run on the single decode thread; a monitoring/UI thread
        // may read the properties below concurrently.  The 64-bit accumulators are plain fields -- on the
        // 64-bit runtimes NVorbis targets an aligned 8-byte read/write is already atomic, so a reader
        // never observes a torn value and no lock/Interlocked is needed on the decode hot path.  (On a
        // 32-bit runtime a reader could catch a half-updated accumulator, but these feed an
        // already-approximate bitrate where a one-packet skew is harmless.)

        private static long Pack(int bits, int samples) => ((long)bits << 32) | (uint)samples;
        private static int UnpackBits(long slot) => (int)(slot >> 32);
        private static int UnpackSamples(long slot) => (int)slot;

        public int EffectiveBitRate
        {
            get
            {
                var samples = _totalSamples;
                var bits = _audioBits + _headerBits + _containerBits + _wasteBits;
                // double, not float: bits is a large accumulated long; float's 24-bit mantissa would lose
                // precision. Called once per query, not per sample, so the cost is irrelevant.
                return samples > 0 ? (int)(((double)bits / samples) * _sampleRate) : 0;
            }
        }

        public int InstantBitRate
        {
            get
            {
                var slot0 = _packetSlot0;
                var slot1 = _packetSlot1;
                var bits = UnpackBits(slot0) + UnpackBits(slot1);
                var samples = UnpackSamples(slot0) + UnpackSamples(slot1);
                return samples > 0 ? (int)(((double)bits / samples) * _sampleRate) : 0;
            }
        }

        public long ContainerBits => _containerBits;

        public long OverheadBits => _headerBits;

        public long AudioBits => _audioBits;

        public long WasteBits => _wasteBits;

        public int PacketCount => _packetCount;

        public void ResetStats()
        {
            _packetSlot0 = 0L;
            _packetSlot1 = 0L;
            _packetIndex = 0;
            _packetCount = 0;
            _audioBits = 0L;
            _totalSamples = 0L;
            _headerBits = 0L;
            _containerBits = 0L;
            _wasteBits = 0L;
        }

        internal void SetSampleRate(int sampleRate)
        {
            _sampleRate = sampleRate;
            ResetStats();
        }

        internal void AddPacket(int samples, int bits, int waste, int container)
        {
            if (samples >= 0)
            {
                // audio packet
                _audioBits += bits;
                _wasteBits += waste;
                _containerBits += container;
                _totalSamples += samples;
                var slot = Pack(bits + waste, samples);
                if (_packetIndex == 0)
                    _packetSlot0 = slot;
                else
                    _packetSlot1 = slot;
                _packetCount++;
                if (++_packetIndex == 2)
                    _packetIndex = 0;
            }
            else
            {
                // header packet
                _headerBits += bits;
                _wasteBits += waste;
                _containerBits += container;
            }
        }
    }
}

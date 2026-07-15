using NVorbis.Contracts;
using System.Threading;

namespace NVorbis
{
    class StreamStats : IStreamStats
    {
        private int _sampleRate;

        // Each slot packs (bits: int hi, samples: int lo) so InstantBitRate reads
        // a consistent pair with a single Volatile.Read — no lock required.
        private long _packetSlot0;
        private long _packetSlot1;
        private int _packetIndex;

        private long _totalSamples;
        private long _audioBits;
        private long _headerBits;
        private long _containerBits;
        private long _wasteBits;
        private int _packetCount;

        private static long Pack(int bits, int samples) => ((long)bits << 32) | (uint)samples;
        private static int UnpackBits(long slot) => (int)(slot >> 32);
        private static int UnpackSamples(long slot) => (int)slot;

        public int EffectiveBitRate
        {
            get
            {
                // AddPacket runs on the decode thread; a monitoring/UI thread may read this
                // concurrently.  Read each 64-bit accumulator via Volatile so a 32-bit runtime
                // can't observe a torn (half-updated) value -- the same lock-free discipline the
                // InstantBitRate slots use.  The five reads aren't a single atomic snapshot, but
                // an at-most-one-packet skew only nudges an already-approximate bitrate.
                var samples = Volatile.Read(ref _totalSamples);
                var bits = Volatile.Read(ref _audioBits) + Volatile.Read(ref _headerBits)
                    + Volatile.Read(ref _containerBits) + Volatile.Read(ref _wasteBits);
                // double, not float: bits is a large accumulated long; float's 24-bit mantissa would lose
                // precision. Called once per query, not per sample, so the cost is irrelevant.
                return samples > 0 ? (int)(((double)bits / samples) * _sampleRate) : 0;
            }
        }

        // The ONLY member with a cross-thread guarantee: packed bits/samples read via Volatile.Read so a UI
        // thread never sees a torn pair while decode runs on a background thread. Every other field here is
        // plain, decode-thread-only, and NOT safe to read from another thread.
        public int InstantBitRate
        {
            get
            {
                var slot0 = Volatile.Read(ref _packetSlot0);
                var slot1 = Volatile.Read(ref _packetSlot1);
                var bits = UnpackBits(slot0) + UnpackBits(slot1);
                var samples = UnpackSamples(slot0) + UnpackSamples(slot1);
                return samples > 0 ? (int)(((double)bits / samples) * _sampleRate) : 0;
            }
        }

        public long ContainerBits => Volatile.Read(ref _containerBits);

        public long OverheadBits => Volatile.Read(ref _headerBits);

        public long AudioBits => Volatile.Read(ref _audioBits);

        public long WasteBits => Volatile.Read(ref _wasteBits);

        public int PacketCount => _packetCount;

        public void ResetStats()
        {
            Volatile.Write(ref _packetSlot0, 0L);
            Volatile.Write(ref _packetSlot1, 0L);
            _packetIndex = 0;
            _packetCount = 0;
            Volatile.Write(ref _audioBits, 0);
            Volatile.Write(ref _totalSamples, 0);
            Volatile.Write(ref _headerBits, 0);
            Volatile.Write(ref _containerBits, 0);
            Volatile.Write(ref _wasteBits, 0);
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
                // audio packet -- single writer (decode thread), but store via Volatile so a
                // concurrent reader on a 32-bit runtime can't tear these 64-bit accumulators.
                Volatile.Write(ref _audioBits, _audioBits + bits);
                Volatile.Write(ref _wasteBits, _wasteBits + waste);
                Volatile.Write(ref _containerBits, _containerBits + container);
                Volatile.Write(ref _totalSamples, _totalSamples + samples);
                var slot = Pack(bits + waste, samples);
                if (_packetIndex == 0)
                    Volatile.Write(ref _packetSlot0, slot);
                else
                    Volatile.Write(ref _packetSlot1, slot);
                _packetCount++;
                if (++_packetIndex == 2)
                    _packetIndex = 0;
            }
            else
            {
                // header packet
                Volatile.Write(ref _headerBits, _headerBits + bits);
                Volatile.Write(ref _wasteBits, _wasteBits + waste);
                Volatile.Write(ref _containerBits, _containerBits + container);
            }
        }
    }
}

using NVorbis.Contracts;
using System.Threading;

namespace NVorbis
{
    class StreamStats : IStreamStats
    {
        private int _sampleRate;

        // Each slot packs (bits: int hi, samples: int lo) so InstantBitRate reads
        // a consistent pair with a single Interlocked.Read — no lock required.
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
                // concurrently.  Read each 64-bit accumulator via Interlocked so a 32-bit runtime
                // can't observe a torn (half-updated) value -- Volatile only orders the access, it does
                // NOT make an 8-byte read atomic on x86; only Interlocked.Read does.  The five reads
                // aren't a single atomic snapshot, but an at-most-one-packet skew only nudges an
                // already-approximate bitrate.
                var samples = Interlocked.Read(ref _totalSamples);
                var bits = Interlocked.Read(ref _audioBits) + Interlocked.Read(ref _headerBits)
                    + Interlocked.Read(ref _containerBits) + Interlocked.Read(ref _wasteBits);
                // double, not float: bits is a large accumulated long; float's 24-bit mantissa would lose
                // precision. Called once per query, not per sample, so the cost is irrelevant.
                return samples > 0 ? (int)(((double)bits / samples) * _sampleRate) : 0;
            }
        }

        // Packs each packet's (bits, samples) into one 64-bit slot so a UI thread reads a consistent pair
        // with a single Interlocked.Read -- never a torn (bits from one packet, samples from another) pair --
        // while decode writes on a background thread.  The 64-bit accumulators below share the same
        // Interlocked discipline; the int fields (_sampleRate, _packetCount) are already atomic to read.
        public int InstantBitRate
        {
            get
            {
                var slot0 = Interlocked.Read(ref _packetSlot0);
                var slot1 = Interlocked.Read(ref _packetSlot1);
                var bits = UnpackBits(slot0) + UnpackBits(slot1);
                var samples = UnpackSamples(slot0) + UnpackSamples(slot1);
                return samples > 0 ? (int)(((double)bits / samples) * _sampleRate) : 0;
            }
        }

        public long ContainerBits => Interlocked.Read(ref _containerBits);

        public long OverheadBits => Interlocked.Read(ref _headerBits);

        public long AudioBits => Interlocked.Read(ref _audioBits);

        public long WasteBits => Interlocked.Read(ref _wasteBits);

        public int PacketCount => _packetCount;

        public void ResetStats()
        {
            Interlocked.Exchange(ref _packetSlot0, 0L);
            Interlocked.Exchange(ref _packetSlot1, 0L);
            _packetIndex = 0;
            _packetCount = 0;
            Interlocked.Exchange(ref _audioBits, 0L);
            Interlocked.Exchange(ref _totalSamples, 0L);
            Interlocked.Exchange(ref _headerBits, 0L);
            Interlocked.Exchange(ref _containerBits, 0L);
            Interlocked.Exchange(ref _wasteBits, 0L);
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
                // audio packet -- single writer (decode thread), but accumulate via Interlocked so the
                // 64-bit store is atomic: a concurrent reader on a 32-bit runtime can't tear these
                // accumulators (a plain or Volatile 8-byte write is two 32-bit stores on x86).
                Interlocked.Add(ref _audioBits, bits);
                Interlocked.Add(ref _wasteBits, waste);
                Interlocked.Add(ref _containerBits, container);
                Interlocked.Add(ref _totalSamples, samples);
                var slot = Pack(bits + waste, samples);
                if (_packetIndex == 0)
                    Interlocked.Exchange(ref _packetSlot0, slot);
                else
                    Interlocked.Exchange(ref _packetSlot1, slot);
                _packetCount++;
                if (++_packetIndex == 2)
                    _packetIndex = 0;
            }
            else
            {
                // header packet
                Interlocked.Add(ref _headerBits, bits);
                Interlocked.Add(ref _wasteBits, waste);
                Interlocked.Add(ref _containerBits, container);
            }
        }
    }
}

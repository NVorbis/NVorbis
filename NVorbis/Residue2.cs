using NVorbis.Contracts;
using System;

namespace NVorbis
{
    // all channels in one pass, interleaved
    class Residue2 : Residue0
    {
        public override void Decode(IPacket packet, bool[] doNotDecodeChannel, int blockSize, float[][] buffer)
        {
            // Since we're doing all channels in a single pass, the block size has to be multiplied.
            // The channel count is the submap's (buffer.Length), not the stream's. If any channel has energy
            // they are all coded, so the individual flags don't skip anything here (spec 8.6.5).
            if (Array.IndexOf(doNotDecodeChannel, false) != -1)
            {
                DecodeVectors(packet, 1, null, blockSize * buffer.Length, buffer);
            }
        }

        // Implements Vorbis residue-type-2 channel interleaving directly, with no intermediate flat buffer:
        // chPtr wraps across channels and offset advances only every channels'th write. Reads like arbitrary
        // modular arithmetic without the spec's residue-type-2 interleaving definition open alongside it.
        protected override bool WriteVectors(ICodebook codebook, IPacket packet, float[][] residue, int channel, int offset, int partitionSize)
        {
            var channels = residue.Length;
            var chPtr = 0;

            offset /= channels;
            for (int c = 0; c < partitionSize;)
            {
                var entry = codebook.DecodeScalar(packet);
                if (entry == -1)
                {
                    return true;
                }
                for (var d = 0; d < codebook.Dimensions; d++, c++)
                {
                    residue[chPtr][offset] += codebook[entry, d];
                    if (++chPtr == channels)
                    {
                        chPtr = 0;
                        offset++;
                    }
                }
            }

            return false;
        }
    }
}

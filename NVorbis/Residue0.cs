using NVorbis.Contracts;
using System;
using System.IO;

namespace NVorbis
{
    // each channel gets its own pass, one dimension at a time
    class Residue0 : IResidue
    {
        static int icount(int v)
        {
            var ret = 0;
            while (v != 0)
            {
                ret += (v & 1);
                v >>= 1;
            }
            return ret;
        }

        int _begin;
        int _end;
        int _partitionSize;
        int _classifications;
        int _maxStages;

        ICodebook[][] _books;
        ICodebook _classBook;

        int[] _cascade;
        int[][] _decodeMap;

        // Per-packet scratch reused across packets (single-threaded decode), grown to the largest size a packet
        // has needed. Held here rather than rented from ArrayPool.Shared: on .NET Framework that pool is one set
        // of buckets for the whole process, so a rent on a warm decoder could still allocate when more threads
        // held a buffer than ever before (#89).
        int[][] _partWordCache = Array.Empty<int[]>();
        int[] _entryCache = Array.Empty<int>();

        virtual public void Init(IPacket packet, int channels, ICodebook[] codebooks)
        {
            // this is pretty well stolen directly from libvorbis...  BSD license
            _begin = (int)packet.ReadBits(24);
            _end = (int)packet.ReadBits(24);
            _partitionSize = (int)packet.ReadBits(24) + 1;
            _classifications = (int)packet.ReadBits(6) + 1;
            var classBookIndex = (int)packet.ReadBits(8);
            // Floor0's rule: a book index past the stream's codebook list is a bad setup header. Without
            // this the throw happens here on the setup path, and the same index reappears (bookNums below)
            // from the decode path.
            if (classBookIndex >= codebooks.Length)
            {
                throw new InvalidDataException("Residue0 referenced a codebook that does not exist!");
            }
            _classBook = codebooks[classBookIndex];

            _cascade = new int[_classifications];
            var acc = 0;
            for (int i = 0; i < _classifications; i++)
            {
                var low_bits = (int)packet.ReadBits(3);
                if (packet.ReadBit())
                {
                    _cascade[i] = (int)packet.ReadBits(5) << 3 | low_bits;
                }
                else
                {
                    _cascade[i] = low_bits;
                }
                acc += icount(_cascade[i]);
            }

            var bookNums = new int[acc];
            for (var i = 0; i < acc; i++)
            {
                bookNums[i] = (int)packet.ReadBits(8);
                if (bookNums[i] >= codebooks.Length)
                {
                    throw new InvalidDataException("Residue0 referenced a codebook that does not exist!");
                }
                if (codebooks[bookNums[i]].MapType == 0) throw new InvalidDataException();
            }

            var entries = _classBook.Entries;
            var dim = _classBook.Dimensions;
            var partvals = 1;
            while (dim > 0)
            {
                partvals *= _classifications;
                if (partvals > entries) throw new InvalidDataException();
                --dim;
            }

            // now the lookups
            _books = new ICodebook[_classifications][];

            acc = 0;
            var maxStage = 0;
            int stages;
            for (int j = 0; j < _classifications; j++)
            {
                stages = Utils.ilog(_cascade[j]);
                _books[j] = new ICodebook[stages];
                if (stages > 0)
                {
                    maxStage = Math.Max(maxStage, stages);
                    for (int k = 0; k < stages; k++)
                    {
                        if ((_cascade[j] & (1 << k)) > 0)
                        {
                            _books[j][k] = codebooks[bookNums[acc++]];
                        }
                    }
                }
            }
            _maxStages = maxStage;

            _decodeMap = new int[partvals][];
            for (int j = 0; j < partvals; j++)
            {
                var val = j;
                var mult = partvals / _classifications;
                _decodeMap[j] = new int[_classBook.Dimensions];
                for (int k = 0; k < _classBook.Dimensions; k++)
                {
                    var deco = val / mult;
                    val -= deco * mult;
                    mult /= _classifications;
                    _decodeMap[j][k] = deco;
                }
            }
        }

        virtual public void Decode(IPacket packet, bool[] doNotDecodeChannel, int blockSize, float[][] buffer)
        {
            if (Array.IndexOf(doNotDecodeChannel, false) != -1)
            {
                DecodeVectors(packet, buffer.Length, doNotDecodeChannel, blockSize, buffer);
            }
        }

        // vectorCount is the number of vectors coded in the packet: one per channel, or a single interleaved
        // one for residue type 2. Vectors flagged in doNotDecodeVector have no bits in the packet at all, so
        // they must be skipped, not read and discarded (spec 8.6.2). Null means every vector is present.
        protected void DecodeVectors(IPacket packet, int vectorCount, bool[] doNotDecodeVector, int blockSize, float[][] buffer)
        {
            // this is pretty well stolen directly from libvorbis...  BSD license
            var end = _end < blockSize / 2 ? _end : blockSize / 2;
            var n = end - _begin;

            if (n > 0)
            {
                var partitionCount = n / _partitionSize;
                // Truncating, on purpose: a _end that is not a multiple of _partitionSize * class book
                // dimensions drops the top partial partition (it stays zero), and WriteVectors' `steps`
                // truncates the same way when partitionSize < dimensions. libvorbis rejects such a setup in
                // residue0_setup (`end % (parts * partition_size) != 0`); the spec says round down, and
                // adding the throw rejected 87 of this repo's own fixture tests, so the truncation IS the
                // reference behavior here (AUDIT finding 18, refuted as originally written).

                var partitionWords = (partitionCount + _classBook.Dimensions - 1) / _classBook.Dimensions;

                // Reused instead of allocated per packet (hundreds of small allocs/packet on stereo 44kHz), and
                // flattened to [ch * partitionWords + entryIdx] so growing it is a single allocation. No clear
                // is needed: stage 0 writes every entry that is read.
                if (_partWordCache.Length < vectorCount * partitionWords)
                {
                    _partWordCache = new int[vectorCount * partitionWords][];
                }
                var partWordCache = _partWordCache;

                for (var stage = 0; stage < _maxStages; stage++)
                {
                    for (int partitionIdx = 0, entryIdx = 0; partitionIdx < partitionCount; entryIdx++)
                    {
                        if (stage == 0)
                        {
                            for (var ch = 0; ch < vectorCount; ch++)
                            {
                                if (doNotDecodeVector != null && doNotDecodeVector[ch]) continue;

                                var idx = _classBook.DecodeScalar(packet);
                                if (idx >= 0 && idx < _decodeMap.Length)
                                {
                                    partWordCache[ch * partitionWords + entryIdx] = _decodeMap[idx];
                                }
                                else
                                {
                                    partitionIdx = partitionCount;
                                    stage = _maxStages;
                                    break;
                                }
                            }
                        }
                        for (var dimensionIdx = 0; partitionIdx < partitionCount && dimensionIdx < _classBook.Dimensions; dimensionIdx++, partitionIdx++)
                        {
                            var offset = _begin + partitionIdx * _partitionSize;
                            for (var ch = 0; ch < vectorCount; ch++)
                            {
                                if (doNotDecodeVector != null && doNotDecodeVector[ch]) continue;

                                var idx = partWordCache[ch * partitionWords + entryIdx][dimensionIdx];
                                if ((_cascade[idx] & (1 << stage)) != 0)
                                {
                                    var book = _books[idx][stage];
                                    if (book != null)
                                    {
                                        if (WriteVectors(book, packet, buffer, ch, offset, _partitionSize))
                                        {
                                            // bad packet...  exit now and try to use what we already have
                                            partitionIdx = partitionCount;
                                            stage = _maxStages;
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        virtual protected bool WriteVectors(ICodebook codebook, IPacket packet, float[][] residue, int channel, int offset, int partitionSize)
        {
            var res = residue[channel];
            var steps = partitionSize / codebook.Dimensions;
            // Reused: WriteVectors runs per channel x partition x stage, so a fresh alloc here would be a
            // per-decoded-packet allocation storm.
            if (_entryCache.Length < steps)
            {
                _entryCache = new int[steps];
            }
            var entryCache = _entryCache;

            for (var i = 0; i < steps; i++)
            {
                if ((entryCache[i] = codebook.DecodeScalar(packet)) == -1)
                {
                    return true;
                }
            }
            for (var dim = 0; dim < codebook.Dimensions; dim++)
            {
                for (var step = 0; step < steps; step++, offset++)
                {
                    res[offset] += codebook[entryCache[step], dim];
                }
            }
            return false;
        }
    }
}

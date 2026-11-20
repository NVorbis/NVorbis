using NVorbis.Contracts;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;

namespace NVorbis
{
    class Codebook : ICodebook
    {
        // Allocation-free stand-in for an identity value list (0..N-1): the indexer computes
        // _start + index instead of materializing an int[]. Shared thread-static instance, so it
        // is only valid under the single-threaded-per-decode contract; never retain one across calls.
        //
        // FastRange is "borrowed" from GitHub: TechnologicalPizza/MonoGame.NVorbis
        class FastRange : IReadOnlyList<int>
        {
            [ThreadStatic]
            static FastRange _cachedRange;

            internal static FastRange Get(int start, int count)
            {
                var fr = _cachedRange ?? (_cachedRange = new FastRange());
                fr._start = start;
                fr._count = count;
                return fr;
            }

            int _start;
            int _count;

            private FastRange() { }

            public int this[int index]
            {
                get
                {
                    if (index >= _count) throw new ArgumentOutOfRangeException();
                    return _start + index;
                }
            }

            public int Count => _count;

            public IEnumerator<int> GetEnumerator()
            {
                throw new NotSupportedException();
            }

            IEnumerator IEnumerable.GetEnumerator()
            {
                return GetEnumerator();
            }
        }

        int[] _lengths;
        float[] _lookupTable;
        IReadOnlyList<HuffmanListNode> _overflowList;
        IReadOnlyList<HuffmanListNode> _prefixList;
        int _prefixBitLength;
        int _maxBits;

        public void Init(IPacket packet, IHuffman huffman)
        {
            // first, check the sync pattern
            var chkVal = packet.ReadBits(24);
            if (chkVal != 0x564342UL) throw new InvalidDataException("Book header had invalid signature!");

            // get the counts
            Dimensions = (int)packet.ReadBits(16);
            // Dimensions >= 1 is load-bearing outside this file: Residue1.WriteVectors' inner loop
            // (j < Dimensions) would never advance i on a 0-dimension book, spinning forever.
            if (Dimensions < 1) throw new InvalidDataException("Codebook had invalid dimension count!");
            Entries = (int)packet.ReadBits(24);

            // Bounds every allocation below before it happens. libvorbis's rule (codebook.c:
            // ilog(dim) + ilog(entries) > 24): it caps _lengths at Entries ints and the lookup table at
            // Entries * Dimensions floats, a product InitLookupTable computes as a plain int - unbounded,
            // a 10-byte header wraps it negative (OverflowException) or asks for gigabytes (OOM). The
            // shipped fixtures max out at dim*entries = 256, so this rejects nothing real.
            if (Dimensions > 32 || Utils.ilog(Dimensions) + Utils.ilog(Entries) > 24)
            {
                throw new InvalidDataException("Codebook had an implausible entry count!");
            }

            // init the storage
            _lengths = new int[Entries];

            InitTree(packet, huffman);
            InitLookupTable(packet);
        }

        private void InitTree(IPacket packet, IHuffman huffman)
        {
            bool sparse;
            int total = 0;

            int maxLen;
            if (packet.ReadBit())
            {
                // ordered
                var len = (int)packet.ReadBits(5) + 1;
                for (var i = 0; i < Entries;)
                {
                    // libvorbis's checks, in its order and with its meaning (codebook.c, ordered case):
                    // `length > 32` is tested BEFORE the run is written, so a book whose last run is 32 bits
                    // long - the longest legal codeword, the field is 5 bits + 1 - is accepted. The cap is
                    // also what bounds this loop: a count of 0 is legal ("no codeword has this length", and
                    // what libvorbis's encoder emits for a length it skips: it checks only
                    // `num > entries - i`), so such a run advances only len. A truncated header reads as an
                    // endless series of zero-count runs - DataPacket.ReadBits has no EOF signal, past the end
                    // it returns 0 - so without the cap this loop spins forever, a hang no catch can reach.
                    if (len > 32)
                    {
                        throw new InvalidDataException("Codebook codeword too long!");
                    }

                    // ... and the EOF itself, which libvorbis's reader reports as num == -1 and ours cannot.
                    if (packet.BitsRemaining < 1)
                    {
                        throw new InvalidDataException("Codebook lengths truncated!");
                    }

                    var cnt = (int)packet.ReadBits(Utils.ilog(Entries - i));
                    if (cnt > Entries - i)
                    {
                        throw new InvalidDataException("Codebook length count out of range!");
                    }

                    while (--cnt >= 0)
                    {
                        _lengths[i++] = len;
                    }

                    ++len;
                }
                total = 0;
                sparse = false;
                maxLen = len;
            }
            else
            {
                // unordered
                maxLen = -1;
                sparse = packet.ReadBit();
                for (var i = 0; i < Entries; i++)
                {
                    if (!sparse || packet.ReadBit())
                    {
                        _lengths[i] = (int)packet.ReadBits(5) + 1;
                        ++total;
                    }
                    else
                    {
                        // mark the entry as unused
                        _lengths[i] = -1;
                    }
                    if (_lengths[i] > maxLen)
                    {
                        maxLen = _lengths[i];
                    }
                }
            }

            // figure out the maximum bit size; if all are unused, don't do anything else
            if ((_maxBits = maxLen) > -1)
            {
                int[] codewordLengths = null;
                if (sparse && total >= Entries >> 2)
                {
                    codewordLengths = new int[Entries];
                    Array.Copy(_lengths, codewordLengths, Entries);

                    sparse = false;
                }

                int sortedCount = sparse ? total : 0;
                // compute size of sorted tables

                int[] values = null;
                int[] codewords;
                if (!sparse)
                {
                    codewords = new int[Entries];
                }
                else
                {
                    codewordLengths = new int[sortedCount];
                    codewords = new int[sortedCount];
                    values = new int[sortedCount];
                }

                if (!ComputeCodewords(sparse, codewords, codewordLengths, _lengths, Entries, values)) throw new InvalidDataException();

                var valueList = (IReadOnlyList<int>)values ?? FastRange.Get(0, codewords.Length);

                huffman.GenerateTable(valueList, codewordLengths ?? _lengths, codewords);
                _prefixList = huffman.PrefixTree;
                _prefixBitLength = huffman.TableBits;
                _overflowList = huffman.OverflowList;
            }
        }

        // Spec-mandated canonical Huffman assignment (Vorbis I spec 3.2.1), ported from libvorbis via
        // the available[] next-free-codeword-per-length table. Not a from-scratch tree build: a subtly
        // different codeword ordering would silently desync the bitstream. Cross-check the reference, not
        // first principles, before changing.
        bool ComputeCodewords(bool sparse, int[] codewords, int[] codewordLengths, int[] len, int n, int[] values)
        {
            int i, k, m = 0;
            // 33, not 32: indexed by code length, and length 32 is legal (the length field is 5 bits + 1,
            // and libvorbis's equivalent table is marker[33]). available[0] is the "no codeword slot left"
            // sentinel, so index 32 must exist too.
            uint[] available = new uint[33];

            for (k = 0; k < n; ++k) if (len[k] > 0) break;
            if (k == n) return true;

            AddEntry(sparse, codewords, codewordLengths, 0, k, m++, len[k], values);

            for (i = 1; i <= len[k]; ++i) available[i] = 1U << (32 - i);

            for (i = k + 1; i < n; ++i)
            {
                uint res;
                int z = len[i], y;
                if (z <= 0) continue;

                while (z > 0 && available[z] == 0) --z;
                if (z == 0) return false;
                res = available[z];
                available[z] = 0;
                AddEntry(sparse, codewords, codewordLengths, Utils.BitReverse(res), i, m++, len[i], values);

                if (z != len[i])
                {
                    for (y = len[i]; y > z; --y)
                    {
                        available[y] = res + (1U << (32 - y));
                    }
                }
            }

            return true;
        }

        void AddEntry(bool sparse, int[] codewords, int[] codewordLengths, uint huffCode, int symbol, int count, int len, int[] values)
        {
            if (sparse)
            {
                codewords[count] = (int)huffCode;
                codewordLengths[count] = len;
                values[count] = symbol;
            }
            else
            {
                codewords[symbol] = (int)huffCode;
            }
        }

        private void InitLookupTable(IPacket packet)
        {
            MapType = (int)packet.ReadBits(4);
            if (MapType == 0) return;

            var minValue = Utils.ConvertFromVorbisFloat32((uint)packet.ReadBits(32));
            var deltaValue = Utils.ConvertFromVorbisFloat32((uint)packet.ReadBits(32));
            // The 11-bit biased exponent of the Vorbis float encoding reaches 2^1259 and its mantissa can be
            // zero, so a header can name +/-Infinity and NaN here. Reject at setup: every value of the table
            // is minValue + n * deltaValue, so a non-finite bound makes the whole book non-finite and the
            // NaN lands in the audio (AUDIT finding 11; ClipValue clamps it on the way out, this refuses
            // the book that cannot produce sound). 2^127, the largest finite value the field encodes, is
            // accepted. IsNaN || IsInfinity, not float.IsFinite: the library still builds for netstandard2.0.
            if (float.IsNaN(minValue) || float.IsInfinity(minValue) || float.IsNaN(deltaValue) || float.IsInfinity(deltaValue))
            {
                throw new InvalidDataException("Codebook lookup table bounds are not finite!");
            }
            var valueBits = (int)packet.ReadBits(4) + 1;
            var sequence_p = packet.ReadBit();

            var lookupValueCount = Entries * Dimensions;
            var lookupTable = new float[lookupValueCount];
            if (MapType == 1)
            {
                lookupValueCount = lookup1_values();
            }

            var multiplicands = new uint[lookupValueCount];
            for (var i = 0; i < lookupValueCount; i++)
            {
                multiplicands[i] = (uint)packet.ReadBits(valueBits);
            }

            // now that we have the initial data read in, calculate the entry tree
            if (MapType == 1)
            {
                for (var idx = 0; idx < Entries; idx++)
                {
                    var last = 0.0;
                    // long, not int: idxDiv *= lookupValueCount silently wraps as int once Dimensions > ~9,
                    // producing a wrong moff and quietly corrupting this entry's lookup table (no throw).
                    var idxDiv = 1L;
                    for (var i = 0; i < Dimensions; i++)
                    {
                        var moff = (int)((idx / idxDiv) % lookupValueCount);
                        var value = (float)multiplicands[moff] * deltaValue + minValue + last;
                        lookupTable[idx * Dimensions + i] = (float)value;

                        if (sequence_p) last = value;

                        idxDiv *= lookupValueCount;
                    }
                }
            }
            else
            {
                for (var idx = 0; idx < Entries; idx++)
                {
                    var last = 0.0;
                    var moff = idx * Dimensions;
                    for (var i = 0; i < Dimensions; i++)
                    {
                        var value = multiplicands[moff] * deltaValue + minValue + last;
                        lookupTable[idx * Dimensions + i] = (float)value;

                        if (sequence_p) last = value;

                        ++moff;
                    }
                }
            }

            _lookupTable = lookupTable;
        }

        int lookup1_values()
        {
            var r = (int)MathF.Floor(MathF.Exp(MathF.Log(Entries) / Dimensions));

            if (MathF.Floor(MathF.Pow(r + 1, Dimensions)) <= Entries) ++r;

            return r;
        }

        // Two-tier decode, not a bit-by-bit tree walk: codes up to TableBits get an O(1) direct-indexed
        // prefix table lookup; only the rare longer codes pay the linear OverflowList scan. Don't collapse
        // to a plain tree walk or one flat table sized to the longest code - both regress the hot path.
        public int DecodeScalar(IPacket packet)
        {
            var data = (int)packet.TryPeekBits(_prefixBitLength, out var bitsRead);
            if (bitsRead == 0) return -1;

            // try to get the value from the prefix list...
            var node = _prefixList[data];
            if (node != null)
            {
                packet.SkipBits(node.Length);
                return node.Value;
            }

            // nope, not possible... run through the overflow nodes
            data = (int)packet.TryPeekBits(_maxBits, out _);

            // No overflow list means every code the prefix table can peek is short enough to be in it, so
            // a peek that found nothing is a code this book does not define: a bad packet, reported the
            // same way as the exhausted-book case below. (A *complete* code fills every table slot, so
            // only an incomplete - corrupt - codebook reaches here with a null list.)
            if (_overflowList == null) return -1;

            for (var i = 0; i < _overflowList.Count; i++)
            {
                node = _overflowList[i];
                if (node.Bits == (data & node.Mask))
                {
                    packet.SkipBits(node.Length);
                    return node.Value;
                }
            }
            return -1;
        }

        public float this[int entry, int dim] => _lookupTable[entry * Dimensions + dim];

        public int Dimensions { get; private set; }

        public int Entries { get; private set; }

        public int MapType { get; private set; }
    }
}

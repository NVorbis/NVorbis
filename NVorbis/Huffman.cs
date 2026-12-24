using NVorbis.Contracts;
using System;
using System.Collections.Generic;

namespace NVorbis
{
    class Huffman : IHuffman, IComparer<HuffmanListNode>
    {
        // Codes up to MAX_TABLE_BITS go in the direct-indexed prefix table; longer ones spill to the
        // linear overflow list. UNUSED_LENGTH is a sentinel that sorts unused (0-length) entries to the end.
        const int MAX_TABLE_BITS = 10;
        const int UNUSED_LENGTH = 99999;

        public int TableBits { get; private set; }
        public IReadOnlyList<HuffmanListNode> PrefixTree { get; private set; }
        public IReadOnlyList<HuffmanListNode> OverflowList { get; private set; }

        public void GenerateTable(IReadOnlyList<int> values, int[] lengthList, int[] codeList)
        {
            var list = new HuffmanListNode[lengthList.Length];

            var maxLen = 0;
            for (int i = 0; i < list.Length; i++)
            {
                list[i] = new HuffmanListNode
                {
                    Value = values[i],
                    Length = lengthList[i] <= 0 ? UNUSED_LENGTH : lengthList[i],
                    Bits = codeList[i],
                    // 1 << 32 is 1 in C# (the shift count is taken mod 32), so the longest legal codeword
                    // (32 bits, which lands here because MAX_TABLE_BITS is 10) would get mask 0 and match
                    // every peek from the overflow list instead of matching its own 32 bits.
                    Mask = lengthList[i] >= 32 ? -1 : (1 << lengthList[i]) - 1,
                };
                if (lengthList[i] > 0 && maxLen < lengthList[i])
                {
                    maxLen = lengthList[i];
                }
            }

            Array.Sort(list, 0, list.Length, this);

            var tableBits = maxLen > MAX_TABLE_BITS ? MAX_TABLE_BITS : maxLen;

            var prefixList = new List<HuffmanListNode>(1 << tableBits);
            List<HuffmanListNode> overflowList = null;
            for (int i = 0; i < list.Length && list[i].Length < UNUSED_LENGTH; i++)
            {
                var itemBits = list[i].Length;
                if (itemBits > tableBits)
                {
                    overflowList = new List<HuffmanListNode>(list.Length - i);
                    for (; i < list.Length && list[i].Length < UNUSED_LENGTH; i++)
                    {
                        overflowList.Add(list[i]);
                    }
                }
                else
                {
                    // Replicate this short code into every table slot whose low itemBits match its pattern,
                    // so a direct index by the peeked tableBits resolves it in one lookup.
                    var maxVal = 1 << (tableBits - itemBits);
                    var item = list[i];
                    for (int j = 0; j < maxVal; j++)
                    {
                        var idx = (j << itemBits) | item.Bits;
                        while (prefixList.Count <= idx)
                        {
                            prefixList.Add(null);
                        }
                        prefixList[idx] = item;
                    }
                }
            }

            while (prefixList.Count < 1 << tableBits)
            {
                prefixList.Add(null);
            }

            TableBits = tableBits;
            PrefixTree = prefixList;
            OverflowList = overflowList;
        }

        int IComparer<HuffmanListNode>.Compare(HuffmanListNode x, HuffmanListNode y)
        {
            var len = x.Length - y.Length;
            if (len == 0)
            {
                return x.Bits - y.Bits;
            }
            return len;
        }
    }
}

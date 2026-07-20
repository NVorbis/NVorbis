using NVorbis.Contracts;
using NVorbis.Contracts.Ogg;
using System;

namespace NVorbis.Ogg
{
    internal class Packet : DataPacket
    {
        // _firstPart stores the 24:8 packed (pageIndex:packetIndex) of the first page.
        // _extraParts stores packed pageIndex values for any continuation pages (null for
        // the common single-page case, avoiding the List<int> + backing-array allocation).
        // The 24-bit page field is a deliberate tradeoff: good to ~1016 GiB of Ogg (~300 days at
        // 160kbps). Files beyond that ceiling would need this scheme revisited; not future-proofed past it.
        private readonly int _firstPart;
        private readonly int[] _extraParts;
        private readonly int _partCount;
        private readonly int _totalBits;
        private readonly IPacketReader _packetReader;
        Memory<byte> _data;
        int _dataIndex;
        int _dataOfs;

        internal Packet(int firstPart, IPacketReader packetReader, Memory<byte> initialData)
        {
            _firstPart = firstPart;
            _partCount = 1;
            _totalBits = initialData.Length * 8;
            _packetReader = packetReader;
            _data = initialData;
        }

        // continuationDataBytes: total byte length of the packet's portions on the continuation pages
        // (extraParts). Passed in because those page bodies aren't materialized at construction, so
        // TotalBits can't be summed from _data alone — the earlier (_dataCount + _data.Length) form
        // underreported until every part had been read.
        internal Packet(int firstPart, int[] extraParts, int continuationDataBytes, IPacketReader packetReader, Memory<byte> initialData)
        {
            _firstPart = firstPart;
            _extraParts = extraParts;
            _partCount = 1 + extraParts.Length;
            _totalBits = (initialData.Length + continuationDataBytes) * 8;
            _packetReader = packetReader;
            _data = initialData;
        }

        private int GetPart(int index) => index == 0 ? _firstPart : _extraParts[index - 1];

        protected override int TotalBits => _totalBits;

        protected override int ReadNextByte()
        {
            if (_dataIndex == _partCount) return -1;

            var b = _data.Span[_dataOfs];

            if (++_dataOfs == _data.Length)
            {
                _dataOfs = 0;
                if (++_dataIndex < _partCount)
                {
                    _data = _packetReader.GetPacketData(GetPart(_dataIndex));
                }
                else
                {
                    _data = Memory<byte>.Empty;
                }
            }

            return b;
        }

        // Bulk equivalent of ReadNextByte for the bit-reader refill: copies whole runs with a single
        // _data.Span materialization per part instead of rebuilding the span for every byte, crossing
        // part (page) boundaries as needed. Field bookkeeping stays byte-identical to ReadNextByte, so
        // a later ReadNextByte on the cold skip path sees a consistent position.
        protected override int FetchBytes(Span<byte> destination)
        {
            int written = 0;
            while (written < destination.Length && _dataIndex < _partCount)
            {
                var span = _data.Span;
                int available = span.Length - _dataOfs;
                if (available > 0)
                {
                    int n = Math.Min(available, destination.Length - written);
                    span.Slice(_dataOfs, n).CopyTo(destination.Slice(written));
                    _dataOfs += n;
                    written += n;
                }

                if (_dataOfs == _data.Length)
                {
                    _dataOfs = 0;
                    if (++_dataIndex < _partCount)
                    {
                        _data = _packetReader.GetPacketData(GetPart(_dataIndex));
                    }
                    else
                    {
                        _data = Memory<byte>.Empty;
                    }
                }
            }
            return written;
        }

        public override void Reset()
        {
            _dataIndex = 0;
            _dataOfs = 0;
            if (_partCount > 0)
            {
                _data = _packetReader.GetPacketData(_firstPart);
            }

            base.Reset();
        }

        public override void Done()
        {
            _packetReader?.InvalidatePacketCache(this);

            base.Done();
        }
    }
}

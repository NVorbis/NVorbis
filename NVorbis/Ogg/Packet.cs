using NVorbis.Contracts;
using NVorbis.Contracts.Ogg;
using System;
using System.Collections.Generic;

namespace NVorbis.Ogg
{
    internal class Packet : DataPacket
    {
        // Instances are owned and reused by PacketProvider (see PacketProvider.CreatePacket): a packet handed out
        // by the provider is valid until the provider creates its next packet.

        // The packet's parts, in packed 24:8 (pageIndex:packetIndex) form, first part first. The 24-bit page
        // field is a deliberate tradeoff: good to ~1016 GiB of Ogg (~300 days at 160kbps). Files beyond that
        // ceiling would need this scheme revisited; not future-proofed past it.
        // A List, not an int[], because the instance is reused: Clear() keeps the capacity, so a stream whose
        // packets span pages stops allocating once the widest packet has been seen.
        private readonly List<int> _dataParts = new List<int>(8);
        private readonly IPacketReader _packetReader;
        private int _totalBits;
        Memory<byte> _data;
        bool _dataLoaded;
        int _dataIndex;
        int _dataOfs;

        internal Packet(IPacketReader packetReader)
        {
            _packetReader = packetReader;
        }

        /// <summary>
        /// Prepares the reused instance for a new packet: clears the read state, the part list and the granule
        /// /end-of-stream/overhead state the provider sets afterwards. The caller adds the first part to
        /// <see cref="DataParts"/> (and any continuation pages after it), then reports the byte count with
        /// <see cref="SetDataByteCount"/>.
        /// </summary>
        internal void Init(bool isResync)
        {
            ClearPacketState();
            _dataParts.Clear();
            _totalBits = 0;
            _data = Memory<byte>.Empty;
            _dataLoaded = false;
            _dataIndex = 0;
            _dataOfs = 0;
            IsResync = isResync;
        }

        /// <summary>
        /// Sets the packet's total byte count, counted from the segment tables of the pages it spans.
        /// </summary>
        internal void SetDataByteCount(int dataBytes) => _totalBits = dataBytes * 8;

        internal List<int> DataParts => _dataParts;

        // A part's bytes are fetched when the packet is about to be read from it, not when the packet is created:
        // the page reader reuses one page buffer, so bytes captured at creation time are stale as soon as another
        // page is read -- and creating a packet reads pages (a continued packet walks its continuation pages).
        private void EnsureData()
        {
            if (!_dataLoaded)
            {
                _dataLoaded = true;
                if (_dataIndex < _dataParts.Count)
                {
                    _data = _packetReader.GetPacketData(_dataParts[_dataIndex]);
                }
            }
        }

        protected override int TotalBits => _totalBits;

        // A part can be empty: a packet that ends exactly on a page boundary (255 * n bytes) has a zero-length
        // tail on the continuation page (see PageReader.ParsePageHeader, finding 21). So walking to the next
        // part cannot assume the slice it lands on has bytes; the loop skips the ones that have none.
        protected override int ReadNextByte()
        {
            while (_dataIndex < _dataParts.Count)
            {
                EnsureData();

                if (_dataOfs < _data.Length)
                {
                    var b = _data.Span[_dataOfs];
                    if (++_dataOfs == _data.Length)
                    {
                        _dataOfs = 0;
                        ++_dataIndex;
                        _dataLoaded = false;
                    }
                    return b;
                }

                ++_dataIndex;
                _dataLoaded = false;
            }

            return -1;
        }

        // Bulk equivalent of ReadNextByte for the bit-reader refill: copies whole runs with a single
        // _data.Span materialization per part instead of rebuilding the span for every byte, crossing
        // part (page) boundaries as needed. Field bookkeeping stays byte-identical to ReadNextByte, so
        // a later ReadNextByte on the cold skip path sees a consistent position.
        protected override int FetchBytes(Span<byte> destination)
        {
            int written = 0;
            while (written < destination.Length && _dataIndex < _dataParts.Count)
            {
                EnsureData();

                int available = _data.Length - _dataOfs;
                if (available > 0)
                {
                    int n = Math.Min(available, destination.Length - written);
                    _data.Span.Slice(_dataOfs, n).CopyTo(destination.Slice(written));
                    _dataOfs += n;
                    written += n;
                }

                if (_dataOfs == _data.Length)
                {
                    _dataOfs = 0;
                    ++_dataIndex;
                    _dataLoaded = false;
                }
            }
            return written;
        }

        public override void Reset()
        {
            _dataIndex = 0;
            _dataOfs = 0;
            // Re-fetched on the next read: the shared page buffer may have moved on to another page since.
            _dataLoaded = false;

            base.Reset();
        }

        public override void Done()
        {
            _packetReader?.InvalidatePacketCache(this);

            base.Done();
        }
    }
}

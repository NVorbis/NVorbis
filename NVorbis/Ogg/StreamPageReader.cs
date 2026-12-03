using NVorbis.Contracts.Ogg;
using System;
using System.Collections.Generic;

namespace NVorbis.Ogg
{
    class StreamPageReader : IStreamPageReader
    {
        private readonly IPageData _reader;
        private readonly List<long> _pageOffsets = new List<long>();

        private int _lastSeqNbr;
        private bool _resyncBeforeEmptyPage;
        private int? _firstDataPageIndex;
        private long _maxGranulePos;

        private int _lastPageIndex = -1;
        private long _lastPageGranulePos;
        private bool _lastPageIsResync;
        private bool _lastPageIsContinuation;
        private bool _lastPageIsContinued;
        private int _lastPagePacketCount;
        private int _lastPageOverhead;
        private int _lastPageFirstPacketLength;

        public Contracts.IPacketProvider PacketProvider { get; private set; }

        public StreamPageReader(IPageData pageReader, int streamSerial)
        {
            _reader = pageReader;

            /*
             * Reference-ownership graph  ( | = strong ref,  : = weak ref ):
             *
             *       user            ContainerReader
             *         |                   :
             *  strong |                   : weak
             *         v                   v
             *       +-----------------------+
             *       |    PacketProvider     |
             *       +-----------------------+
             *            ^        |
             *     strong |        | strong
             *            |        v             (mutual)
             *       +-----------------------+              +------------+
             *       | StreamPageReader(this)| <--strong--> | PageReader |
             *       +-----------------------+              +------------+
             *
             * The container reaches the provider ONLY through that weak ref, on purpose: once the
             * user drops the provider, this stream's whole subgraph becomes GC-eligible, so no
             * explicit "close stream" API is needed. The provider stays alive exactly while the
             * user holds it AND the page reader still holds us.
             */
            PacketProvider = new PacketProvider(this, streamSerial);
        }

        // The throws below are defensive invariant checks against malformed-but-CRC-valid streams: CRC only
        // proves bytes weren't corrupted in transit, not that the encoder produced a spec-valid stream.
        public void AddPage()
        {
            // verify we haven't read all pages
            if (!HasAllPages)
            {
                // verify the new page's flags

                // if the page's granule position is 0 or less it doesn't have any sample
                if (_reader.GranulePosition != -1)
                {
                    if (_firstDataPageIndex == null && _reader.GranulePosition > 0)
                    {
                        _firstDataPageIndex = _pageOffsets.Count;
                    }
                    else if (_maxGranulePos > _reader.GranulePosition)
                    {
                        // uuuuh, what?!
                        throw new System.IO.InvalidDataException("Granule Position regressed?!");
                    }
                    _maxGranulePos = _reader.GranulePosition;
                }
                // granule position == -1, so this page doesn't complete any packets
                // we don't really care if it's a continuation itself, only that it is continued and has a single packet
                else if (_firstDataPageIndex.HasValue && (!_reader.IsContinued || _reader.PacketCount != 1))
                {
                    throw new System.IO.InvalidDataException("Granule Position was -1 but page does not have exactly 1 continued packet.");
                }

                if ((_reader.PageFlags & PageFlags.EndOfStream) != 0)
                {
                    HasAllPages = true;
                }

                if (_reader.IsResync.Value || _resyncBeforeEmptyPage || (_lastSeqNbr != 0 && _lastSeqNbr + 1 != _reader.SequenceNumber))
                {
                    // as a practical matter, if the sequence numbers are "wrong", our logical stream is now out of sync
                    // so whether the page header sync was lost or we just got an out of order page / sequence jump, we're counting it as a resync
                    _pageOffsets.Add(-_reader.PageOffset);
                }
                else
                {
                    _pageOffsets.Add(_reader.PageOffset);
                }

                _lastSeqNbr = _reader.SequenceNumber;
                _resyncBeforeEmptyPage = false;
            }
        }

        // A page of this stream with no packets: not indexed, but it keeps the sequence count, carries a resync
        // to the next page, and may be the end-of-stream page.
        public void AddEmptyPage()
        {
            if (HasAllPages) return;
            _resyncBeforeEmptyPage |= _reader.IsResync.Value || (_lastSeqNbr != 0 && _lastSeqNbr + 1 != _reader.SequenceNumber);
            _lastSeqNbr = _reader.SequenceNumber;
            if ((_reader.PageFlags & PageFlags.EndOfStream) != 0)
            {
                HasAllPages = true;
            }
        }

        public Memory<byte> GetPagePacket(int pageIndex, int packetIndex)
        {
            // No packet cache here: the page reader reuses one page buffer, so a cached slice would go stale
            // as soon as any other page is read. The page reader itself short-circuits re-reading the page it
            // is still positioned on, so asking for two packets of the same page reads that page's body once.
            var pageOffset = _pageOffsets[pageIndex];
            if (pageOffset < 0)
            {
                pageOffset = -pageOffset;
            }

            _reader.Lock();
            try
            {
                _reader.ReadPageAt(pageOffset);
                return _reader.GetPacket(packetIndex);
            }
            finally
            {
                _reader.Release();
            }
        }

        public int FindPage(long granulePos)
        {
            // if we're being asked for the first granule, just grab the very first data page
            int pageIndex = -1;
            if (granulePos == 0)
            {
                pageIndex = FindFirstDataPage();
            }
            else
            {
                // start by looking at the last read page's position...
                var lastPageIndex = _pageOffsets.Count - 1;
                if (GetPageRaw(lastPageIndex, out var pageGP))
                {
                    // most likely, we can look at previous pages for the appropriate one...
                    if (granulePos < pageGP)
                    {
                        pageIndex = FindPageBisection(granulePos, FindFirstDataPage(), lastPageIndex, pageGP);
                    }
                    // otherwise read forward. granulePos == pageGP included: a page's granule is the END of its
                    // last packet, so that sample is on the next page, or nowhere (-1) if there is none.
                    else
                    {
                        pageIndex = FindPageForward(lastPageIndex, pageGP, granulePos);
                    }
                }
            }
            if (pageIndex == -1)
            {
                throw new ArgumentOutOfRangeException(nameof(granulePos));
            }
            return pageIndex;
        }

        private int FindFirstDataPage()
        {
            while (!_firstDataPageIndex.HasValue)
            {
                _reader.Lock();
                try
                {
                    if (!_reader.ReadNextPage())
                    {
                        HasAllPages = true;
                        return -1;
                    }
                }
                finally
                {
                    _reader.Release();
                }
            }
            return _firstDataPageIndex.Value;
        }

        private int FindPageForward(int pageIndex, long pageGranulePos, long granulePos)
        {
            while (pageGranulePos <= granulePos)
            {
                if (++pageIndex == _pageOffsets.Count)
                {
                    if (!GetNextPageGranulePos(out pageGranulePos))
                    {
                        // Ran out of pages: the loop condition says the last page we saw ends at or before
                        // `granulePos` and this is the page after it, so `granulePos` is at or past the last
                        // granule the stream has -- one past its final sample (a page's granule position is
                        // the END granule of its last completed packet, so the sample AT that granule lives on
                        // the next page, which does not exist).  Report "not found" and let the caller treat it
                        // as seeking past the end: the one-past-the-last index this used to hand back names a
                        // page no one can read, and the packet walk said so with InvalidDataException.  (The
                        // `MaxGranulePosition < granulePos` guard this replaces only covered the strictly-past
                        // case, and the caller already handled that one.)
                        pageIndex = -1;
                        break;
                    }
                }
                else
                {
                    if (!GetPageRaw(pageIndex, out pageGranulePos))
                    {
                        pageIndex = -1;
                        break;
                    }
                }
            }
            return pageIndex;
        }

        private bool GetNextPageGranulePos(out long granulePos)
        {
            var pageCount = _pageOffsets.Count;
            while (pageCount == _pageOffsets.Count && !HasAllPages)
            {
                _reader.Lock();
                try
                {
                    if (!_reader.ReadNextPage())
                    {
                        HasAllPages = true;
                        continue;
                    }

                    if (pageCount < _pageOffsets.Count)
                    {
                        granulePos = _reader.GranulePosition;
                        return true;
                    }
                }
                finally
                {
                    _reader.Release();
                }
            }
            granulePos = 0;
            return false;
        }

        private int FindPageBisection(long granulePos, int low, int high, long highGranulePos)
        {
            // we can treat low as always being before the first sample; later work will correct that if needed
            var lowGranulePos = 0L;
            int dist;
            while ((dist = high - low) > 0)
            {
                // try to find the right page by assumming they are all about the same size
                // double, not float: dividing two long granule positions. float's 24-bit mantissa loses
                // precision past ~16M, landing on the wrong page (and corrupting the seek) on large files.
                var index = low + (int)(dist * ((granulePos - lowGranulePos) / (double)(highGranulePos - lowGranulePos)));

                // go get the actual position of the selected page
                if (!GetPageRaw(index, out var idxGranulePos))
                {
                    return -1;
                }

                // figure out where to go from here
                if (idxGranulePos > granulePos)
                {
                    // we read a page after our target (could be the right one, but we don't know yet)
                    high = index;
                    highGranulePos = idxGranulePos;
                }
                else if (idxGranulePos < granulePos)
                {
                    // we read a page before our target
                    low = index + 1;
                    lowGranulePos = idxGranulePos + 1;
                }
                else
                {
                    // direct hit
                    return index + 1;
                }
            }
            return low;
        }

        private bool GetPageRaw(int pageIndex, out long pageGranulePos)
        {
            var offset = _pageOffsets[pageIndex];
            if (offset < 0)
            {
                offset = -offset;
            }

            _reader.Lock();
            try
            {
                if (_reader.ReadPageAt(offset))
                {
                    pageGranulePos = _reader.GranulePosition;
                    return true;
                }
                pageGranulePos = 0;
                return false;
            }
            finally
            {
                _reader.Release();
            }
        }

        public bool GetPage(int pageIndex, out long granulePos, out bool isResync, out bool isContinuation, out bool isContinued, out int packetCount, out int pageOverhead)
        {
            if (_lastPageIndex == pageIndex)
            {
                granulePos = _lastPageGranulePos;
                isResync = _lastPageIsResync;
                isContinuation = _lastPageIsContinuation;
                isContinued = _lastPageIsContinued;
                packetCount = _lastPagePacketCount;
                pageOverhead = _lastPageOverhead;
                return true;
            }

            _reader.Lock();
            try
            {
                while (pageIndex >= _pageOffsets.Count && !HasAllPages)
                {
                    if (_reader.ReadNextPage())
                    {
                        // if we found our page, return it from here so we don't have to do further processing
                        if (pageIndex < _pageOffsets.Count)
                        {
                            isResync = _reader.IsResync.Value;
                            ReadPageData(pageIndex, out granulePos, out isContinuation, out isContinued, out packetCount, out pageOverhead);
                            return true;
                        }
                    }
                    else
                    {
                        break;
                    }
                }
            }
            finally
            {
                _reader.Release();
            }

            if (pageIndex < _pageOffsets.Count)
            {
                var offset = _pageOffsets[pageIndex];
                if (offset < 0)
                {
                    isResync = true;
                    offset = -offset;
                }
                else
                {
                    isResync = false;
                }

                _reader.Lock();
                try
                {
                    if (_reader.ReadPageAt(offset))
                    {
                        _lastPageIsResync = isResync;
                        ReadPageData(pageIndex, out granulePos, out isContinuation, out isContinued, out packetCount, out pageOverhead);
                        return true;
                    }
                }
                finally
                {
                    _reader.Release();
                }
            }

            granulePos = 0;
            isResync = false;
            isContinuation = false;
            isContinued = false;
            packetCount = 0;
            pageOverhead = 0;
            return false;
        }

        private void ReadPageData(int pageIndex, out long granulePos, out bool isContinuation, out bool isContinued, out int packetCount, out int pageOverhead)
        {
            _lastPageGranulePos = granulePos = _reader.GranulePosition;
            _lastPageIsContinuation = isContinuation = (_reader.PageFlags & PageFlags.ContinuesPacket) != 0;
            _lastPageIsContinued = isContinued = _reader.IsContinued;
            _lastPagePacketCount = packetCount = _reader.PacketCount;
            _lastPageOverhead = pageOverhead = _reader.PageOverhead;
            _lastPageFirstPacketLength = _reader.FirstPacketLength;
            _lastPageIndex = pageIndex;
            // Don't materialize packets here.  ReadPageAt deliberately reads only the page header
            // (see PageReader.ReadPageAt) so seek walks stay cheap; calling GetPacket() now would
            // force a full page-body read on every page GetPage touches, including the metadata-only
            // pages NormalizePacketIndex walks during a seek, which never consume packets.
            // GetPagePacket materializes lazily on demand (and ReadPageAt short-circuits when the
            // reader is still positioned on the page, so no body is read twice in the decode path).
        }

        public void SetEndOfStream()
        {
            HasAllPages = true;
        }

        public int LastPageFirstPacketLength => _lastPageFirstPacketLength;

        public int PageCount => _pageOffsets.Count;

        public bool HasAllPages { get; private set; }

        public long? MaxGranulePosition => HasAllPages ? (long?)_maxGranulePos : null;

        public int FirstDataPageIndex => FindFirstDataPage();
    }
}

using NVorbis.Contracts.Ogg;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace NVorbis.Ogg
{
    class PageReader : PageReaderBase, IPageData
    {
        private readonly Dictionary<int, IStreamPageReader> _streamReaders = new Dictionary<int, IStreamPageReader>();
        private readonly Func<Contracts.IPacketProvider, bool> _newStreamCallback;
        private readonly object _readLock = new object();

        private long _nextPageOffset;
        private ushort _pageSize;

        // One page buffer, reused for every page, plus the packet slices of the page currently in it. A page is
        // read into _pageBuf by ReadNextPage (VerifyPage -> GetPageBuffer) and by ReadPageAt/GetPacket, and
        // _hasPackets says whether the packet slices in _packets still describe the bytes currently in _pageBuf:
        // any read into the buffer clears it, and a page read that only wants the header (ReadPageAt, so a seek
        // can look at page granules) leaves the slices dangling until the body is read for real.
        // This is why IPageData.GetPacket hands out a view that is only valid until the next page is read.
        private readonly byte[] _pageBuf = new byte[MaxPageSize];
        private readonly Memory<byte>[] _packets = new Memory<byte>[255];
        private bool _hasPackets;

        public PageReader(Stream stream, bool closeOnDispose, Func<Contracts.IPacketProvider, bool> newStreamCallback)
            : base(stream, closeOnDispose)
        {
            _newStreamCallback = newStreamCallback;
        }

        private ushort ParsePageHeader(byte[] pageBuf, int? streamSerial, bool? isResync)
        {
            var segCnt = pageBuf[26];
            var dataLen = 0;
            var pktCnt = 0;
            var isContinued = false;

            var size = 0;
            var firstPktLen = -1;
            var isContinuation = (pageBuf[5] & 1) != 0;
            for (int i = 0, idx = 27; i < segCnt; i++, idx++)
            {
                var seg = pageBuf[idx];
                size += seg;
                dataLen += seg;
                if (seg < 255)
                {
                    if (size > 0 || (isContinuation && i == 0))
                    {
                        ++pktCnt;
                        if (firstPktLen < 0) firstPktLen = size;
                    }
                    size = 0;
                }
            }
            if (size > 0)
            {
                isContinued = pageBuf[segCnt + 26] == 255;
                ++pktCnt;
                // whole page is a single (continued) packet: no segment < 255 ever closed packet[0]
                if (firstPktLen < 0) firstPktLen = size;
            }

            StreamSerial = streamSerial ?? BitConverter.ToInt32(pageBuf, 14);
            SequenceNumber = BitConverter.ToInt32(pageBuf, 18);
            PageFlags = (PageFlags)pageBuf[5];
            GranulePosition = BitConverter.ToInt64(pageBuf, 6);
            PacketCount = (short)pktCnt;
            IsResync = isResync;
            IsContinued = isContinued;
            PageOverhead = 27 + segCnt;
            FirstPacketLength = firstPktLen < 0 ? 0 : firstPktLen;
            return (ushort)(PageOverhead + dataLen);
        }

        private static void ReadPackets(Memory<byte>[] list, Span<byte> segments, Memory<byte> dataBuffer, bool isContinuation)
        {
            var listIdx = 0;
            var dataIdx = 0;
            var size = 0;

            for (var i = 0; i < segments.Length; i++)
            {
                var seg = segments[i];
                size += seg;
                if (seg < 255)
                {
                    if (size > 0 || (isContinuation && i == 0))
                    {
                        list[listIdx++] = dataBuffer.Slice(dataIdx, size);
                        dataIdx += size;
                    }
                    size = 0;
                }
            }
            if (size > 0)
            {
                list[listIdx] = dataBuffer.Slice(dataIdx, size);
            }
        }

        protected override byte[] GetPageBuffer(int pageLength)
        {
            // The current page's bytes are about to be overwritten, so its packet slices are gone.
            // PageOffset must not short-circuit a later ReadPageAt for the old page either.
            _hasPackets = false;
            PageOffset = -1;
            return _pageBuf;
        }

        public override void Lock()
        {
            Monitor.Enter(_readLock);
        }

        protected override bool CheckLock()
        {
            return Monitor.IsEntered(_readLock);
        }

        public override bool Release()
        {
            if (Monitor.IsEntered(_readLock))
            {
                Monitor.Exit(_readLock);
                return true;
            }
            return false;
        }

        protected override void SaveNextPageSearch()
        {
            // the stream is ahead of the scan by whatever is still queued from a resync
            _nextPageOffset = StreamPosition - QueuedBytes;
        }

        protected override void PrepareStreamForNextPage()
        {
            SeekStream(_nextPageOffset);
            ClearQueue();   // re-read from _nextPageOffset instead; a seek elsewhere may have run in between
        }

        protected override bool AddPage(int streamSerial, byte[] pageBuf, int pageLength, bool isResync)
        {
            PageOffset = StreamPosition - QueuedBytes - pageLength;
            ParsePageHeader(pageBuf, streamSerial, isResync);

            // A page with no packets (no segments, or only empty ones) has nothing to index, but it is still its
            // stream's page: it may be the one that says end of stream. Rejecting it made PageReaderBase ignore
            // the stream's serial, losing every page after it. An unknown stream can't start on one.
            if (PacketCount == 0)
            {
                if (!_streamReaders.TryGetValue(streamSerial, out var known)) return false;
                known.AddEmptyPage();
                if ((PageFlags & PageFlags.EndOfStream) == PageFlags.EndOfStream)
                {
                    _streamReaders.Remove(streamSerial);
                }
                return true;
            }

            ReadPackets(_packets, new Span<byte>(pageBuf, 27, pageBuf[26]), new Memory<byte>(pageBuf, 27 + pageBuf[26], pageLength - 27 - pageBuf[26]), (pageBuf[5] & 1) != 0);
            _hasPackets = true;

            if (_streamReaders.TryGetValue(streamSerial, out var spr))
            {
                spr.AddPage();

                // if we've read the last page, remove from our list so cleanup can happen.
                // this is safe because the instance still has access to us for reading.
                if ((PageFlags & PageFlags.EndOfStream) == PageFlags.EndOfStream)
                {
                    _streamReaders.Remove(StreamSerial);
                }
            }
            else
            {
                var streamReader = new StreamPageReader(this, StreamSerial);
                streamReader.AddPage();
                _streamReaders.Add(StreamSerial, streamReader);
                if (!_newStreamCallback(streamReader.PacketProvider))
                {
                    _streamReaders.Remove(StreamSerial);
                    return false;
                }
            }
            return true;
        }

        public override bool ReadPageAt(long offset)
        {
            // make sure we're locked; no sense reading if we aren't
            if (!CheckLock()) throw new InvalidOperationException("Must be locked prior to reading!");

            // this should be safe; we've already checked the page by now

            if (offset == PageOffset)
            {
                // short circuit for when we've already loaded the page
                return true;
            }

            // The header goes into the shared page buffer, so whatever packet slices it held are no longer valid.
            var hdrBuf = _pageBuf;
            _hasPackets = false;

            SeekStream(offset);
            var cnt = EnsureRead(hdrBuf, 0, 27);

            PageOffset = offset;
            if (VerifyHeader(hdrBuf, 0, ref cnt))
            {
                // don't read the whole page yet; if our caller is seeking, they won't need packets anyway
                _pageSize = ParsePageHeader(hdrBuf, null, null);
                return true;
            }
            return false;
        }

        protected override void SetEndOfStreams()
        {
            foreach (var kvp in _streamReaders)
            {
                kvp.Value.SetEndOfStream();
            }
            _streamReaders.Clear();
        }


        #region IPacketData

        public long PageOffset { get; private set; }

        public int StreamSerial { get; private set; }

        public int SequenceNumber { get; private set; }

        public PageFlags PageFlags { get; private set; }

        public long GranulePosition { get; private set; }

        public short PacketCount { get; private set; }

        public bool? IsResync { get; private set; }

        public bool IsContinued { get; private set; }

        public int PageOverhead { get; private set; }

        public int FirstPacketLength { get; private set; }

        public Memory<byte> GetPacket(int packetIndex)
        {
            if (!CheckLock()) throw new InvalidOperationException("Must be locked!");

            if (!_hasPackets)
            {
                var pageBuf = _pageBuf;
                SeekStream(PageOffset);
                EnsureRead(pageBuf, 0, _pageSize);
                ReadPackets(_packets, new Span<byte>(pageBuf, 27, pageBuf[26]), new Memory<byte>(pageBuf, 27 + pageBuf[26], _pageSize - 27 - pageBuf[26]), (pageBuf[5] & 1) != 0);
                _hasPackets = true;
            }

            // A view of the shared page buffer: valid until the next page is read into it.
            return packetIndex < PacketCount ? _packets[packetIndex] : Memory<byte>.Empty;
        }

        #endregion
    }
}
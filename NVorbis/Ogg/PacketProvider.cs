using NVorbis.Contracts;
using NVorbis.Contracts.Ogg;
using System;
using System.Collections.Generic;

namespace NVorbis.Ogg
{
    class PacketProvider : Contracts.IPacketProvider, IPacketReader
    {
        private readonly IStreamPageReader _reader;

        private int _pageIndex;
        private int _packetIndex;

        private int _lastPacketPageIndex;
        private int _lastPacketPacketIndex;
        private Packet _lastPacket;
        private int _nextPacketPageIndex;
        private int _nextPacketPacketIndex;

        // Two Packet instances per provider, reused: _packet backs GetNextPacket()/PeekNextPacket() (the reads, and
        // the packet cached as _lastPacket), _seekPacket the packets built by the granule-counting walks a seek
        // does. A packet handed out by the provider is therefore valid only until the provider creates its next one.
        private readonly Packet _packet;
        private readonly Packet _seekPacket;

        // Granule positions of the packets of the page a seek resolves (a page holds at most 255 packets), reused
        // across seeks. GetTargetPageInfo writes every entry in [0, packetCount) before FindPacket reads them, and
        // the length travels with it as gpsCount, so the reused array needs no clearing.
        private readonly long[] _seekGranules = new long[255];

        // Begin-of-stream anchor: the (page, packet) where decodable content starts.  The codec declares it
        // explicitly via SetContentStart -- it captures the position from CurrentPage/CurrentPacket right after
        // consuming its header packets.  The container never INFERS where content begins from page flags;
        // "how many non-content packets precede content" is codec knowledge.
        private int? _contentStartPage;
        private int? _contentStartPacket;

        public bool CanSeek => true;

        public int CurrentPage => _pageIndex;

        public int CurrentPacket => _packetIndex;

        // The first-page shortcut and the NormalizePacketIndex snap both anchor at the content start, which only
        // the codec can identify.  It must have declared it (SetContentStart) before any seek that reaches the
        // first data page; a decoder does so up front, in its constructor.
        private void RequireContentStart()
        {
            if (_contentStartPacket == null)
            {
                throw new InvalidOperationException(
                    "Begin-of-stream anchor not established: the codec must declare the content start (SetContentStart) before seeking to the stream start by granule position.");
            }
        }

        public int StreamSerial { get; }

        public Func<GranuleDiscrepancy, GranuleDiscrepancyResolution?> GranuleDiscrepancyHandler { get; set; }

        internal PacketProvider(IStreamPageReader reader, int streamSerial)
        {
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));

            StreamSerial = streamSerial;

            _packet = new Packet(this);
            _seekPacket = new Packet(this);
        }

        public long GetGranuleCount()
        {
            if (_reader == null) throw new ObjectDisposedException(nameof(PacketProvider));

            if (!_reader.HasAllPages)
            {
                // this will force the reader to attempt to read all pages
                _reader.GetPage(int.MaxValue, out _, out _, out _, out _, out _, out _);
            }
            return _reader.MaxGranulePosition.Value;
        }

        public IPacket GetNextPacket()
        {
            return GetNextPacket(ref _pageIndex, ref _packetIndex);
        }

        public IPacket PeekNextPacket()
        {
            var pageIndex = _pageIndex;
            var packetIndex = _packetIndex;
            return GetNextPacket(ref pageIndex, ref packetIndex);
        }

        public long SeekTo(long granulePos, int preRoll, GetPacketGranuleCount getPacketGranuleCount)
        {
            var (resolvedGranulePos, pageIndex, packetIndex) = ResolveSeek(granulePos, preRoll, getPacketGranuleCount);

            // Commit the resolved position as the new read cursor.
            _lastPacket = null;
            _pageIndex = pageIndex;
            _packetIndex = packetIndex;
            return resolvedGranulePos;
        }

        public long PeekTo(long granulePos, int preRoll, GetPacketGranuleCount getPacketGranuleCount)
        {
            // Identical resolution to SeekTo, but the read cursor (_pageIndex/_packetIndex/_lastPacket) is
            // left untouched.  This lets the decoder learn a seek target's start granule -- e.g. resolving
            // the stream's begin-of-stream offset for a TotalFrames or SeekTo query -- without repositioning
            // the provider, which is what made querying TotalFrames mid-decode corrupt subsequent reads.
            return ResolveSeek(granulePos, preRoll, getPacketGranuleCount).granulePos;
        }

        public void SeekTo(int pageIndex, int packetIndex)
        {
            if (_reader == null) throw new ObjectDisposedException(nameof(PacketProvider));

            // Pure reposition: the caller gave an exact packet it knows is valid, so don't validate it,
            // compute its granule, or touch the content-start anchor (that is SetContentStart's job).  This
            // keeps a repeated seek-to-start (a gapless loop) from re-walking the first data page.
            _lastPacket = null;
            _pageIndex = pageIndex;
            _packetIndex = packetIndex;
        }

        public long PeekTo(int pageIndex, int packetIndex, GetPacketGranuleCount getPacketGranuleCount)
        {
            if (_reader == null) throw new ObjectDisposedException(nameof(PacketProvider));

            return ResolvePacketStartGranule(pageIndex, packetIndex, getPacketGranuleCount);
        }

        // The codec declares where content begins explicitly; the container never infers it.  The first-page
        // shortcut and NormalizePacketIndex snap read this anchor back and require it to have been set.
        public void SetContentStart(int pageIndex, int packetIndex)
        {
            if (_reader == null) throw new ObjectDisposedException(nameof(PacketProvider));

            _contentStartPage = pageIndex;
            _contentStartPacket = packetIndex;
        }

        // Start granule of the begin-of-stream (page, packet).  The accounting starts fresh on this page --
        // there's no preceding audio page to carry a continued-packet length from -- so firstRealPacket comes
        // from the page's own continuation flag (generic Ogg positioning: is packet 0 a continuation-tail?)
        // and lastPagePacketLength is 0.  packetIndex (the codec's first audio packet) selects the result, so
        // audio needn't be the first non-continuation packet.
        private long ResolvePacketStartGranule(int pageIndex, int packetIndex, GetPacketGranuleCount getPacketGranuleCount)
        {
            _reader.GetPage(pageIndex, out _, out _, out var isContinuation, out _, out _, out _);
            var firstRealPacket = isContinuation ? 1 : 0;
            var (gps, gpsCount, endGP) = GetTargetPageInfo(pageIndex, firstRealPacket, 0, getPacketGranuleCount);
            return packetIndex < gpsCount ? gps[packetIndex] : endGP;
        }

        // Resolves the target page/packet and its start granule without mutating the read cursor.
        //
        // Leaving the cursor untouched is a SAME-THREAD concern, not a cross-thread one: a PeekTo issued to
        // resolve a length/offset in the middle of a sequential decode must not move the decode cursor out
        // from under the in-progress read.  A single provider is not safe for concurrent use (see the
        // IPacketProvider thread-safety remarks) -- this walk touches shared page-reader state (the
        // page-offset list, the last-page cache) without a walk-spanning lock, so the caller must serialize
        // it against any other use of the same provider.
        private (long granulePos, int pageIndex, int packetIndex) ResolveSeek(long granulePos, int preRoll, GetPacketGranuleCount getPacketGranuleCount)
        {
            if (_reader == null) throw new ObjectDisposedException(nameof(PacketProvider));

            int pageIndex = _reader.FindPage(granulePos);
            int packetIndex;

            if (pageIndex <= _reader.FirstDataPageIndex)
            {
                // We are on the very first audio page (or somehow before it). There is no preceding audio
                // page to validate granule positions against, so skip the complex FindPacket logic and anchor
                // at the stream's content start.  That packet is the codec-declared begin-of-stream anchor
                // (issue #37: a header tail may occupy packet 0, so audio needn't be index 0); the container
                // never guesses it from page flags and throws if the codec never declared it.  The raw start
                // granule is returned as-is -- it can be slightly negative from block-size accounting -- and
                // the codec decides whether that means "begins at 0" (Vorbis has no begin-trim) or a real
                // pre-skip (issue #35).
                //
                // The first audio page may hold MANY packets (ffmpeg's muxer fills a page by DURATION, so it
                // can carry ~1 s of audio), and a target anywhere in it is answered the same way: anchor on
                // the content start and let the caller roll forward through the packets in between. Walking
                // the page's per-packet end-granules to pick the target's packet here would skip that decode
                // work; anchoring is exact as long as the caller's roll-forward keeps its decode state in
                // step (see StreamDecoder.SeekTo), which is what makes a mid-first-page seek sample-exact.
                RequireContentStart();
                granulePos = ResolvePacketStartGranule(_contentStartPage.Value, _contentStartPacket.Value, getPacketGranuleCount);
                pageIndex = _contentStartPage.Value;
                packetIndex = _contentStartPacket.Value;
            }
            else
            {
                packetIndex = FindPacket(pageIndex, preRoll, ref granulePos, getPacketGranuleCount);

                if (!NormalizePacketIndex(ref pageIndex, ref packetIndex))
                {
                    throw new ArgumentOutOfRangeException(nameof(granulePos));
                }
            }

            return (granulePos, pageIndex, packetIndex);
        }

        private (long lastPageGranulePos, int lastPagePacketLength, int firstRealPacket) GetPreviousPageInfo(int pageIndex, GetPacketGranuleCount getPacketGranuleCount)
        {
            if (pageIndex > 0)
            {
                int lastPagePacketLength;
                if (_reader.GetPage(pageIndex - 1, out var lastPageGranulePos, out _, out _, out var isContinued, out var lastPacketCount, out _))
                {
                    if (pageIndex > _reader.FirstDataPageIndex)
                    {
                        --pageIndex;
                        var lastPacketIndex = lastPacketCount - 1;
                        // this will either be a continued packet OR the last packet of the last page
                        // in both cases that's precisely the value we need
                        var lastPacket = CreatePacket(ref pageIndex, ref lastPacketIndex, false, 0, false, isContinued, lastPacketCount, 0, countGranulesOnly: true);
                        if (lastPacket == null)
                        {
                            throw new System.IO.InvalidDataException("Could not find end of continuation!");
                        }
                        lastPagePacketLength = getPacketGranuleCount(lastPacket);
                    }
                    else
                    {
                        lastPagePacketLength = 0;
                    }
                    return (lastPageGranulePos, lastPagePacketLength, isContinued ? 1 : 0);
                }
                throw new System.IO.InvalidDataException("Could not get preceding page?!");
            }
            else
            {
                return (0, 0, 0);
            }
        }

        private (long[] gps, int gpsCount, long endGP) GetTargetPageInfo(int pageIndex, int firstRealPacket, int lastPagePacketLength, GetPacketGranuleCount getPacketGranuleCount)
        {
            if (!_reader.GetPage(pageIndex, out var pageGranulePos, out var isResync, out var isContinuation, out var isContinued, out var packetCount, out _))
            {
                throw new System.IO.InvalidDataException("Could not get found page?!");
            }

            if (isContinued)
            {
                // if continued, the last packet index doesn't apply
                packetCount--;
            }

            // get the granule positions of all packets in the page
            var gps = _seekGranules;
            var endGP = pageGranulePos;
            for (var i = packetCount - 1; i >= firstRealPacket; i--)
            {
                gps[i] = endGP;

                // it would be nice to pass false instead of isContinued, but (hypothetically) we don't know if getPacketGranuleCount(...) needs the whole thing...
                // Vorbis doesn't, but someone might decide to try to use us for another purpose so we'll be good here.
                var packet = CreatePacket(ref pageIndex, ref i, false, pageGranulePos, i == 0 && isResync, isContinued, packetCount, 0, countGranulesOnly: true);
                if (packet == null)
                {
                    throw new System.IO.InvalidDataException("Could not find end of continuation!");
                }
                endGP -= getPacketGranuleCount(packet);
            }

            // if we're continued, the continued packet ends on our calculated endGP
            if (firstRealPacket == 1)
            {
                gps[0] = endGP;
                endGP -= lastPagePacketLength;
            }

            return (gps, packetCount, endGP);
        }

        // Three deliberately narrow, evidence-based cases when calculated end-granule != next page's stored
        // granule: (1) a positive discrepancy the codec recognizes and accounts for (reported opaquely via
        // GranuleDiscrepancyHandler -- the container stays codec-agnostic), (2) a positive discrepancy the
        // codec doesn't claim: a genuine spliced-timeline hole, (3) a negative discrepancy: EOS-clip over-count.
        // A fourth scenario found in the wild should be a fourth explicit case, not folded into these.
        private int FindPacket(long[] gps, int gpsCount, long endGP, long lastPageGranulePos, int lastPagePacketLength, ref long granulePos)
        {
            // check for a positive discrepancy the codec may want to account for...
            if (endGP != lastPageGranulePos)
            {
                var diff = endGP - lastPageGranulePos;
                if (diff > 0)
                {
                    // Report the discrepancy opaquely; the codec (not the container) decides whether
                    // it is a recognized encoder artifact and, if so, which packet/granule to snap to.
                    // A null result means "no claim" -- fall through to the generic granule-hole path.
                    var resolution = GranuleDiscrepancyHandler?.Invoke(
                        new GranuleDiscrepancy(granulePos, endGP, lastPagePacketLength, diff));
                    if (resolution.HasValue)
                    {
                        granulePos = resolution.Value.GranulePos;
                        return resolution.Value.PacketOffset;
                    }
                    // otherwise there's a granule hole between the previous page and this one:
                    // the stream's timeline skips forward, e.g. because it was spliced together
                    // from segments (issue #39).  This page's granule positions are internally
                    // consistent, so gps is already correct; a request that falls inside the
                    // hole matches this page's first packet in the loop below and reports the
                    // packet's true start granule, which the caller clamps forward to.
                }
                else
                {
                    // backward calculation over-counted samples (e.g., EOS-clipped last page);
                    // shift gps up to align with the known previous-page boundary.  endGP is the start
                    // granule of the page's first packet -- the value returned when the target lands on that
                    // packet -- so it must take the same shift, or that one seek rolls forward by the
                    // over-count and plays audio from that far into the stream.
                    for (var i = 0; i < gpsCount; i++)
                    {
                        gps[i] -= diff;
                    }
                    endGP = lastPageGranulePos;
                }
            }

            // finally, find the packet with the requested granulePos
            for (var i = 0; i < gpsCount; i++)
            {
                if (gps[i] >= granulePos)
                {
                    granulePos = i == 0 ? endGP : gps[i - 1];
                    return i;
                }
            }

            throw new System.IO.InvalidDataException("Could not find seek packet?!");
        }

        private int FindPacket(int pageIndex, int preRoll, ref long granulePos, GetPacketGranuleCount getPacketGranuleCount)
        {
            // pageIndex is _probably_ the correct page (bugs in libogg mean long->short over page boundary isn't always correct).
            // We check for this by looking for a difference in the previous page's granulePos vs. the calculated value

            // first we look at the page info to see how it is set up
            var (lastPageGranulePos, lastPagePacketLength, firstRealPacket) = GetPreviousPageInfo(pageIndex, getPacketGranuleCount);

            // now get the info on the target page
            var (gps, gpsCount, endGP) = GetTargetPageInfo(pageIndex, firstRealPacket, lastPagePacketLength, getPacketGranuleCount);

            // finally figure out which packet in our known info we need to use
            var packetIndex = FindPacket(gps, gpsCount, endGP, lastPageGranulePos, lastPagePacketLength, ref granulePos);

            // then apply the preRoll (but only if we're not seeking into the first packet, which is its own preRoll)
            if (endGP > 0 || packetIndex > 1)
            {
                packetIndex -= preRoll;
            }
            return packetIndex;
        }

        // this method calc's the appropriate page and packet prior to the one specified, honoring continuations and handling negative packetIndex values
        // if packet index is larger than the current page allows, we just return it as-is
        private bool NormalizePacketIndex(ref int pageIndex, ref int packetIndex)
        {
            if (!_reader.GetPage(pageIndex, out _, out var isResync, out var isContinuation, out _, out _, out _))
            {
                return false;
            }

            var pgIdx = pageIndex;
            var pktIdx = packetIndex;
            var firstDataPage = _reader.FirstDataPageIndex;

            while (pktIdx < (isContinuation ? 1: 0))
            {
                // can't merge across resync
                if (isContinuation && isResync) return false;

                // walked back to the first audio page without resolving — snap to stream
                // beginning, consistent with the SeekTo first-page shortcut. Without this bound, a
                // pathological one-continued-packet-per-page stream is an O(N) walk that only ends when
                // GetPage throws on a negative index; the bound makes it an O(1) snap.
                if (pgIdx <= firstDataPage)
                {
                    RequireContentStart();
                    pageIndex = _contentStartPage.Value;
                    packetIndex = _contentStartPacket.Value;
                    return true;
                }

                // get the previous packet
                var wasContinuation = isContinuation;
                if (!_reader.GetPage(--pgIdx, out _, out isResync, out isContinuation, out var isContinued, out var packetCount, out _))
                {
                    return false;
                }

                // can't merge if continuation flags don't match
                if (wasContinuation && !isContinued) return false;

                // add the previous packet's packetCount
                pktIdx += packetCount - (wasContinuation ? 1 : 0);
            }

            pageIndex = pgIdx;
            packetIndex = pktIdx;
            return true;
        }

        private Packet GetNextPacket(ref int pageIndex, ref int packetIndex)
        {
            if (_reader == null) throw new ObjectDisposedException(nameof(PacketProvider));

            if (_lastPacketPacketIndex != packetIndex || _lastPacketPageIndex != pageIndex || _lastPacket == null)
            {
                _lastPacket = null;

                while (_reader.GetPage(pageIndex, out var granulePos, out var isResync, out _, out var isContinued, out var packetCount, out var pageOverhead))
                {
                    _lastPacketPageIndex = pageIndex;
                    _lastPacketPacketIndex = packetIndex;
                    _lastPacket = CreatePacket(ref pageIndex, ref packetIndex, true, granulePos, isResync, isContinued, packetCount, pageOverhead);
                    _nextPacketPageIndex = pageIndex;
                    _nextPacketPacketIndex = packetIndex;
                    break;
                }
            }
            else
            {
                pageIndex = _nextPacketPageIndex;
                packetIndex = _nextPacketPacketIndex;
            }
            return _lastPacket;
        }

        // countGranulesOnly marks the two seek-path walks that build a packet for one question: how many
        // granules does it carry. They are the only callers that may see a packet whose continuation page is
        // gone (a stream truncated mid-packet, with no EOS page); see the walk below.
        private Packet CreatePacket(ref int pageIndex, ref int packetIndex, bool advance, long granulePos, bool isResync, bool isContinued, int packetCount, int pageOverhead, bool countGranulesOnly = false)
        {
            // Reuse an instance instead of allocating one: the advancing one (the reads, and the packet cached as
            // _lastPacket) and the other one (the granule-counting walks a seek does). Its data parts are added to
            // the instance's own list, and its bytes are fetched lazily when it is read -- see Packet.EnsureData --
            // because the continuation walk below moves the page reader's shared page buffer.
            var packet = advance ? _packet : _seekPacket;
            if (advance)
            {
                // The cached packet IS the instance being rebuilt, so the cache is void from now on.
                _lastPacket = null;
            }
            packet.Init(isResync);

            var parts = packet.DataParts;
            var firstPart = (pageIndex << 8) | packetIndex;
            parts.Add(firstPart);

            // The first part's byte count is taken now (the page it lives on is the reader's current page, so this
            // is a slice of a buffer that is already in memory); the continuation parts' lengths come from the
            // segment tables the walk below reads. Together they are the packet's exact total, which TotalBits
            // reports without having to have read every part.
            var dataBytes = _reader.GetPagePacket(pageIndex, packetIndex).Length;

            // make sure we handle continuations
            bool isLastPacket;
            bool isFirstPacket;
            var finalPage = pageIndex;

            if (isContinued && packetIndex == packetCount - 1)
            {
                // by definition, it's the first packet in the page it ends on
                isFirstPacket = true;

                // but we don't want to include the current page's overhead if we didn't start the page
                if (packetIndex > 0)
                {
                    pageOverhead = 0;
                }

                // go read the next page(s) that include this packet
                var contPageIdx = pageIndex;
                while (isContinued)
                {
                    if (!_reader.GetPage(++contPageIdx, out granulePos, out isResync, out var isContinuation, out isContinued, out packetCount, out var contPageOverhead))
                    {
                        // no more pages?  In any case, we can't satify the request
                        //
                        // ...except the granule-counting walks (countGranulesOnly), which hit exactly this on a
                        // stream truncated mid-packet: the continuation page is gone. Handing back the part we
                        // do have is exact there -- the codec derives a packet's granule count from its header,
                        // which lives in the first part, and a page's granule position counts only the packets
                        // that END in it, so the missing tail contributes nothing to the granule math. (Those
                        // walks read nothing off the packet but its granule count; the fields this leaves unset
                        // -- granule position, end-of-stream -- are the decode path's.) Refusing it turned
                        // "seek inside the last complete page of a truncated file" into "Could not find end of
                        // continuation!" while the same file played from the front fine.
                        // The decode path (advance: true, the only other caller) keeps returning null: a
                        // truncated tail is not a decodable packet, so the linear decode stops at the last
                        // page boundary.
                        if (!countGranulesOnly) return null;
                        break;
                    }
                    pageOverhead += contPageOverhead;

                    // if the next page isn't a continuation or is a resync, the stream is broken so we'll just return what we could get
                    if (!isContinuation || isResync)
                    {
                        break;
                    }

                    // if the next page is continued, only keep reading if there are no more packets in the page
                    if (isContinued && packetCount > 1)
                    {
                        isContinued = false;
                    }

                    // track the continuation page and its contribution to the packet's total length.
                    // The continued portion is always packet[0] of the continuation page, whose byte
                    // length GetPage just derived from the segment table (no page-body read).
                    parts.Add(contPageIdx << 8);
                    dataBytes += _reader.LastPageFirstPacketLength;
                }

                // we're now the first packet in the final page, so we'll act like it...
                isLastPacket = packetCount == 1;

                // track the final page read
                finalPage = contPageIdx;
            }
            else
            {
                isFirstPacket = packetIndex == 0;
                isLastPacket = packetIndex == packetCount - 1;
            }

            packet.SetDataByteCount(dataBytes);
            packet.IsResync = isResync;

            // if it's the first packet, associate the container overhead with it
            if (isFirstPacket)
            {
                packet.ContainerOverheadBits = pageOverhead * 8;
            }

            // if we're the last packet completed in the page, set the .GranulePosition
            if (isLastPacket)
            {
                packet.GranulePosition = granulePos;

                // if we're the last packet completed in the page, no more pages are available, and _hasAllPages is set, set .IsEndOfStream
                if (_reader.HasAllPages && finalPage == _reader.PageCount - 1)
                {
                    packet.IsEndOfStream = true;
                }
            }

            if (advance)
            {
                // if we've advanced a page, we continued a packet and should pick up with the next page
                if (finalPage != pageIndex)
                {
                    // we're on the final page now
                    pageIndex = finalPage;

                    // the packet index will be modified below, so set it to the end of the continued packet
                    packetIndex = 0;
                }

                // if we're on the last packet in the page, move to the next page
                // we can't use isLast here because the logic is different; last in page granule vs. last in physical page
                if (packetIndex == packetCount - 1)
                {
                    ++pageIndex;
                    packetIndex = 0;
                }
                // otherwise, just move to the next packet
                else
                {
                    ++packetIndex;
                }
            }

            // done!
            return packet;
        }

        Memory<byte> IPacketReader.GetPacketData(int pagePacketIndex)
        {
            var pageIndex = (pagePacketIndex >> 8) & 0xFFFFFF;
            var packetIndex = pagePacketIndex & 0xFF;

            return _reader.GetPagePacket(pageIndex, packetIndex);
        }

        void IPacketReader.InvalidatePacketCache(IPacket packet)
        {
            if (ReferenceEquals(_lastPacket, packet))
            {
                _lastPacket = null;
            }
        }
    }
}

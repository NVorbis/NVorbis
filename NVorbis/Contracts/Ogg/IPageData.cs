using System;

namespace NVorbis.Contracts.Ogg
{
    interface IPageData : IPageReader
    {
        long PageOffset { get; }
        int StreamSerial { get; }
        int SequenceNumber { get; }
        PageFlags PageFlags { get; }
        long GranulePosition { get; }
        short PacketCount { get; }
        bool? IsResync { get; }
        bool IsContinued { get; }
        int PageOverhead { get; }

        // Byte length of this page's first packet (packet[0]), derived from the segment table during
        // header parse — available without materializing the page body. Used to size a continued
        // packet's total up front (its portion on each continuation page is that page's packet[0]).
        int FirstPacketLength { get; }

        Memory<byte>[] GetPackets();
    }
}

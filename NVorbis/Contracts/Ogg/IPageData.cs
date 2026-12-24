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

        /// <summary>
        /// Gets the data of one packet of the current page, or <see cref="Memory{T}.Empty"/> if the page has no such packet.
        /// </summary>
        /// <remarks>
        /// The returned memory is a view of the reader's page buffer: it is only valid until the next page is read
        /// into that buffer, so a caller must copy what it needs to keep.
        /// </remarks>
        Memory<byte> GetPacket(int packetIndex);
    }
}

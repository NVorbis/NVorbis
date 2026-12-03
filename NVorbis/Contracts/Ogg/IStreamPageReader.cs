using System;

namespace NVorbis.Contracts.Ogg
{
    interface IStreamPageReader
    {
        IPacketProvider PacketProvider { get; }

        void AddPage();

        /// <summary>
        /// Records a page of this stream that holds no packets: it is not indexed, but it counts for sequence
        /// numbers and resyncs, and may be the end-of-stream page.
        /// </summary>
        void AddEmptyPage();

        /// <summary>
        /// Gets the data of one packet of the given page, or <see cref="Memory{T}.Empty"/> if that page has no such packet.
        /// </summary>
        /// <remarks>
        /// The returned memory is a view of the page reader's shared page buffer: it is only valid until the next
        /// page is read into that buffer, so a caller must fetch a packet's bytes when it consumes the packet, not
        /// when it learns the packet exists.
        /// </remarks>
        Memory<byte> GetPagePacket(int pageIndex, int packetIndex);

        int FindPage(long granulePos);

        bool GetPage(int pageIndex, out long granulePos, out bool isResync, out bool isContinuation, out bool isContinued, out int packetCount, out int pageOverhead);

        // First-packet byte length of the most recently GetPage'd page. Valid only immediately after a
        // successful GetPage, before the next one; lets CreatePacket size a continued packet's tail
        // (packet[0] on each continuation page) without forcing a page-body read.
        int LastPageFirstPacketLength { get; }

        void SetEndOfStream();

        int PageCount { get; }

        bool HasAllPages { get; }

        long? MaxGranulePosition { get; }

        int FirstDataPageIndex { get; }
    }
}

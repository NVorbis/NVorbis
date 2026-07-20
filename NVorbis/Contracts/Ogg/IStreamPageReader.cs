using System;

namespace NVorbis.Contracts.Ogg
{
    interface IStreamPageReader
    {
        IPacketProvider PacketProvider { get; }

        void AddPage();

        Memory<byte>[] GetPagePackets(int pageIndex);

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

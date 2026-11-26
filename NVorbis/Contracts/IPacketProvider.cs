using System;

namespace NVorbis.Contracts
{
    /// <summary>
    /// Encapsulates a method that calculates the number of granules decodable from the specified packet.
    /// </summary>
    /// <param name="packet">The <see cref="IPacket"/> to calculate.</param>
    /// <returns>The calculated number of granules.</returns>
    public delegate int GetPacketGranuleCount(IPacket packet);

    /// <summary>
    /// Facts about a positive granule discrepancy the container found while reconstructing a
    /// page boundary: its calculated end-granule exceeds the encoder's stored granule.  The
    /// container reports these facts to the codec without interpreting them.
    /// </summary>
    public readonly struct GranuleDiscrepancy
    {
        /// <summary>The granule position being sought.</summary>
        public long TargetGranule { get; }
        /// <summary>The container's calculated boundary granule.</summary>
        public long CalculatedEndGranule { get; }
        /// <summary>The number of granules in the prior page's last packet.</summary>
        public long PreviousPageLastPacketLength { get; }
        /// <summary>Calculated minus stored; always greater than zero here.</summary>
        public long Diff { get; }

        /// <summary>Creates a new <see cref="GranuleDiscrepancy"/>.</summary>
        public GranuleDiscrepancy(long targetGranule, long calculatedEndGranule, long previousPageLastPacketLength, long diff)
        {
            TargetGranule = targetGranule;
            CalculatedEndGranule = calculatedEndGranule;
            PreviousPageLastPacketLength = previousPageLastPacketLength;
            Diff = diff;
        }
    }

    /// <summary>
    /// The codec's resolution of a <see cref="GranuleDiscrepancy"/>: the packet the container
    /// should seek to and the granule at the start of that packet.
    /// </summary>
    public readonly struct GranuleDiscrepancyResolution
    {
        /// <summary>Page-relative packet index to seek to; negative steps into the prior page.</summary>
        public int PacketOffset { get; }
        /// <summary>The granule at the start of that packet.</summary>
        public long GranulePos { get; }

        /// <summary>Creates a new <see cref="GranuleDiscrepancyResolution"/>.</summary>
        public GranuleDiscrepancyResolution(int packetOffset, long granulePos)
        {
            PacketOffset = packetOffset;
            GranulePos = granulePos;
        }
    }

    /// <summary>
    /// Describes an interface for a packet stream reader.
    /// </summary>
    /// <remarks>
    /// Thread safety: a single <see cref="IPacketProvider"/> instance is NOT safe for concurrent use --
    /// the caller must serialize all access to it (reading packets, querying length/position, and seeking).
    /// Distinct providers obtained from the same container (one per logical stream) are NOT safe to drive
    /// concurrently either: they share the container's page buffer, so a page read for one logical stream
    /// overwrites the bytes a packet of another logical stream is pointing at. Drive every provider of one
    /// container from a single thread, or copy a packet's bytes out before letting another stream read.
    /// <para>
    /// Lifetime: a packet handed out by <see cref="GetNextPacket"/> or <see cref="PeekNextPacket"/> is a
    /// pooled instance, valid until the provider creates its next packet; the Ogg container's packets are
    /// also views of that container's page buffer, so read a packet while you hold it.
    /// </para>
    /// </remarks>
    public interface IPacketProvider
    {
        /// <summary>
        /// Gets whether the provider supports seeking.
        /// </summary>
        bool CanSeek { get; }

        /// <summary>
        /// Gets the serial number of this provider's data stream.
        /// </summary>
        int StreamSerial { get; }

        /// <summary>
        /// Gets the page index at the provider's current read position.
        /// </summary>
        /// <remarks>
        /// Together with <see cref="CurrentPacket"/> this locates the provider's cursor.  A codec can capture
        /// it -- e.g. right after consuming its header packets, where the cursor sits on the first audio
        /// packet -- declare it as the content start via <see cref="SetContentStart(int, int)"/>, and later
        /// seek back to it with <see cref="SeekTo(int, int)"/>, rather than have the container infer where
        /// audio begins.
        /// </remarks>
        int CurrentPage { get; }

        /// <summary>
        /// Gets the packet index (within <see cref="CurrentPage"/>) at the provider's current read position.
        /// </summary>
        int CurrentPacket { get; }

        /// <summary>
        /// Gets the next packet in the stream and advances to the next packet position.
        /// </summary>
        /// <returns>The <see cref="IPacket"/> instance for the next packet if available, otherwise <see langword="null"/>.</returns>
        /// <remarks>
        /// The returned instance is pooled: a later call that creates a packet reuses it, so read what you need
        /// from it before asking for the next one, and call <see cref="IPacket.Done"/> when finished with it.
        /// </remarks>
        IPacket GetNextPacket();

        /// <summary>
        /// Gets the next packet in the stream without advancing to the next packet position.
        /// </summary>
        /// <returns>The <see cref="IPacket"/> instance for the next packet if available, otherwise <see langword="null"/>.</returns>
        /// <remarks>
        /// The returned instance is pooled: a later call that creates a packet reuses it, so read what you need
        /// from it before asking for the next one, and call <see cref="IPacket.Done"/> when finished with it.
        /// </remarks>
        IPacket PeekNextPacket();

        /// <summary>
        /// Seeks the stream to the packet that is prior to the requested granule position by the specified preroll number of packets.
        /// </summary>
        /// <param name="granulePos">The granule position to seek to.</param>
        /// <param name="preRoll">The number of packets to seek backward prior to the granule position.</param>
        /// <param name="getPacketGranuleCount">A <see cref="GetPacketGranuleCount"/> delegate that returns the number of granules in the specified packet.</param>
        /// <returns>The granule position at the start of the packet containing the requested position.</returns>
        long SeekTo(long granulePos, int preRoll, GetPacketGranuleCount getPacketGranuleCount);

        /// <summary>
        /// Determines the granule position that <see cref="SeekTo(long, int, GetPacketGranuleCount)"/> would
        /// resolve for the requested position, without changing the provider's current read position.
        /// </summary>
        /// <remarks>
        /// Lets a caller learn a seek target's start granule -- e.g. resolving the stream's begin-of-stream
        /// offset for a total-length or seek query -- without disturbing an in-progress sequential decode.
        /// </remarks>
        /// <param name="granulePos">The granule position to evaluate.</param>
        /// <param name="preRoll">The number of packets to seek backward prior to the granule position.</param>
        /// <param name="getPacketGranuleCount">A <see cref="GetPacketGranuleCount"/> delegate that returns the number of granules in the specified packet.</param>
        /// <returns>The granule position at the start of the packet containing the requested position.</returns>
        long PeekTo(long granulePos, int preRoll, GetPacketGranuleCount getPacketGranuleCount);

        /// <summary>
        /// Positions the read cursor directly at the specified page and packet.  The caller supplies an exact
        /// packet it already knows is valid -- e.g. a position captured from <see cref="CurrentPage"/>/
        /// <see cref="CurrentPacket"/> -- so the provider does not validate it or compute its granule.  This is
        /// a pure reposition, cheap enough to repeat (e.g. a gapless loop seeking to the stream start).
        /// </summary>
        /// <param name="pageIndex">The page index to position at.</param>
        /// <param name="packetIndex">The packet index within that page to position at.</param>
        void SeekTo(int pageIndex, int packetIndex);

        /// <summary>
        /// Declares where the stream's decodable content begins, as the page/packet the codec identifies --
        /// e.g. the cursor left on the first audio packet once its header packets are consumed.  The container
        /// never infers this: how many non-content packets precede the content is codec knowledge.
        /// </summary>
        /// <remarks>
        /// A granule-based <see cref="SeekTo(long, int, GetPacketGranuleCount)"/> whose resolution reaches the
        /// first data page anchors here; it throws if the content start was never set, rather than guess.
        /// </remarks>
        /// <param name="pageIndex">The page index at which content begins.</param>
        /// <param name="packetIndex">The packet index within that page at which content begins.</param>
        void SetContentStart(int pageIndex, int packetIndex);

        /// <summary>
        /// Determines the start granule of the specified page and packet without changing the provider's
        /// current read position.  The page/packet analogue of <see cref="PeekTo(long, int, GetPacketGranuleCount)"/>.
        /// </summary>
        /// <param name="pageIndex">The page index to evaluate.</param>
        /// <param name="packetIndex">The packet index within that page to evaluate.</param>
        /// <param name="getPacketGranuleCount">A <see cref="GetPacketGranuleCount"/> delegate that returns the number of granules in the specified packet.</param>
        /// <returns>The granule position at the start of the specified packet.</returns>
        long PeekTo(int pageIndex, int packetIndex, GetPacketGranuleCount getPacketGranuleCount);

        /// <summary>
        /// Gets the total number of granule available in the stream.
        /// </summary>
        long GetGranuleCount();

        /// <summary>
        /// Optional hook, invoked only when a <see cref="GranuleDiscrepancy"/>'s Diff is positive.
        /// A non-null result means the codec accounts for the discrepancy and the container seeks to
        /// the returned packet/granule; a null result (or unset hook) means the container treats it as
        /// a genuine timeline gap.  Mirrors the set-once new-stream callback idiom.
        /// </summary>
        Func<GranuleDiscrepancy, GranuleDiscrepancyResolution?> GranuleDiscrepancyHandler { get; set; }
    }
}

using NVorbis.Contracts;
using System;
using System.IO;
using System.Text;

namespace NVorbis
{
    /// <summary>
    /// Implements a stream decoder for Vorbis data.
    /// </summary>
    public sealed class StreamDecoder : IStreamDecoder
    {
        private Contracts.IPacketProvider _packetProvider;
        private readonly IFactory _factory;
        private readonly StreamStats _stats;

        private byte _channels;
        private int _sampleRate;
        private int _block0Size;
        private int _block1Size;
        private IMode[] _modes;
        private int _modeFieldBits;

        private string _vendor;
        private string[] _comments;
        private readonly Lazy<ITagData> _tags;

        private long _currentPosition;
        // Timeline normalization: every public position/seek/total-samples computation subtracts this so
        // callers always see position 0 as the first decodable sample (streams needn't start at granule 0).
        // Part of the public-position API contract, not a local detail — any new position member must apply it.
        // Resolved lazily: null until the first decoded packet exposing a granule (decode-path inversion) or
        // the first seek/total-frames query (EnsureGranuleOffset walk) sets it. Forward-only streams pin it to 0.
        private long? _granuleOffset;
        private bool _hasClipped;
        private bool _hasPosition;
        private bool _eosFound;

        private float[][] _nextPacketBuf;
        private float[][] _prevPacketBuf;
        private int _prevPacketStart;
        private int _prevPacketEnd;
        private int _prevPacketStop;

        /// <summary>
        /// Creates a new instance of <see cref="StreamDecoder"/>.
        /// </summary>
        /// <param name="packetProvider">A <see cref="Contracts.IPacketProvider"/> instance for the decoder to read from.</param>
        public StreamDecoder(Contracts.IPacketProvider packetProvider)
            : this(packetProvider, new Factory())
        {
        }

        internal StreamDecoder(Contracts.IPacketProvider packetProvider, IFactory factory)
        {
            _packetProvider = packetProvider ?? throw new ArgumentNullException(nameof(packetProvider));
            _factory = factory ?? throw new ArgumentNullException(nameof(factory));

            _stats = new StreamStats();

            _currentPosition = 0L;
            ClipSamples = true;

            var packet = _packetProvider.PeekNextPacket();
            if (!ProcessHeaderPackets(packet))
            {
                _packetProvider = null;
                packet.Reset();

                throw GetInvalidStreamException(packet);
            }

            // The stream's granule timeline needn't start at 0 (a stream cut or captured mid-timeline
            // starts later -- issue #35); all reported positions subtract _granuleOffset so the first
            // decodable sample is position 0.  Seekable streams resolve it lazily (EnsureGranuleOffset,
            // or inline during decode -- no ctor seek); forward-only streams can't walk back, so they pin
            // it to 0 as before.
            _granuleOffset = _packetProvider.CanSeek ? (long?)null : 0L;

            // The block sizes are loaded now, so hand the codec's granule-discrepancy policy to the
            // container.  A positive discrepancy equal to (block1 - block0)/4 is the libvorbis long-block
            // mis-count -- the seek target lands in the prior page's last packet.  Anything else is a
            // genuine timeline gap the container resolves generically (we return null).  This is the only
            // Vorbis knowledge that used to live in Ogg\PacketProvider.
            //
            // Snapshot the block sizes into locals (they are fixed once header processing has run) so the
            // closure captures only those two ints, NOT `this`.  Otherwise the container would hold a
            // back-reference to the decoder -- re-coupling the Ogg layer to its owner and anchoring the
            // decoder's lifetime to the provider's, the exact dependency this refactor removes.
            var block0 = _block0Size;
            var block1 = _block1Size;
            _packetProvider.GranuleDiscrepancyHandler = d =>
                d.Diff == (block1 - block0) / 4 && d.TargetGranule <= d.CalculatedEndGranule
                    ? new GranuleDiscrepancyResolution(-1, d.CalculatedEndGranule - d.PreviousPageLastPacketLength)
                    : (GranuleDiscrepancyResolution?)null;

            _tags = new Lazy<ITagData>(() => new TagData(_vendor, _comments));
        }

        private static Exception GetInvalidStreamException(IPacket packet)
        {
            try
            {
                // let's give our caller some helpful hints about what they've encountered...
                var header = packet.ReadBits(64);
                if (header == 0x646165487375704ful)
                {
                    return new ArgumentException("Found OPUS bitstream.");
                }
                else if ((header & 0xFF) == 0x7F)
                {
                    return new ArgumentException("Found FLAC bitstream.");
                }
                else if (header == 0x2020207865657053ul)
                {
                    return new ArgumentException("Found Speex bitstream.");
                }
                else if (header == 0x0064616568736966ul)
                {
                    // ugh...  we need to add support for this in the container reader
                    return new ArgumentException("Found Skeleton metadata bitstream.");
                }
                else if ((header & 0xFFFFFFFFFFFF00ul) == 0x61726f65687400ul)
                {
                    return new ArgumentException("Found Theora bitstream.");
                }
                return new ArgumentException("Could not find Vorbis data to decode.");
            }
            finally
            {
                packet.Reset();
            }
        }

        #region Init

        private bool ProcessHeaderPackets(IPacket packet)
        {
            if (!ProcessHeaderPacket(packet, LoadStreamHeader, _ => _packetProvider.GetNextPacket().Done()))
            {
                return false;
            }

            if (!ProcessHeaderPacket(_packetProvider.GetNextPacket(), LoadComments, pkt => pkt.Done()))
            {
                return false;
            }

            if (!ProcessHeaderPacket(_packetProvider.GetNextPacket(), LoadBooks, pkt => pkt.Done()))
            {
                return false;
            }

            ResetDecoder(); // also clears _currentPosition
            return true;
        }

        private static bool ProcessHeaderPacket(IPacket packet, Func<IPacket, bool> processAction, Action<IPacket> doneAction)
        {
            if (packet != null)
            {
                try
                {
                    return processAction(packet);
                }
                finally
                {
                    doneAction(packet);
                }
            }
            return false;
        }

        static private readonly byte[] PacketSignatureStream = { 0x01, 0x76, 0x6f, 0x72, 0x62, 0x69, 0x73, 0x00, 0x00, 0x00, 0x00 };
        static private readonly byte[] PacketSignatureComments = { 0x03, 0x76, 0x6f, 0x72, 0x62, 0x69, 0x73 };
        static private readonly byte[] PacketSignatureBooks = { 0x05, 0x76, 0x6f, 0x72, 0x62, 0x69, 0x73 };

        static private bool ValidateHeader(IPacket packet, byte[] expected)
        {
            for (var i = 0; i < expected.Length; i++)
            {
                if (expected[i] != packet.ReadBits(8))
                {
                    return false;
                }
            }
            return true;
        }

        static private string ReadString(IPacket packet)
        {
            var len = (int)packet.ReadBits(32);

            if(len == 0)
            {
                return string.Empty;
            }
            
            var buf = new byte[len];
            var cnt = packet.Read(buf, 0, len);
            if (cnt < len)
            {
                throw new InvalidDataException("Could not read full string!");
            }
            return Encoding.UTF8.GetString(buf);
        }

        private bool LoadStreamHeader(IPacket packet)
        {
            if (!ValidateHeader(packet, PacketSignatureStream))
            {
                return false;
            }

            _channels = (byte)packet.ReadBits(8);
            _sampleRate = (int)packet.ReadBits(32);
            UpperBitrate = (int)packet.ReadBits(32);
            NominalBitrate = (int)packet.ReadBits(32);
            LowerBitrate = (int)packet.ReadBits(32);

            _block0Size = 1 << (int)packet.ReadBits(4);
            _block1Size = 1 << (int)packet.ReadBits(4);

            // Vorbis I spec §4.2.2: block sizes must be between 64 and 8192 with
            // blocksize[0] <= blocksize[1]; the stream is undecodable otherwise.
            // Mdct also relies on this range.
            if (_block0Size < 64 || _block1Size < _block0Size || _block1Size > 8192)
            {
                return false;
            }

            if (NominalBitrate == 0 && UpperBitrate > 0 && LowerBitrate > 0)
            {
                NominalBitrate = (UpperBitrate + LowerBitrate) / 2;
            }

            _stats.SetSampleRate(_sampleRate);
            _stats.AddPacket(-1, packet.BitsRead, packet.BitsRemaining, packet.ContainerOverheadBits);

            return true;
        }

        private bool LoadComments(IPacket packet)
        {
            if (!ValidateHeader(packet, PacketSignatureComments))
            {
                return false;
            }

            _vendor = ReadString(packet);

            _comments = new string[packet.ReadBits(32)];
            for (var i = 0; i < _comments.Length; i++)
            {
                _comments[i] = ReadString(packet);
            }

            _stats.AddPacket(-1, packet.BitsRead, packet.BitsRemaining, packet.ContainerOverheadBits);

            return true;
        }

        private bool LoadBooks(IPacket packet)
        {
            if (!ValidateHeader(packet, PacketSignatureBooks))
            {
                return false;
            }

            var mdct = _factory.CreateMdct();
            var huffman = _factory.CreateHuffman();

            // read the books
            var books = new ICodebook[packet.ReadBits(8) + 1];
            for (var i = 0; i < books.Length; i++)
            {
                books[i] = _factory.CreateCodebook();
                books[i].Init(packet, huffman);
            }

            // Vorbis never used this feature, so we just skip the appropriate number of bits
            var times = (int)packet.ReadBits(6) + 1;
            for (var i = 0; i < times; i++) packet.SkipBits(16);

            // read the floors
            var floors = new IFloor[packet.ReadBits(6) + 1];
            for (var i = 0; i < floors.Length; i++)
            {
                floors[i] = _factory.CreateFloor(packet);
                floors[i].Init(packet, _channels, _block0Size, _block1Size, books);
            }

            // read the residues
            var residues = new IResidue[packet.ReadBits(6) + 1];
            for (var i = 0; i < residues.Length; i++)
            {
                residues[i] = _factory.CreateResidue(packet);
                residues[i].Init(packet, _channels, books);
            }

            // read the mappings
            var mappings = new IMapping[packet.ReadBits(6) + 1];
            for (var i = 0; i < mappings.Length; i++)
            {
                mappings[i] = _factory.CreateMapping(packet);
                mappings[i].Init(packet, _channels, floors, residues, mdct);
            }

            // read the modes
            _modes = new IMode[packet.ReadBits(6) + 1];
            for (var i = 0; i < _modes.Length; i++)
            {
                _modes[i] = _factory.CreateMode();
                _modes[i].Init(packet, _channels, _block0Size, _block1Size, mappings);
            }

            // verify the closing bit
            if (!packet.ReadBit()) throw new InvalidDataException("Book packet did not end on correct bit!");

            // save off the number of bits to read to determine packet mode
            _modeFieldBits = Utils.ilog(_modes.Length - 1);

            _stats.AddPacket(-1, packet.BitsRead, packet.BitsRemaining, packet.ContainerOverheadBits);

            return true;
        }

        #endregion

        #region State Change

        private void ResetDecoder()
        {
            _prevPacketBuf = null;
            _prevPacketStart = 0;
            _prevPacketEnd = 0;
            _prevPacketStop = 0;
            _nextPacketBuf = null;
            _eosFound = false;
            _hasClipped = false;
            _hasPosition = false;
            // Clear the stale output position.  SeekTo() calls ResetDecoder() before reading its
            // pre-roll/seek packets and only assigns _currentPosition afterward.  ReadNextPacket's
            // end-of-stream valid-length backoff (see below) uses _currentPosition; if it still held
            // the position left over from a previous decode, the backoff would compute a bogus
            // negative valid length on a near-end re-seek -- returning zero samples (and, before the
            // Read() guard, spinning forever).  Every caller sets _currentPosition right before or
            // right after this reset, so clearing it here is safe.
            _currentPosition = 0;
        }

        #endregion

        #region Decoding

        /// <summary>
        /// Reads samples into the specified buffer.
        /// </summary>
        /// <param name="buffer">The buffer to read the samples into.</param>
        /// <returns>The number of samples read into the buffer.</returns>
        /// <remarks>The data populated into <paramref name="buffer"/> is interleaved by channel in normal PCM fashion: Left, Right, Left, Right, Left, Right</remarks>
        // No null-check on buffer: Span<float> is a struct and can't be null, so a check would be dead code
        // that misleads readers into thinking null is accepted. Don't re-add one when porting float[] patterns.
        public int Read(Span<float> buffer)
        {
            if (_packetProvider == null) throw new ObjectDisposedException(nameof(StreamDecoder));

            // if the caller didn't ask for any data, bail early
            if (buffer.IsEmpty)
            {
                return 0;
            }

            int count = 0;
            while (buffer.Length >= _channels)
            {
                // If we don't have any more valid data in the current packet, read in the next packet.
                // Use ">=" rather than "==": a seek near the end of the stream can leave the decode
                // state with _prevPacketEnd < _prevPacketStart (a negative valid length).  With "=="
                // that state would never re-enter this block to refill, yet copyLen below would be
                // non-positive, so neither branch makes progress and Read() spins forever (issue #40).
                // Treating "no valid samples available" (start >= end) the same as "exhausted" routes
                // the degenerate state into the EOS/refill handling and the loop terminates.
                if (_prevPacketStart >= _prevPacketEnd)
                {
                    if (_eosFound)
                    {
                        _nextPacketBuf = null;
                        _prevPacketBuf = null;

                        // no more samples, so just return
                        break;
                    }

                    if (!ReadNextPacket(count / _channels, out var framePosition))
                    {
                        // Drain the current packet (the windowing will fade it out). Left
                        // unclamped, this can emit past the stream's stated end when EOS wasn't
                        // flagged during decode (HasAllPages was still false, so the normal EOS
                        // valid-length backoff in ReadNextPacket never ran) -- making the total
                        // emitted length depend on whether TotalFrames was queried first. Clamp
                        // the drain to what's actually left.
                        //
                        // Only clamp once we're truly at EOS (_eosFound).  ReadNextPacket also
                        // returns false for a *corrupt mid-stream packet* (DecodeNextPacket returns
                        // null on a lead-1 bit or a failed mode.Decode) with EOS not set; there we
                        // must NOT touch TotalFrames, because with HasAllPages still false it would
                        // force GetPage(int.MaxValue) -- a full read to EOF, buffering the rest of
                        // the stream on the first glitch.  At genuine EOS, GetNextPacket() has
                        // returned null so _eosFound is set and HasAllPages is already true, making
                        // GetGranuleCount() (via TotalFrames) cheap with no extra I/O.
                        long drainSpan = _prevPacketStop - _prevPacketStart;
                        if (_packetProvider.CanSeek && _eosFound)
                        {
                            var allowed = TotalFrames - (_currentPosition + count / _channels);
                            drainSpan = Math.Min(drainSpan, Math.Max(0, allowed));
                        }
                        _prevPacketEnd = _prevPacketStart + (int)drainSpan;
                    }

                    // If we need to pick up a position, and the packet had one, apply it now.
                    // _granuleOffset translates the stream's timeline (which doesn't necessarily
                    // start at zero -- issue #35) to the 0-based positions we report.
                    if (framePosition.HasValue && !_hasPosition)
                    {
                        _hasPosition = true;
                        // Decode-first: if we reached audio without a prior seek/total-frames query, the
                        // offset is still unresolved.  Invert the position math for free -- solve for the
                        // offset that puts this first packet at position 0 -- instead of a separate walk.
                        if (_granuleOffset == null)
                        {
                            _granuleOffset = Math.Max(0, framePosition.Value - _currentPosition - (_prevPacketEnd - _prevPacketStart) - count / _channels);
                        }
                        _currentPosition = framePosition.Value - _granuleOffset.Value - (_prevPacketEnd - _prevPacketStart) - count / _channels;
                    }
                }

                // we read out the valid samples from the previous packet
                var copyLen = Math.Min(buffer.Length / _channels, _prevPacketEnd - _prevPacketStart) * _channels;
                if (copyLen > 0)
                {
                    int written;
                    if (ClipSamples)
                    {
                        written = ClippingCopyBuffer(buffer.Slice(0, copyLen));
                    }
                    else
                    {
                        written = CopyBuffer(buffer.Slice(0, copyLen));
                    }
                    count += written;
                    buffer = buffer.Slice(written);
                }
            }

            // update the position
            _currentPosition += count / _channels;

            // return count of floats written
            return count;
        }

        /// <summary>
        /// Reads samples into the specified buffer.
        /// </summary>
        /// <param name="buffer">The buffer to read the samples into.</param>
        /// <param name="offset">The index to start reading samples into the buffer.</param>
        /// <param name="count">The number of samples that should be read into the buffer.  Must be a multiple of <see cref="Channels"/>.</param>
        /// <returns>The number of samples read into the buffer.</returns>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when the buffer is too small or <paramref name="offset"/> is less than zero.</exception>
        /// <remarks>The data populated into <paramref name="buffer"/> is interleaved by channel in normal PCM fashion: Left, Right, Left, Right, Left, Right</remarks>
        [Obsolete("Use Read(Span<float>) instead.")]
        public int Read(Span<float> buffer, int offset, int count)
        {
            if (offset < 0 || offset + count > buffer.Length) throw new ArgumentOutOfRangeException(nameof(offset));
            if (count % _channels != 0) throw new ArgumentOutOfRangeException(nameof(count), "Must be a multiple of Channels!");
            return Read(buffer.Slice(offset, count));
        }

        private int ClippingCopyBuffer(Span<float> target)
        {
            var idx = 0;
            while (idx < target.Length)
            {
                for (var ch = 0; ch < _channels; ch++)
                {
                    target[idx++] = Utils.ClipValue(_prevPacketBuf[ch][_prevPacketStart], ref _hasClipped);
                }
                ++_prevPacketStart;
            }
            return idx;
        }

        private int CopyBuffer(Span<float> target)
        {
            var idx = 0;
            while (idx < target.Length)
            {
                for (var ch = 0; ch < _channels; ch++)
                {
                    target[idx++] = _prevPacketBuf[ch][_prevPacketStart];
                }
                ++_prevPacketStart;
            }
            return idx;
        }

        private bool ReadNextPacket(int bufferedSamples, out long? framePosition)
        {
            // decode the next packet now so we can start overlapping with it
            var curPacket = DecodeNextPacket(out var startIndex, out var validLen, out var totalLen, out var isEndOfStream, out framePosition, out var bitsRead, out var bitsRemaining, out var containerOverheadBits);
            _eosFound |= isEndOfStream;
            if (curPacket == null)
            {
                _stats.AddPacket(0, bitsRead, bitsRemaining, containerOverheadBits);
                return false;
            }

            // if we get a max sample position, back off our valid length to match
            if (framePosition.HasValue && isEndOfStream)
            {
                var actualEnd = _currentPosition + bufferedSamples + validLen - startIndex;
                // When EOS lands on the very first packet exposing a granule (a single-page stream), this
                // backoff runs before the Read-path position pickup, so the offset may still be null.
                // Resolve it here first, self-consistently (offset = granule - actualEnd), which makes diff
                // 0 -- correct, since a start-decoded stream never overruns its own end.
                if (_granuleOffset == null)
                {
                    _granuleOffset = Math.Max(0, framePosition.Value - actualEnd);
                }
                var diff = (int)(framePosition.Value - _granuleOffset.Value - actualEnd);
                if (diff < 0)
                {
                    validLen += diff;
                }
            }

            // start overlapping (if we don't have an previous packet data, just loop and the previous packet logic will handle things appropriately)
            if (_prevPacketEnd > 0)
            {
                // overlap the first samples in the packet with the previous packet, then loop
                OverlapBuffers(_prevPacketBuf, curPacket, _prevPacketStart, _prevPacketStop, startIndex, _channels);
                _prevPacketStart = startIndex;
            }
            else if (_prevPacketBuf == null)
            {
                // first packet, so it doesn't have any good data before the valid length
                _prevPacketStart = validLen;
            }

            // update stats
            _stats.AddPacket(validLen - _prevPacketStart, bitsRead, bitsRemaining, containerOverheadBits);

            // keep the old buffer so the GC doesn't have to reallocate every packet
            _nextPacketBuf = _prevPacketBuf;

            // save off our current packet's data for the next pass
            _prevPacketEnd = validLen;
            _prevPacketStop = totalLen;
            _prevPacketBuf = curPacket;
            return true;
        }

        private float[][] DecodeNextPacket(out int packetStartindex, out int packetValidLength, out int packetTotalLength, out bool isEndOfStream, out long? framePosition, out int bitsRead, out int bitsRemaining, out int containerOverheadBits)
        {
            // initialize the outputs up front so the bad/short/non-audio packet paths can report real
            // bit counts to the stats without being clobbered by a trailing reset block
            packetStartindex = 0;
            packetValidLength = 0;
            packetTotalLength = 0;
            isEndOfStream = false;
            framePosition = null;
            bitsRead = 0;
            bitsRemaining = 0;
            containerOverheadBits = 0;

            IPacket packet = null;
            try
            {
                if ((packet = _packetProvider.GetNextPacket()) == null)
                {
                    // no packet? we're at the end of the stream
                    isEndOfStream = true;
                }
                else
                {
                    // if the packet is flagged as the end of the stream, we can safely mark _eosFound
                    isEndOfStream = packet.IsEndOfStream;

                    // resync... that means we've probably lost some data; pick up a new position
                    if (packet.IsResync)
                    {
                        _hasPosition = false;
                    }

                    // grab the container overhead now, since the read won't affect it
                    containerOverheadBits = packet.ContainerOverheadBits;

                    // make sure the packet starts with a 0 bit as per the spec
                    if (packet.ReadBit())
                    {
                        bitsRemaining = packet.BitsRemaining + 1;
                    }
                    else
                    {
                        // if we get here, we should have a good packet; decode it and add it to the buffer
                        var mode = _modes[(int)packet.ReadBits(_modeFieldBits)];
                        if (_nextPacketBuf == null)
                        {
                            _nextPacketBuf = new float[_channels][];
                            for (var i = 0; i < _channels; i++)
                            {
                                _nextPacketBuf[i] = new float[_block1Size];
                            }
                        }
                        if (mode.Decode(packet, _nextPacketBuf, out packetStartindex, out packetValidLength, out packetTotalLength))
                        {
                            // per the spec, do not decode more samples than the last granulePosition
                            framePosition = packet.GranulePosition;
                            bitsRead = packet.BitsRead;
                            bitsRemaining = packet.BitsRemaining;
                            return _nextPacketBuf;
                        }
                        bitsRemaining = packet.BitsRead + packet.BitsRemaining;
                    }
                }
                return null;
            }
            finally
            {
                packet?.Done();
            }
        }

        private static void OverlapBuffers(float[][] previous, float[][] next, int prevStart, int prevLen, int nextStart, int channels)
        {
            for (; prevStart < prevLen; prevStart++, nextStart++)
            {
                for (var c = 0; c < channels; c++)
                {
                    next[c][nextStart] += previous[c][prevStart];
                }
            }
        }

        #endregion

        #region Seeking

        /// <summary>
        /// Seeks the stream by the specified duration.
        /// </summary>
        /// <param name="timePosition">The relative time to seek to.</param>
        /// <param name="seekOrigin">The reference point used to obtain the new position.</param>
        public void SeekTo(TimeSpan timePosition, SeekOrigin seekOrigin = SeekOrigin.Begin)
        {
            SeekTo((long)(SampleRate * timePosition.TotalSeconds), seekOrigin);
        }

        /// <summary>
        /// Seeks the stream by the specified sample count.
        /// </summary>
        /// <param name="framePosition">The relative frame position (samples per channel) to seek to.</param>
        /// <param name="seekOrigin">The reference point used to obtain the new position.</param>
        public void SeekTo(long framePosition, SeekOrigin seekOrigin = SeekOrigin.Begin)
        {
            if (_packetProvider == null) throw new ObjectDisposedException(nameof(StreamDecoder));
            if (!_packetProvider.CanSeek) throw new InvalidOperationException("Seek is not supported by the Contracts.IPacketProvider instance.");

            switch (seekOrigin)
            {
                case SeekOrigin.Begin:
                    // no-op
                    break;
                case SeekOrigin.Current:
                    framePosition = FramePosition + framePosition;
                    break;
                case SeekOrigin.End:
                    framePosition = TotalFrames - framePosition;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(seekOrigin));
            }

            if (framePosition < 0) throw new ArgumentOutOfRangeException(nameof(framePosition));

            // clear out old data
            ResetDecoder();
            _hasPosition = true;

            // Resolve the timeline offset up front (cheap first-data-page walk if not already known; a
            // no-op once set), so nothing below observes a null offset and no decode-from-0 is needed.
            var granuleOffset = EnsureGranuleOffset();

            long pos = 0;
            int rollForward = 0;
            var target = framePosition + granuleOffset;
            try
            {
                // Seek to the packet whose granule range contains framePosition, pre-rolling
                // one packet back so the MDCT overlap is valid.  PacketProvider.SeekTo clamps
                // to the first audio packet when framePosition falls on the first data page
                // (covers position 0 and the first ~block_size samples generically).
                // _granuleOffset translates our 0-based position onto the stream's timeline.
                pos = _packetProvider.SeekTo(target, 1, GetPacketGranules);
                rollForward = (int)(target - pos);
            }
            catch (ArgumentOutOfRangeException)
            {
                // The provider rejected the seek.  Two cases look alike here but aren't:
                //   * the target is genuinely past the end -> stop, that's correct;
                //   * the target is a valid interior position, but the one-packet pre-roll
                //     couldn't be walked because it crosses a resync/continuation boundary on a
                //     damaged or spliced stream -> keep playing.  Retry without the pre-roll so
                //     decode resumes at the target (we lose only the overlap priming for that
                //     first packet -- a tiny transient, not the rest of the stream).
                // Only if that retry also fails do we treat the seek as reaching the end.
                var recovered = false;
                if (target < _packetProvider.GetGranuleCount())
                {
                    try
                    {
                        pos = _packetProvider.SeekTo(target, 0, GetPacketGranules);
                        rollForward = (int)(target - pos);
                        recovered = true;
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        // fall through to the end-of-stream handling below
                    }
                }

                if (!recovered)
                {
                    // the requested position is past the end of the stream (or unrecoverable)
                    _currentPosition = _packetProvider.GetGranuleCount() - granuleOffset;
                    _prevPacketStart = _prevPacketEnd = 0;
                    _eosFound = true;
                    return;
                }
            }

            if (rollForward < 0)
            {
                // The target falls in a granule hole -- a gap in the stream's timeline, e.g. a
                // spliced stream (issue #39) -- so the provider gave us the first packet after
                // the hole.  Snap forward to the first sample that actually exists.
                framePosition = pos - granuleOffset;
                rollForward = 0;
            }

            // read the pre-roll packet
            if (!ReadNextPacket(0, out _))
            {
                // we'll use this to force ReadSamples to fail to read
                _eosFound = true;
                if (_packetProvider.GetGranuleCount() - granuleOffset != framePosition)
                {
                    throw new InvalidOperationException("Could not read pre-roll packet!  Try seeking again prior to reading more samples.");
                }
                _prevPacketStart = _prevPacketStop;
                _currentPosition = framePosition;
                return;
            }

            // read the actual packet
            if (!ReadNextPacket(0, out _))
            {
                ResetDecoder();
                // we'll use this to force ReadSamples to fail to read
                _eosFound = true;
                throw new InvalidOperationException("Could not read seek packet!  Try seeking again prior to reading more samples.");
            }

            // adjust our indexes to match what we want
            while (_prevPacketStart + rollForward > _prevPacketEnd && !_eosFound)
            {
                var size = _prevPacketEnd - _prevPacketStart;
                rollForward -= size;
                if (!ReadNextPacket(0, out _))
                {
                    _prevPacketStart = _prevPacketEnd;
                    rollForward = 0;
                    break;
                }
            }

            _prevPacketStart += rollForward;
            _currentPosition = framePosition;
        }

        private long EnsureGranuleOffset()
        {
            // Resolve the stream's start granule (issue #35) without decoding from position 0.  Only
            // reachable when the provider can seek (forward-only pins the offset to 0 in the ctor); the
            // decode path resolves it inline otherwise.  PacketProvider.SeekTo(0, 0, ...) returns the raw
            // packet-start granule of the first audio packet and repositions there; clamp >= 0 (Vorbis has
            // no formal begin-trim).  Cached, so this walk runs at most once.
            if (_granuleOffset == null)
            {
                try
                {
                    _granuleOffset = Math.Max(0, _packetProvider.SeekTo(0, 0, GetPacketGranules));
                }
                catch (ArgumentOutOfRangeException)
                {
                    // no audio pages to locate; nothing to normalize (matches the old ctor seek)
                    _granuleOffset = 0L;
                }
                catch (System.IO.InvalidDataException)
                {
                    // The first data page is damaged/inconsistent (e.g. an unresolvable continuation, so the
                    // seek probe can't walk it).  0.10.5 opened such streams and surfaced/tolerated the
                    // problem later at read time; stay lenient here too and pin the offset to 0 rather than
                    // failing the seek/total-frames query (rc2 tolerated the same case at ctor time).
                    _granuleOffset = 0L;
                }
            }
            return _granuleOffset.Value;
        }

        private int GetPacketGranules(IPacket curPacket)
        {
            // if it's a resync, there's not any audio data to return
            if (curPacket.IsResync) return 0;

            // if it's not an audio packet, there's no audio data (seems obvious, though...)
            if (curPacket.ReadBit()) return 0;

            // OK, let's ask the appropriate mode how long this packet actually is

            // first we need to know which mode...
            var modeIdx = (int)curPacket.ReadBits(_modeFieldBits);

            // if we got an invalid mode value, we can't decode any audio data anyway...
            if (modeIdx < 0 || modeIdx >= _modes.Length) return 0;

            return _modes[modeIdx].GetPacketSampleCount(curPacket);
        }

        #endregion

        /// <summary>
        /// Cleans up this instance.
        /// </summary>
        public void Dispose()
        {
            (_packetProvider as IDisposable)?.Dispose();
            _packetProvider = null;
        }

        #region Properties

        /// <summary>
        /// Gets the number of channels in the stream.
        /// </summary>
        public int Channels => _channels;

        /// <summary>
        /// Gets the sample rate of the stream.
        /// </summary>
        public int SampleRate => _sampleRate;

        /// <summary>
        /// Gets the upper bitrate limit for the stream, if specified.
        /// </summary>
        public int UpperBitrate { get; private set; }

        /// <summary>
        /// Gets the nominal bitrate of the stream, if specified.  May be calculated from <see cref="LowerBitrate"/> and <see cref="UpperBitrate"/>.
        /// </summary>
        public int NominalBitrate { get; private set; }

        /// <summary>
        /// Gets the lower bitrate limit for the stream, if specified.
        /// </summary>
        public int LowerBitrate { get; private set; }

        /// <summary>
        /// Gets the tag data from the stream's header.
        /// </summary>
        public ITagData Tags => _tags.Value;

        /// <summary>
        /// Gets the total duration of the decoded stream.
        /// </summary>
        // double, not float: TimeSpan.FromSeconds has no float overload (BCL constraint, not a hot path).
        public TimeSpan TotalTime => TimeSpan.FromSeconds((double)TotalFrames / _sampleRate);

        /// <summary>
        /// Gets the total number of frames (samples per channel) in the decoded stream.
        /// </summary>
        public long TotalFrames
        {
            get
            {
                if (_packetProvider == null) throw new ObjectDisposedException(nameof(StreamDecoder));
                // EnsureGranuleOffset is a no-op once resolved (and pinned to 0 for forward-only in the ctor).
                return _packetProvider.GetGranuleCount() - EnsureGranuleOffset();
            }
        }

        /// <inheritdoc/>
        [Obsolete("Renamed to " + nameof(TotalFrames) + " to disambiguate frames from interleaved samples.")]
        public long TotalSamples => TotalFrames;

        /// <summary>
        /// Gets or sets the current time position of the stream.
        /// </summary>
        public TimeSpan TimePosition
        {
            // double is BCL-forced here (TimeSpan.FromSeconds), same as TotalTime.
            get => TimeSpan.FromSeconds((double)_currentPosition / _sampleRate);
            set => SeekTo(value);
        }

        /// <summary>
        /// Gets or sets the current frame position (samples per channel) of the stream.
        /// </summary>
        public long FramePosition
        {
            get => _currentPosition;
            set => SeekTo(value);
        }

        /// <inheritdoc/>
        [Obsolete("Renamed to " + nameof(FramePosition) + " to disambiguate frames from interleaved samples.")]
        public long SamplePosition
        {
            get => FramePosition;
            set => FramePosition = value;
        }

        /// <summary>
        /// Gets or sets whether to clip samples returned by <see cref="Read(Span&lt;float&gt;, int, int)"/>.
        /// </summary>
        public bool ClipSamples { get; set; }

        /// <summary>
        /// Gets whether <see cref="Read(Span&lt;float&gt;, int, int)"/> has returned any clipped samples.
        /// </summary>
        public bool HasClipped => _hasClipped;

        /// <summary>
        /// Gets whether the decoder has reached the end of the stream.
        /// </summary>
        public bool IsEndOfStream => _eosFound && _prevPacketBuf == null;

        /// <summary>
        /// Gets the <see cref="IStreamStats"/> instance for this stream.
        /// </summary>
        public IStreamStats Stats => _stats;

        #endregion
    }
}

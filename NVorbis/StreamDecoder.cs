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
        // Resolved once in the constructor: for seekable streams this is the first audio packet's start granule
        // (peeked with no cursor move, no decode), clamped >= 0 -- the codec's begin-of-stream normalization of
        // the raw start granule the container reports; forward-only streams pin it to 0.
        private long _granuleOffset;
        // The first audio packet's position, captured from the provider cursor right after the header packets
        // are consumed.  Drives begin-of-stream seeks explicitly instead of the container inferring where
        // audio begins.  Only meaningful for seekable streams.
        private int _firstAudioPage;
        private int _firstAudioPacket;
        private bool _hasClipped;
        private bool _hasPosition;
        private bool _eosFound;
        // Raw granule of the last page-completing packet we've decoded.  Used only to bound the end-of-stream
        // drain for forward-only streams, which can't query the container for the stream length (GetGranuleCount
        // throws).  Monotonic stream fact, so it survives seeks/resets; null until the first granule is seen.
        private long? _lastPageGranule;

        private float[][] _nextPacketBuf;
        private float[][] _prevPacketBuf;

        // The two packet buffers, allocated once when the block sizes are known and handed out by
        // GetFreePacketBuffer(). ResetDecoder() drops the two references (several of them are load-bearing
        // state, see IsEndOfStream) but never the arrays, so a seek does not throw away 2 * channels *
        // block1Size floats for the next decode to reallocate.
        private float[][] _packetBufA;
        private float[][] _packetBufB;

        // Cached so a seek doesn't allocate a method-group delegate for the granule-count callback.
        private readonly GetPacketGranuleCount _getPacketGranules;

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
            _getPacketGranules = GetPacketGranules;

            _currentPosition = 0L;
            ClipSamples = true;

            var packet = _packetProvider.PeekNextPacket();
            if (!ProcessHeaderPackets(packet))
            {
                _packetProvider = null;
                packet.Reset();

                throw GetInvalidStreamException(packet);
            }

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

            // Header processing consumed exactly the header packets, so the provider cursor now sits on the
            // first audio packet.  Capture its position: this is the codec-driven begin-of-stream anchor for
            // seeks, and peeking its start granule (no cursor move, no decode) resolves the timeline offset
            // once, up front -- the stream's granule timeline needn't start at 0 (issue #35), so reported
            // positions subtract _granuleOffset.  Forward-only streams can't peek back, so they pin it to 0.
            if (_packetProvider.CanSeek)
            {
                _firstAudioPage = _packetProvider.CurrentPage;
                _firstAudioPacket = _packetProvider.CurrentPacket;
                // Declare the begin-of-stream anchor to the container explicitly.  The provider never guesses
                // where audio begins; a granule-based seek that reaches the first data page requires this and
                // throws otherwise.  Must precede the PeekTo below (and any later SeekTo(0)).
                _packetProvider.SetContentStart(_firstAudioPage, _firstAudioPacket);
                try
                {
                    // Clamp >= 0: block-size accounting across the first packet boundary can make the raw
                    // start slightly negative, but Vorbis has no begin-trim, so the stream begins at 0.
                    _granuleOffset = Math.Max(0, _packetProvider.PeekTo(_firstAudioPage, _firstAudioPacket, _getPacketGranules));
                }
                catch (ArgumentOutOfRangeException)
                {
                    // no audio pages to locate; nothing to normalize
                    _granuleOffset = 0L;
                }
                catch (System.IO.InvalidDataException)
                {
                    // The first data page is damaged/inconsistent (e.g. an unresolvable continuation).  0.10.5
                    // opened such streams and tolerated the problem later at read time; stay lenient and pin
                    // the offset to 0 rather than failing construction.
                    _granuleOffset = 0L;
                }
            }
            else
            {
                _granuleOffset = 0L;
            }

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

            // Bound the buffer by the bits actually left BEFORE allocating: the length is 32 stream bits,
            // so an unbounded check-after-allocate lets a 4-byte header ask for 256 MB (and the read that
            // detects the shortfall happens too late to un-allocate it).
            if (len < 0 || len > packet.BitsRemaining / 8)
            {
                throw new InvalidDataException("String length exceeds packet!");
            }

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

            // The spec allows 1..255 channels; zero divides by zero in Read (count / _channels) and a
            // zero sample rate makes TotalTime TimeSpan(Infinity). Reject at the header, where the caller
            // gets the documented ArgumentException, not a DivideByZeroException from Read.
            if (_channels < 1 || _sampleRate < 1)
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

            // Each comment costs at least its own 32-bit length field, so the count cannot exceed the
            // bits left divided by 32. Same reason as ReadString: bound before allocating.
            var commentCount = (int)packet.ReadBits(32);
            if (commentCount < 0 || commentCount > packet.BitsRemaining / 32)
            {
                throw new InvalidDataException("Comment count exceeds packet!");
            }

            _comments = new string[commentCount];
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

            // Both block sizes are known now, so the two packet buffers exist before the first packet is
            // decoded: the decode ping-pongs between them and a seek reuses them (see ResetDecoder).
            _packetBufA = CreatePacketBuffer();
            _packetBufB = CreatePacketBuffer();

            _stats.AddPacket(-1, packet.BitsRead, packet.BitsRemaining, packet.ContainerOverheadBits);

            return true;
        }

        private float[][] CreatePacketBuffer()
        {
            var buf = new float[_channels][];
            for (var i = 0; i < _channels; i++)
            {
                buf[i] = new float[_block1Size];
            }
            return buf;
        }

        // Whichever buffer isn't holding the previous packet's data (the decode overlap-adds the previous
        // packet into the one being decoded, so the two must never alias).
        private float[][] GetFreePacketBuffer()
        {
            return ReferenceEquals(_prevPacketBuf, _packetBufA) ? _packetBufB : _packetBufA;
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
                        // unclamped, this can emit past the stream's stated end (the last packet's
                        // total length includes the right-overlap tail that no next packet consumes),
                        // making the emitted length depend on whether TotalFrames was queried first.
                        // Clamp the drain so it stops at the stream's last page granule.
                        //
                        // Only clamp once we're truly at EOS (_eosFound): only then do we know where the
                        // stream ends.  ReadNextPacket also returns false for a *corrupt mid-stream packet*
                        // (DecodeNextPacket returns null on a lead-1 bit or a failed mode.Decode) with EOS
                        // not set; there we must NOT touch TotalFrames, because with HasAllPages still false
                        // it would force GetPage(int.MaxValue) -- a full read to EOF, buffering the rest of
                        // the stream on the first glitch.
                        //
                        // Seekable streams read the authoritative end from the container (GetGranuleCount via
                        // TotalFrames -- cheap here: at genuine EOS GetNextPacket() returned null so
                        // HasAllPages is already true, no extra I/O).  Forward-only streams can't query that
                        // at all, so they stop at the last page granule seen while decoding.
                        //
                        // Note _eosFound is also set when GetNextPacket() simply runs dry (a *truncated*
                        // stream with no EOS page -- see ReadNextPacket), so the clamp fires there too.  On a
                        // truncated stream the true end is undefined: the seekable path clamps to the
                        // container's last complete page, the forward-only path to the last granule it
                        // decoded, and those can differ by up to one block (forward-only keeps the extra
                        // already-decoded block).  That divergence is bounded and harmless on damaged input;
                        // on a clean-EOS stream the two agree exactly.
                        long drainSpan = _prevPacketStop - _prevPacketStart;
                        if (_eosFound)
                        {
                            long? endPosition = _packetProvider.CanSeek
                                ? TotalFrames
                                : (_lastPageGranule.HasValue ? _lastPageGranule.Value - _granuleOffset : (long?)null);
                            if (endPosition.HasValue)
                            {
                                var allowed = endPosition.Value - (_currentPosition + count / _channels);
                                drainSpan = Math.Min(drainSpan, Math.Max(0, allowed));
                            }
                        }
                        _prevPacketEnd = _prevPacketStart + (int)drainSpan;
                    }

                    // If we need to pick up a position, and the packet had one, apply it now.
                    // _granuleOffset (resolved once in the constructor) translates the stream's timeline
                    // (which doesn't necessarily start at zero -- issue #35) to the 0-based positions we report.
                    if (framePosition.HasValue && !_hasPosition)
                    {
                        _hasPosition = true;
                        _currentPosition = framePosition.Value - _granuleOffset - (_prevPacketEnd - _prevPacketStart) - count / _channels;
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

        private bool ReadNextPacket(int bufferedSamples, out long? framePosition, bool emitFirstPacket = false)
        {
            // decode the next packet now so we can start overlapping with it
            var curPacket = DecodeNextPacket(out var startIndex, out var validLen, out var totalLen, out var isEndOfStream, out framePosition, out var bitsRead, out var bitsRemaining, out var containerOverheadBits);
            // A page's last packet whose EOS flag the container could not set yet (the end-of-stream page came
            // after it and held no packet, or the stream just stops) is still the stream's last if nothing
            // follows. Find out now: the trim below must happen before its samples go out, and the drain clamp
            // can't take them back. Seekable only: the packet is decoded, so peeking just reads early the page
            // the next call reads anyway; on a forward-only stream it would wait for the next page to arrive.
            if (curPacket != null && framePosition.HasValue && !isEndOfStream && _packetProvider.CanSeek && _packetProvider.PeekNextPacket() == null)
            {
                isEndOfStream = true;
            }
            _eosFound |= isEndOfStream;
            // Remember the newest page-completing granule so a forward-only drain knows where the stream ends
            // (see the drain clamp in Read).  Granules are monotonic, so the latest is the furthest.
            if (framePosition.HasValue)
            {
                _lastPageGranule = framePosition.Value;
            }
            if (curPacket == null)
            {
                _stats.AddPacket(0, bitsRead, bitsRemaining, containerOverheadBits);
                return false;
            }

            // if we get a max sample position, back off our valid length to match
            if (framePosition.HasValue && isEndOfStream)
            {
                var actualEnd = _currentPosition + bufferedSamples + validLen - startIndex;
                var diff = (int)(framePosition.Value - _granuleOffset - actualEnd);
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
                // Normally the first packet after a reset is pure MDCT priming for the packet that follows
                // it, so it exposes no samples of its own (_prevPacketStart = validLen).  But a seek that
                // could not pre-roll -- the preceding packet is across a resync boundary and genuinely
                // unavailable -- makes the target itself the first packet, and dropping it would lose the
                // audio at the seek point.  emitFirstPacket instead starts at the packet's valid index so
                // its samples are emitted, accepting only the missing left overlap: the window tapers up
                // from startIndex, so this is a short fade-in transient, not a click.
                _prevPacketStart = emitFirstPacket ? startIndex : validLen;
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
                        var modeIdx = (int)packet.ReadBits(_modeFieldBits);
                        // Same rule as GetPacketGranules: _modeFieldBits = ilog(modes-1) can encode indices
                        // past the mode array (a stream with a non-power-of-two mode count), and an audio
                        // packet naming one is a bad packet, not an IndexOutOfRangeException out of Read().
                        if (modeIdx < 0 || modeIdx >= _modes.Length)
                        {
                            bitsRemaining = packet.BitsRead + packet.BitsRemaining;
                        }
                        else
                        {
                            var mode = _modes[modeIdx];
                            if (_nextPacketBuf == null)
                            {
                                _nextPacketBuf = GetFreePacketBuffer();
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

            // The timeline offset was resolved once in the constructor (issue #35); reported positions
            // subtract it, and target maps our 0-based frame back onto the stream's granule timeline.
            var granuleOffset = _granuleOffset;

            long pos = 0;
            int rollForward = 0;
            var preRolled = true;
            var target = framePosition + granuleOffset;

            if (framePosition == 0)
            {
                // Begin-of-stream is codec-driven: reposition straight to the first audio packet captured
                // after the header packets.  Its clamped start granule is already known (_granuleOffset), so
                // there's nothing to roll forward -- and no need to re-walk the page just to learn the granule.
                _packetProvider.SeekTo(_firstAudioPage, _firstAudioPacket);
                pos = _granuleOffset;
                rollForward = 0;
            }
            else
            try
            {
                // Seek to the packet whose granule range contains framePosition, pre-rolling one packet back
                // so the MDCT overlap is valid.  The provider anchors at the codec's first audio packet when
                // the target falls on the first data page.
                //
                // Clamp the returned start granule to >= 0: the container hands back the raw value, which
                // can be slightly negative at begin-of-stream (block-size accounting); flooring it to 0 is
                // Vorbis begin-of-stream normalization and must match _granuleOffset, or a seek to BOS rolls
                // forward by |raw| and skips the first samples (issue #35).
                pos = Math.Max(0, _packetProvider.SeekTo(target, 1, _getPacketGranules));
                rollForward = (int)(target - pos);
            }
            catch (ArgumentOutOfRangeException)
            {
                // The provider rejected the seek.  Two cases look alike here but aren't:
                //   * the target is genuinely past the end -> stop, that's correct;
                //   * the target is a valid interior position, but the one-packet pre-roll
                //     couldn't be walked because its previous packet is across a resync boundary on a
                //     damaged or spliced stream -> keep playing.  Pre-roll is a codec nicety the container
                //     applies mechanically; when it can't (a genuine discontinuity, so no valid previous
                //     packet exists to prime the overlap) the container throws and we retry without it,
                //     positioned AT the target.  The target is then decoded as the first packet and emitted
                //     with only a short fade-in transient (see preRolled/emitFirstPacket below), so we keep
                //     the target's audio and land on the requested frame -- not skip a block.
                // Only if that retry also fails do we treat the seek as reaching the end.
                // GetGranuleCount() forces a one-time full page scan when the stream length isn't known
                // yet, then caches it (HasAllPages).  Resolve it once for both the recovery guard and the
                // past-end fallback below rather than querying twice on this cold error path.
                var granuleCount = _packetProvider.GetGranuleCount();
                var recovered = false;
                if (target < granuleCount)
                {
                    try
                    {
                        pos = Math.Max(0, _packetProvider.SeekTo(target, 0, _getPacketGranules));
                        rollForward = (int)(target - pos);
                        preRolled = false;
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
                    _currentPosition = granuleCount - granuleOffset;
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

            // read the pre-roll packet (skipped when we recovered without pre-roll: there is no preceding
            // packet, so the target itself is the first packet and is read directly below)
            if (preRolled && !ReadNextPacket(0, out _))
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

            // read the actual (target) packet.  When there was no pre-roll, this is the first packet, so
            // emit its samples (with the fade-in transient) rather than treating it as pure priming; the
            // rollForward math below then lands us on the requested frame within it.
            //
            // Position the cursor at the frame the target packet's samples start at BEFORE reading it:
            // ReadNextPacket's end-of-stream trim compares the last page granule against
            // _currentPosition + validLen - startIndex, and with _currentPosition still zeroed by
            // ResetDecoder() that measure starts at the stream's begin, the over-run never shows up, and a
            // seek into the last packet returns up to a whole block of samples past TotalFrames (issue #84).
            _currentPosition = framePosition - rollForward;
            if (!ReadNextPacket(0, out _, emitFirstPacket: !preRolled))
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
                _currentPosition += size;
                // Consume the packet we just stepped over before reading the next one.  ReadNextPacket's
                // overlap-add folds prev[_prevPacketStart .. _prevPacketStop) into the new packet, and on the
                // Read() path _prevPacketStart has already been walked up to _prevPacketEnd by CopyBuffer, so
                // that range is exactly the packet's not-yet-emitted tail.  Left at the packet's startIndex
                // here, the already-emitted region is overlap-added a second time and every sample after the
                // roll-forward is corrupted while the reported position stays correct.
                _prevPacketStart = _prevPacketEnd;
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
        public TimeSpan TotalTime => FramesToTime(TotalFrames);

        // Not TimeSpan.FromSeconds: on .NET Framework it rounds to whole milliseconds; ticks keep full precision on
        // every runtime, matching what FromSeconds does on .NET Core 3.0+.
        private TimeSpan FramesToTime(long frames) => TimeSpan.FromTicks((long)((double)frames / _sampleRate * TimeSpan.TicksPerSecond));

        /// <summary>
        /// Gets the total number of frames (samples per channel) in the decoded stream.
        /// </summary>
        public long TotalFrames
        {
            get
            {
                if (_packetProvider == null) throw new ObjectDisposedException(nameof(StreamDecoder));
                // _granuleOffset was resolved once in the constructor (pinned to 0 for forward-only).
                return _packetProvider.GetGranuleCount() - _granuleOffset;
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
            get => FramesToTime(_currentPosition);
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

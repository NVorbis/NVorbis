using NVorbis.Contracts.Ogg;
using System;
using System.Collections.Generic;
using System.IO;

namespace NVorbis.Ogg
{
    abstract class PageReaderBase : IPageReader
    {
        private readonly Crc _crc = new Crc();
        private readonly HashSet<int> _ignoredSerials = new HashSet<int>();
        private readonly byte[] _headerBuf = new byte[305]; // 27 - 4 + 27 + 255 (found sync at end of first buffer, and found page has full segment count)
        private byte[] _overflowBuf;
        private int _overflowBufIndex;

        private Stream _stream;
        private readonly bool _closeOnDispose;

        protected PageReaderBase(Stream stream, bool closeOnDispose)
        {
            _stream = stream;
            _closeOnDispose = closeOnDispose;
        }

        protected long StreamPosition => _stream?.Position ?? throw new ObjectDisposedException(nameof(PageReaderBase));

        public long ContainerBits { get; private set; }

        public long WasteBits { get; private set; }

        // CRC is the only correctness gate that a page "found" by scanning for the "OggS" pattern is real
        // (the pattern can occur by chance in arbitrary bytes). Every candidate is verified before AddPage;
        // there is deliberately no API to disable this, not even for a "trusted" input.
        /// <summary>
        /// The largest possible Ogg page: a 27-byte header, 255 segment-table entries, and 255 segments of 255 bytes.
        /// </summary>
        internal const int MaxPageSize = 27 + 255 + 255 * 255;

        /// <summary>
        /// Returns the buffer <see cref="ReadNextPage"/> reads a page of <paramref name="pageLength"/> bytes into.
        /// The default hands out a new, exactly sized array. An inheritor whose pages are consumed before the next
        /// page is read may return one reused buffer (at least <paramref name="pageLength"/> bytes long) instead,
        /// which is what keeps a page read allocation-free; its previous contents are overwritten.
        /// </summary>
        virtual protected byte[] GetPageBuffer(int pageLength) => new byte[pageLength];

        /// <summary>
        /// Whether <see cref="GetPageBuffer(int)"/> returns a reused buffer, so the paths that must keep a page's
        /// bytes past this call (the CRC-failure resync queue) take a copy.
        /// </summary>
        virtual protected bool ReusesPageBuffer => false;

        private bool VerifyPage(byte[] headerBuf, int index, int cnt, out byte[] pageBuf, out int pageLength, out int bytesRead)
        {
            var segCnt = headerBuf[index + 26];
            if (cnt - index < 27 + segCnt)
            {
                pageBuf = null;
                pageLength = 0;
                bytesRead = 0;
                return false;
            }

            var dataLen = 0;
            int i;
            for (i = 0; i < segCnt; i++)
            {
                dataLen += headerBuf[index + i + 27];
            }

            pageLength = dataLen + segCnt + 27;
            pageBuf = GetPageBuffer(pageLength);
            Buffer.BlockCopy(headerBuf, index, pageBuf, 0, segCnt + 27);
            bytesRead = EnsureRead(pageBuf, segCnt + 27, dataLen);
            if (bytesRead != dataLen) return false;
            dataLen = pageLength;

            _crc.Reset();
            for (i = 0; i < 22; i++)
            {
                _crc.Update(pageBuf[i]);
            }
            _crc.Update(0);
            _crc.Update(0);
            _crc.Update(0);
            _crc.Update(0);
            for (i += 4; i < dataLen; i++)
            {
                _crc.Update(pageBuf[i]);
            }
            return _crc.Test(BitConverter.ToUInt32(pageBuf, 22));
        }

        private bool AddPage(byte[] pageBuf, int pageLength, bool isResync)
        {
            var streamSerial = BitConverter.ToInt32(pageBuf, 14);
            if (!_ignoredSerials.Contains(streamSerial))
            {
                // Read the segment count BEFORE AddPage: a new-stream callback runs the decoder, which reads
                // further pages, and an inheritor with a reused page buffer will have overwritten this page's
                // bytes by the time we get back here.
                var segCnt = pageBuf[26];
                if (AddPage(streamSerial, pageBuf, pageLength, isResync))
                {
                    ContainerBits += 8 * (27 + segCnt);
                    return true;
                }
                _ignoredSerials.Add(streamSerial);
            }
            return false;
        }

        private void EnqueueData(byte[] buf, int count)
        {
            if (_overflowBuf != null)
            {
                var newBuf = new byte[_overflowBuf.Length - _overflowBufIndex + count];
                Buffer.BlockCopy(_overflowBuf, _overflowBufIndex, newBuf, 0, newBuf.Length - count);
                var index = buf.Length - count;
                Buffer.BlockCopy(buf, index, newBuf, newBuf.Length - count, count);
                _overflowBufIndex = 0;
            }
            else
            {
                _overflowBuf = buf;
                _overflowBufIndex = buf.Length - count;
            }
        }

        private void ClearEnqueuedData(int count)
        {
            if (_overflowBuf != null && (_overflowBufIndex += count) >= _overflowBuf.Length)
            {
                _overflowBuf = null;
            }
        }

        private int FillHeader(byte[] buf, int index, int count, int maxTries = 10)
        {
            var copyCount = 0;
            if (_overflowBuf != null)
            {
                copyCount = Math.Min(_overflowBuf.Length - _overflowBufIndex, count);
                Buffer.BlockCopy(_overflowBuf, _overflowBufIndex, buf, index, copyCount);
                index += copyCount;
                count -= copyCount;
                if ((_overflowBufIndex += copyCount) == _overflowBuf.Length)
                {
                    _overflowBuf = null;
                }
            }
            if (count > 0)
            {
                copyCount += EnsureRead(buf, index, count, maxTries);
            }
            return copyCount;
        }

        private bool VerifyHeader(byte[] buffer, int index, ref int cnt, bool isFromReadNextPage)
        {
            if (buffer[index] == 0x4f && buffer[index + 1] == 0x67 && buffer[index + 2] == 0x67 && buffer[index + 3] == 0x53)
            {
                if (cnt < 27)
                {
                    if (isFromReadNextPage)
                    {
                        cnt += FillHeader(buffer, 27 - cnt + index, 27 - cnt);
                    }
                    else
                    {
                        cnt += EnsureRead(buffer, 27 - cnt + index, 27 - cnt);
                    }
                }

                if (cnt >= 27)
                {
                    var segCnt = buffer[index + 26];
                    if (isFromReadNextPage)
                    {
                        cnt += FillHeader(buffer, index + 27, segCnt);
                    }
                    else
                    {
                        cnt += EnsureRead(buffer, index + 27, segCnt);
                    }
                    if (cnt >= index + 27 + segCnt)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        // Network streams don't always return the requested size immediately, so this
        // method is used to ensure we fill the buffer if it is possible.
        // Note that it will loop until getting a certain count of zero reads (default: 10).
        // This means in most cases, the network stream probably died by the time we return
        // a short read.
        protected int EnsureRead(byte[] buf, int index, int count, int maxTries = 10)
        {
            var read = 0;
            var tries = 0;
            do
            {
                var cnt = _stream.Read(buf, index + read, count - read);
                if (cnt == 0 && ++tries == maxTries)
                {
                    break;
                }
                read += cnt;
            } while (read < count);
            return read;
        }

        /// <summary>
        /// Verifies the sync sequence and loads the rest of the header.
        /// </summary>
        /// <returns><see langword="true"/> if successful, otherwise <see langword="false"/>.</returns>
        protected bool VerifyHeader(byte[] buffer, int index, ref int cnt)
        {
            return VerifyHeader(buffer, index, ref cnt, false);
        }

        /// <summary>
        /// Seeks the underlying stream to the requested position.
        /// </summary>
        /// <param name="offset">A byte offset relative to the origin parameter.</param>
        /// <returns>The new position of the stream.</returns>
        /// <exception cref="InvalidOperationException">The stream is not seekable.</exception>
        protected long SeekStream(long offset)
        {
            // make sure we're locked; seeking won't matter if we aren't
            if (!CheckLock()) throw new InvalidOperationException("Must be locked prior to reading!");

            return _stream.Seek(offset, SeekOrigin.Begin);
        }

        virtual protected void PrepareStreamForNextPage() { }

        virtual protected void SaveNextPageSearch() { }

        abstract protected bool AddPage(int streamSerial, byte[] pageBuf, int pageLength, bool isResync);

        abstract protected void SetEndOfStreams();

        virtual public void Lock() { }

        virtual protected bool CheckLock() => true;

        virtual public bool Release() => false;

        public bool ReadNextPage()
        {
            // make sure we're locked; no sense reading if we aren't
            if (!CheckLock()) throw new InvalidOperationException("Must be locked prior to reading!");

            var isResync = false;

            var ofs = 0;
            int cnt;
            PrepareStreamForNextPage();
            while ((cnt = FillHeader(_headerBuf, ofs, 27 - ofs)) > 0)
            {
                cnt += ofs;
                for (var i = 0; i < cnt - 4; i++)
                {
                    if (VerifyHeader(_headerBuf, i, ref cnt, true))
                    {
                        if (VerifyPage(_headerBuf, i, cnt, out var pageBuf, out var pageLength, out var bytesRead))
                        {
                            // one way or the other, we have to clear out the page's bytes from the queue (if queued)
                            ClearEnqueuedData(bytesRead);

                            // also, we need to let our inheritors have a chance to save state for next time
                            SaveNextPageSearch();

                            // pass it to our inheritor
                            if (AddPage(pageBuf, pageLength, isResync))
                            {
                                return true;
                            }

                            // otherwise, the whole page is useless...

                            // save off that we've burned that many bits
                            WasteBits += pageLength * 8;

                            // set up to load the next page, then loop
                            ofs = 0;
                            cnt = 0;
                            break;
                        }
                        else if (pageBuf != null)
                        {
                            // Read-ahead bytes of a CRC-failed page are queued, not discarded, so a later
                            // scan can consume them without re-reading the stream (impossible on non-seekable).
                            // The queue holds the array, so a page from a reused buffer must be copied here:
                            // the next page read would overwrite the bytes under the queued reference.
                            if (ReusesPageBuffer)
                            {
                                var copy = new byte[bytesRead];
                                Buffer.BlockCopy(pageBuf, pageLength - bytesRead, copy, 0, bytesRead);
                                pageBuf = copy;
                            }
                            EnqueueData(pageBuf, bytesRead);
                        }
                    }
                    WasteBits += 8;
                    isResync = true;
                }

                // Carry the last 3 bytes to the front before refilling: an "OggS" capture pattern can
                // straddle the boundary between two reads, so dropping the tail would miss it.
                if (cnt >= 3)
                {
                    _headerBuf[0] = _headerBuf[cnt - 3];
                    _headerBuf[1] = _headerBuf[cnt - 2];
                    _headerBuf[2] = _headerBuf[cnt - 1];
                    ofs = 3;
                }
            }

            if (cnt == 0)
            {
                SetEndOfStreams();
            }

            return false;
        }

        abstract public bool ReadPageAt(long offset);

        public void Dispose()
        {
            SetEndOfStreams();

            if (_closeOnDispose)
            {
                _stream?.Dispose();
            }
            _stream = null;
        }
    }
}

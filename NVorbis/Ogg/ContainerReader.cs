using NVorbis.Contracts;
using NVorbis.Contracts.Ogg;
using System;
using System.Collections.Generic;
using System.IO;

namespace NVorbis.Ogg
{
    /// <summary>
    /// Implements <see cref="Contracts.IContainerReader"/> for Ogg format files for low memory cost.
    /// </summary>
    public sealed class ContainerReader : Contracts.IContainerReader
    {
        private IPageReader _reader;
        private readonly List<WeakReference<Contracts.IPacketProvider>> _packetProviders;
        private bool _foundStream;

        /// <summary>
        /// Gets or sets the callback to invoke when a new stream is encountered in the container.
        /// </summary>
        public NewStreamHandler NewStreamCallback { get; set; }

        /// <summary>
        /// Returns a list of streams available from this container.
        /// </summary>
        public IReadOnlyList<Contracts.IPacketProvider> GetStreams()
        {
            var list = new List<Contracts.IPacketProvider>(_packetProviders.Count);
            for (var i = 0; i < _packetProviders.Count; i++)
            {
                if (_packetProviders[i].TryGetTarget(out var pp))
                {
                    list.Add(pp);
                }
                else
                {
                    // Prune the dead weakref from the source list
                    _packetProviders.RemoveAt(i);
                    --i;
                }
            }
            return list;
        }

        /// <summary>
        /// Gets whether the underlying stream can seek.
        /// </summary>
        public bool CanSeek { get; }

        /// <summary>
        /// Gets the number of bits in the container that are not associated with a logical stream.
        /// </summary>
        /// <remarks>
        /// Both stat getters return 0 after <see cref="Dispose"/>: <see cref="VorbisReader"/>'s
        /// <c>_containerReader?.ContainerBits ?? 0</c> stops at the container, so it cannot protect them and a
        /// reader polled after disposal (a UI timer next to a <c>using</c> block) threw NullReferenceException
        /// (AUDIT finding 10).
        /// </remarks>
        public long WasteBits => _reader?.WasteBits ?? 0;

        /// <summary>
        /// Gets the number of bits in the container that are strictly for framing of logical streams.
        /// </summary>
        public long ContainerBits => _reader?.ContainerBits ?? 0;


        /// <summary>
        /// Creates a new instance of <see cref="ContainerReader"/>.
        /// </summary>
        /// <param name="stream">The <see cref="Stream"/> to read.</param>
        /// <param name="closeOnDispose"><c>True</c> to close the stream when disposed, otherwise <c>false</c>.</param>
        /// <exception cref="ArgumentException"><paramref name="stream"/>'s <see cref="Stream.CanSeek"/> is <c>False</c>.</exception>
        public ContainerReader(Stream stream, bool closeOnDispose)
            : this(stream, closeOnDispose, SelectPageReaderFactory(stream))
        {
        }

        // Picks the reader hierarchy once, up front. Seekable and forward-only are deliberately separate
        // class trees, not one flexible class: the seekable path buffers all page offsets for bisection
        // seeking; the forward-only path keeps a bounded queue and can't afford that bookkeeping/locking.
        private static Func<Stream, bool, Func<Contracts.IPacketProvider, bool>, IPageReader> SelectPageReaderFactory(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            return stream.CanSeek
                ? (Func<Stream, bool, Func<Contracts.IPacketProvider, bool>, IPageReader>)((s, cod, cb) => new PageReader(s, cod, cb))
                : (s, cod, cb) => new ForwardOnlyPageReader(s, cod, cb);
        }

        internal ContainerReader(
            Stream stream,
            bool closeOnDispose,
            Func<Stream, bool, Func<Contracts.IPacketProvider, bool>, IPageReader> createReader)
        {
            _packetProviders = new List<WeakReference<Contracts.IPacketProvider>>();
            CanSeek = stream.CanSeek;
            _reader = createReader(stream, closeOnDispose, ProcessNewStream);
        }

        /// <summary>
        /// Attempts to initialize the container.
        /// </summary>
        /// <returns><see langword="true"/> if successful, otherwise <see langword="false"/>.</returns>
        public bool TryInit()
        {
            return FindNextStream();
        }

        /// <summary>
        /// Finds the next new stream in the container.
        /// </summary>
        /// <returns><c>True</c> if a new stream was found, otherwise <c>False</c>.</returns>
        public bool FindNextStream()
        {
            _reader.Lock();
            try
            {
                _foundStream = false;
                while (_reader.ReadNextPage())
                {
                    if (_foundStream)
                    {
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                _reader.Release();
            }
        }

        private bool ProcessNewStream(Contracts.IPacketProvider packetProvider)
        {
            var relock = _reader.Release();
            try
            {
                if (NewStreamCallback?.Invoke(packetProvider) ?? true)
                {
                    _packetProviders.Add(new WeakReference<Contracts.IPacketProvider>(packetProvider));
                    _foundStream = true;
                    return true;
                }
                return false;
            }
            finally
            {
                if (relock)
                {
                    _reader.Lock();
                }
            }
        }

        /// <summary>
        /// Cleans up
        /// </summary>
        public void Dispose()
        {
            _reader?.Dispose();
            _reader = null;
        }
    }
}

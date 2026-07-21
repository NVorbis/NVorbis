using System;
using System.IO;
using Xunit;

namespace NVorbis.Tests
{
    public class NonSeekableStreamTests
    {
        private static string TestFile(string name) =>
            Path.Combine(AppContext.BaseDirectory, "TestFiles", name);

        private sealed class NonSeekableStream : Stream
        {
            private readonly Stream _inner;
            public NonSeekableStream(Stream inner) => _inner = inner;
            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }
            public override void Flush() => _inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) =>
                _inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) =>
                throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) =>
                throw new NotSupportedException();
            protected override void Dispose(bool disposing)
            {
                if (disposing) _inner.Dispose();
                base.Dispose(disposing);
            }
        }

        private static VorbisReader OpenNonSeekable(string file)
        {
            var bytes = File.ReadAllBytes(TestFile(file));
            var inner = new MemoryStream(bytes);
            var ns = new NonSeekableStream(inner);
            return new VorbisReader(ns, closeOnDispose: true);
        }

        [Fact]
        public void ReadSamples_NonSeekableStream_ReturnsSamples()
        {
            using var reader = OpenNonSeekable("3test.ogg");
            var buf = new float[reader.SampleRate * reader.Channels];
            Assert.True(reader.ReadSamples(buf, 0, buf.Length) > 0);
        }

        [Fact]
        public void ReadSamples_NonSeekableStream_CanDrainToEos()
        {
            using var reader = OpenNonSeekable("1test.ogg");
            var buf = new float[4096];
            long total = 0;
            int count;
            while ((count = reader.ReadSamples(buf, 0, buf.Length)) > 0)
                total += count;
            Assert.True(total > 0);
            Assert.True(reader.IsEndOfStream);
        }

        [Fact]
        public void ReadSamples_NonSeekable_DrainsToSameLengthAsSeekable()
        {
            // #4: a forward-only stream must stop draining the final packet at the last page's granule,
            // exactly like a seekable stream, instead of emitting the last packet's overlap tail past the
            // stream end.  Forward-only can't query the container length, so the decoder tracks the last
            // page granule while decoding; the two paths must emit the same number of samples.
            // issue6test.ogg is end-trimmed: its last packet's overlap tail runs past the final page
            // granule, so an unclamped forward-only drain emits ~one block more than the seekable path.
            const string file = "issue6test.ogg";

            long seekableSamples = 0;
            using (var reader = new VorbisReader(File.OpenRead(TestFile(file)), closeOnDispose: true))
            {
                var buf = new float[4096];
                int n;
                while ((n = reader.ReadSamples(buf, 0, buf.Length)) > 0) seekableSamples += n;
            }

            long forwardSamples = 0;
            using (var reader = OpenNonSeekable(file))
            {
                var buf = new float[4096];
                int n;
                while ((n = reader.ReadSamples(buf, 0, buf.Length)) > 0) forwardSamples += n;
            }

            Assert.Equal(seekableSamples, forwardSamples);
        }

        [Fact]
        public void ReadSamples_NonSeekable_CleanEos_DrainsToDeclaredTotalFrames()
        {
            // #7: a forward-only stream can't query the container for its length, so it clamps the final
            // drain to the last page granule it tracked while decoding.  On a clean-EOS stream that must
            // land exactly on the seekable reader's declared TotalFrames -- the forward-only tail stops at
            // the stated end, not one window block past it (which is what an un-clamped drain emitted).
            // This pins the absolute end, catching a regression where forward AND seekable drift together.
            const string file = "issue6test.ogg";

            long declaredFrames;
            using (var reader = new VorbisReader(File.OpenRead(TestFile(file)), closeOnDispose: true))
                declaredFrames = reader.TotalFrames;

            long forwardFrames = 0;
            using (var reader = OpenNonSeekable(file))
            {
                var buf = new float[4096];
                int n;
                while ((n = reader.ReadSamples(buf, 0, buf.Length)) > 0)
                    forwardFrames += n / reader.Channels;
            }

            Assert.Equal(declaredFrames, forwardFrames);
        }

        [Fact]
        public void SeekTo_NonSeekableStream_ThrowsInvalidOperationException()
        {
            using var reader = OpenNonSeekable("3test.ogg");
            Assert.Throws<InvalidOperationException>(() => reader.SeekTo(0L, SeekOrigin.Begin));
        }

        [Fact]
        public void TotalFrames_NonSeekableStream_ThrowsNotSupportedException()
        {
            // ForwardOnlyPacketProvider.GetGranuleCount() is not supported.
            using var reader = OpenNonSeekable("3test.ogg");
            Assert.Throws<NotSupportedException>(() => _ = reader.TotalFrames);
        }

        [Fact]
        public void Channels_NonSeekableStream_ReturnsPositiveValue()
        {
            using var reader = OpenNonSeekable("3test.ogg");
            Assert.True(reader.Channels > 0);
        }

        [Fact]
        public void SampleRate_NonSeekableStream_ReturnsPositiveValue()
        {
            using var reader = OpenNonSeekable("3test.ogg");
            Assert.True(reader.SampleRate > 0);
        }
    }
}

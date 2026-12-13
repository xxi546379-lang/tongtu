using System.IO;
using System.IO.Pipelines;
using Tongtu.Core.Traffic;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch P 第八轮：CountingStream / CountingDuplexPipe 记账口径与异常路径。
/// </summary>
public sealed class BranchP_TrafficStreamsPipesTests
{
    // ---------- CountingStream ----------

    [Fact]
    public void Stream_SyncReadWrite_CountsActualBytes()
    {
        var inner = new MemoryStream();
        long wrote = 0;
        long read = 0;
        var s = new CountingStream(inner, n => wrote += n, n => read += n);

        var payload = new byte[37];
        s.Write(payload, 0, 37);
        inner.Position = 0;
        var buffer = new byte[37];
        var got = s.Read(buffer, 0, 37);

        Assert.Equal(37, wrote);
        Assert.Equal(37, read);
        Assert.Equal(37, got);
    }

    [Fact]
    public async Task Stream_AsyncMemoryReadWrite_CountsActualBytes()
    {
        var inner = new MemoryStream();
        long wrote = 0;
        long read = 0;
        var s = new CountingStream(inner, n => wrote += n, n => read += n);

        await s.WriteAsync(new byte[24].AsMemory());
        inner.Position = 0;
        var buffer = new byte[24];
        var got = await s.ReadAsync(buffer);

        Assert.Equal(24, wrote);
        Assert.Equal(24, read);
        Assert.Equal(24, got);
    }

    [Fact]
    public async Task Stream_AsyncArrayOverload_CountsActualBytes()
    {
        var inner = new MemoryStream();
        long wrote = 0;
        long read = 0;
        var s = new CountingStream(inner, n => wrote += n, n => read += n);

        var payload = new byte[16];
        await s.WriteAsync(payload, 0, 16, default);
        inner.Position = 0;
        var buffer = new byte[16];
        var got = await s.ReadAsync(buffer, 0, 16, default);

        Assert.Equal(16, wrote);
        Assert.Equal(16, read);
        Assert.Equal(16, got);
    }

    [Fact]
    public void Stream_SpanReadWrite_DefaultDelegatesStillCount()
    {
        var inner = new MemoryStream();
        long wrote = 0;
        long read = 0;
        var s = new CountingStream(inner, n => wrote += n, n => read += n);

        Span<byte> output = new byte[12];
        output.Fill(7);
        s.Write(output);
        inner.Position = 0;
        Span<byte> input = new byte[12];
        var got = s.Read(input);

        Assert.Equal(12, wrote);
        Assert.Equal(12, read);
        Assert.Equal(12, got);
    }

    [Fact]
    public void Stream_ZeroByteRead_DoesNotAccumulate()
    {
        var inner = new MemoryStream();
        long read = 0;
        var s = new CountingStream(inner, null, n => read += n);

        var buffer = new byte[8];
        var got = s.Read(buffer, 0, 8);

        Assert.Equal(0, got);
        Assert.Equal(0, read);
    }

    [Fact]
    public void Stream_ReadException_DoesNotCount()
    {
        long read = 0;
        var s = new CountingStream(new ThrowingStream(), null, n => read += n);

        Assert.Throws<IOException>(() => s.Read(new byte[4], 0, 4));
        Assert.Equal(0, read);
    }

    [Fact]
    public void Stream_WriteException_DoesNotCount()
    {
        long wrote = 0;
        var s = new CountingStream(new ThrowingStream(), n => wrote += n, null);

        Assert.Throws<IOException>(() => s.Write(new byte[4], 0, 4));
        Assert.Equal(0, wrote);
    }

    [Fact]
    public void Stream_Dispose_DoesNotOwnInnerLifetime()
    {
        var inner = new MemoryStream();
        var s = new CountingStream(inner);

        s.Dispose();

        Assert.True(inner.CanRead);
    }

    [Fact]
    public void Stream_SeekSetLength_PositionSetter_ThrowNotSupported()
    {
        var s = new CountingStream(new MemoryStream());

        Assert.Throws<NotSupportedException>(() => s.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => s.SetLength(1));
        Assert.Throws<NotSupportedException>(() => s.Position = 0);
    }

    // ---------- CountingDuplexPipe ----------

    [Fact]
    public async Task DuplexPipe_WiresReaderToUpload_WriterToDownload()
    {
        var pipe = new Pipe();
        long upload = 0;
        long download = 0;
        var duplex = new CountingDuplexPipe(new DuplexBridge(pipe), n => upload += n, n => download += n);

        await pipe.Writer.WriteAsync(new byte[10]);
        var read = await duplex.Input.ReadAsync();
        duplex.Input.AdvanceTo(read.Buffer.End);

        Assert.Equal(10, upload);
        Assert.Equal(0, download);

        var memory = duplex.Output.GetMemory(5);
        memory.Span[..5].Fill(1);
        duplex.Output.Advance(5);
        await duplex.Output.FlushAsync();

        Assert.Equal(10, upload);
        Assert.Equal(5, download);
    }

    [Fact]
    public async Task PipeReader_TryRead_CountsConsumedBytesOnce()
    {
        var pipe = new Pipe();
        long total = 0;
        var reader = new CountingPipeReader(pipe.Reader, n => total += n);

        await pipe.Writer.WriteAsync(new byte[15]);
        Assert.True(reader.TryRead(out var result));
        reader.AdvanceTo(result.Buffer.End);

        Assert.Equal(15, total);
    }

    [Fact]
    public async Task PipeWriter_WriteAsync_CountsBytesOnce()
    {
        var pipe = new Pipe();
        long total = 0;
        var writer = new CountingPipeWriter(pipe.Writer, n => total += n);

        await writer.WriteAsync(new byte[13]);

        Assert.Equal(13, total);
    }

    [Fact]
    public async Task PipeWriter_WriteAsync_InnerThrows_DoesNotCount()
    {
        long total = 0;
        var writer = new CountingPipeWriter(new ThrowingPipeWriter(), n => total += n);

        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.WriteAsync(new byte[8]).AsTask());

        Assert.Equal(0, total);
    }

    // ---------- 测试桩 ----------

    private sealed class DuplexBridge : IDuplexPipe
    {
        private readonly Pipe pipe;
        public DuplexBridge(Pipe pipe) => this.pipe = pipe;
        public PipeReader Input => pipe.Reader;
        public PipeWriter Output => pipe.Writer;
    }

    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("read boom");
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("write boom");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class ThrowingPipeWriter : PipeWriter
    {
        public override void Advance(int bytes) { }
        public override void CancelPendingFlush() { }
        public override void Complete(Exception? exception = null) { }
        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) => default;
        public override Memory<byte> GetMemory(int sizeHint = 0) => Memory<byte>.Empty;
        public override Span<byte> GetSpan(int sizeHint = 0) => Span<byte>.Empty;

        public override ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("write boom");
    }
}

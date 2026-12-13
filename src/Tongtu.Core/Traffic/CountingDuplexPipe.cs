using System.Buffers;
using System.IO.Pipelines;

namespace Tongtu.Core.Traffic;

/// <summary>
/// 双向管道计数包装：套在 Kestrel 的连接传输层外面，
/// Input 方向的字节算上行（客户端请求），Output 算下行（返回客户端）。
/// 这样 HTTP 与 HTTPS（含 TLS 密文）的真实网络流量都能记到。
/// </summary>
public sealed class CountingDuplexPipe : IDuplexPipe
{
    public CountingDuplexPipe(IDuplexPipe inner, Action<long> onUpload, Action<long> onDownload)
    {
        Input = new CountingPipeReader(inner.Input, onUpload);
        Output = new CountingPipeWriter(inner.Output, onDownload);
    }

    public PipeReader Input { get; }

    public PipeWriter Output { get; }
}

internal sealed class CountingPipeReader : PipeReader
{
    private readonly PipeReader inner;
    private readonly Action<long> onBytes;
    private ReadOnlySequence<byte> pendingBuffer;
    private SequencePosition lastConsumed;
    private bool hasPending;

    public CountingPipeReader(PipeReader inner, Action<long> onBytes)
    {
        this.inner = inner;
        this.onBytes = onBytes;
    }

    public override void AdvanceTo(SequencePosition consumed)
    {
        Count(consumed);
        inner.AdvanceTo(consumed);
    }

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        Count(consumed);
        inner.AdvanceTo(consumed, examined);
    }

    public override void CancelPendingRead() => inner.CancelPendingRead();

    public override void Complete(Exception? exception = null) => inner.Complete(exception);

    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        => ReadCoreAsync(cancellationToken);

    public override bool TryRead(out ReadResult result)
    {
        if (!inner.TryRead(out result))
        {
            return false;
        }

        Track(result.Buffer);
        return true;
    }

    private async ValueTask<ReadResult> ReadCoreAsync(CancellationToken cancellationToken)
    {
        var result = await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
        Track(result.Buffer);
        return result;
    }

    private void Track(ReadOnlySequence<byte> buffer)
    {
        pendingBuffer = buffer;
        lastConsumed = buffer.Start;
        hasPending = true;
    }

    private void Count(SequencePosition consumed)
    {
        if (!hasPending)
        {
            return;
        }

        var length = pendingBuffer.Slice(lastConsumed, consumed).Length;
        if (length > 0)
        {
            onBytes(length);
        }

        lastConsumed = consumed;
    }
}

internal sealed class CountingPipeWriter : PipeWriter
{
    private readonly PipeWriter inner;
    private readonly Action<long> onBytes;

    public CountingPipeWriter(PipeWriter inner, Action<long> onBytes)
    {
        this.inner = inner;
        this.onBytes = onBytes;
    }

    public override void Advance(int bytes)
    {
        if (bytes > 0)
        {
            onBytes(bytes);
        }

        inner.Advance(bytes);
    }

    public override void CancelPendingFlush() => inner.CancelPendingFlush();

    public override void Complete(Exception? exception = null) => inner.Complete(exception);

    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        => inner.FlushAsync(cancellationToken);

    public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);

    public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);

    public override async ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
    {
        var result = await inner.WriteAsync(source, cancellationToken).ConfigureAwait(false);
        // 底层写入成功后再记账；写入抛异常时不虚增下行字节（与 CountingStream 口径一致）。
        if (!source.IsEmpty)
        {
            onBytes(source.Length);
        }

        return result;
    }
}

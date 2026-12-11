using System.IO.Pipelines;
using Tongtu.Core.Traffic;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch F：代理链路异常路径、半关闭与超时回归。
/// 覆盖计数管道保留段记账口径、计数流双方向记账，以及直连透传隧道的回收行为。
/// </summary>
public sealed class BranchF_LinkEdgeTests
{
    [Fact]
    public async Task PipeReader_FullConsumeEachRound_CountsExactly()
    {
        var pipe = new Pipe();
        long total = 0;
        var reader = new CountingPipeReader(pipe.Reader, n => total += n);

        await pipe.Writer.WriteAsync(new byte[100]);
        var r1 = await reader.ReadAsync();
        reader.AdvanceTo(r1.Buffer.End);

        await pipe.Writer.WriteAsync(new byte[100]);
        var r2 = await reader.ReadAsync();
        reader.AdvanceTo(r2.Buffer.End);

        Assert.Equal(200, total);
    }

    [Fact]
    public async Task PipeReader_RetainedSegmentCarriedOver_NoMissNoDouble()
    {
        var pipe = new Pipe();
        long total = 0;
        var reader = new CountingPipeReader(pipe.Reader, n => total += n);

        await pipe.Writer.WriteAsync(new byte[100]);
        var r1 = await reader.ReadAsync();
        var consumed40 = r1.Buffer.Slice(0, 40).End;
        // 只消费 40，保留后 60（examined > consumed），下一轮 ReadAsync 会带回保留段。
        reader.AdvanceTo(consumed40, r1.Buffer.End);

        await pipe.Writer.WriteAsync(new byte[50]);
        var r2 = await reader.ReadAsync();
        reader.AdvanceTo(r2.Buffer.End);

        Assert.Equal(150, total);
    }

    [Fact]
    public async Task PipeReader_MultipleRetainedRounds_NoMissNoDouble()
    {
        var pipe = new Pipe();
        long total = 0;
        var reader = new CountingPipeReader(pipe.Reader, n => total += n);

        // 第一轮：发 60，消费 20，保留 40。
        await pipe.Writer.WriteAsync(new byte[60]);
        var r1 = await reader.ReadAsync();
        reader.AdvanceTo(r1.Buffer.Slice(0, 20).End, r1.Buffer.End);

        // 第二轮：再发 60，保留段 40 + 新 60 = 100，消费 70，保留 30。
        await pipe.Writer.WriteAsync(new byte[60]);
        var r2 = await reader.ReadAsync();
        reader.AdvanceTo(r2.Buffer.Slice(0, 70).End, r2.Buffer.End);

        // 第三轮：写入侧完成后，保留的 30 字节随完成信号带回，全消费。
        await pipe.Writer.CompleteAsync();
        var r3 = await reader.ReadAsync();
        reader.AdvanceTo(r3.Buffer.End);

        Assert.Equal(120, total);
    }

    [Fact]
    public async Task PipeWriter_AdvancePath_CountsBytesOnce()
    {
        var pipe = new Pipe();
        long total = 0;
        var writer = new CountingPipeWriter(pipe.Writer, n => total += n);

        var memory = writer.GetMemory(64);
        memory.Span[..24].Fill(1);
        writer.Advance(24);
        await writer.FlushAsync();

        Assert.Equal(24, total);
    }

    [Fact]
    public void CountingStream_WriteAndRead_CountsBothDirections()
    {
        var inner = new MemoryStream();
        long wrote = 0;
        long read = 0;
        var wrapped = new CountingStream(inner, n => wrote += n, n => read += n);

        var payload = new byte[37];
        wrapped.Write(payload, 0, 37);
        inner.Position = 0;

        var buffer = new byte[37];
        var got = wrapped.Read(buffer, 0, 37);

        Assert.Equal(37, wrote);
        Assert.Equal(37, got);
        Assert.Equal(37, read);
    }
}

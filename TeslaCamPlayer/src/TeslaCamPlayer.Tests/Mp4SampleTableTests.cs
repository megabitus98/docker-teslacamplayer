using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using Xunit;

namespace TeslaCamPlayer.Tests;

public sealed class Mp4SampleTableTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Theory]
    [InlineData(int.MaxValue, false, false, 0)] // Tesla: one chunk, moov at the end
    [InlineData(int.MaxValue, true, false, 0)]
    [InlineData(int.MaxValue, false, true, 0)]
    [InlineData(4, false, false, 0)]
    [InlineData(5, true, true, 0)]
    [InlineData(int.MaxValue, false, false, 100_000)] // moov larger than the tail read
    public async Task Read_AnyLayout_FindsEveryFrame(int samplesPerChunk, bool moovFirst, bool co64, int moovPadding)
    {
        var samples = Enumerable.Range(0, 10).Select(i => Enumerable.Repeat((byte)(i + 1), 50 + i * 7).ToArray()).ToArray();
        var durations = Enumerable.Range(0, 10).Select(i => (uint)(200 + i)).ToArray();
        var content = SyntheticMp4.Build(samples, durations, samplesPerChunk, moovFirst, co64, moovPadding);

        var table = await Mp4SampleTable.ReadAsync(_directory.Write("clip.mp4", content));

        Assert.Equal(SyntheticMp4.Timescale, table.Timescale);
        Assert.Equal(durations, table.Durations);
        Assert.Equal(samples.Length, table.Offsets.Length);
        for (var i = 0; i < samples.Length; i++)
        {
            Assert.Equal(samples[i], content.AsSpan((int)table.Offsets[i], (int)table.Sizes[i]).ToArray());
        }
    }

    [Fact]
    public async Task Read_TruncatedFile_ThrowsInvalidData()
    {
        var content = SyntheticMp4.Build(Enumerable.Range(0, 10).Select(_ => SyntheticMp4.Frame()).ToArray());
        var path = _directory.Write("clip.mp4", content[..(content.Length / 2)]);

        await Assert.ThrowsAsync<InvalidDataException>(() => Mp4SampleTable.ReadAsync(path));
        await Assert.ThrowsAsync<InvalidDataException>(() => Mp4SampleTable.ReadAsync(_directory.Write("empty.mp4", [])));
    }

    [Theory]
    [InlineData("stsz")]
    [InlineData("stsc")]
    [InlineData("stts")]
    [InlineData("mdhd")]
    public async Task Read_DamagedTable_ThrowsInvalidData(string type)
    {
        // The box shrinks to a bare header and the rest of its content becomes a filler box.
        var content = SyntheticMp4.Build([SyntheticMp4.Frame(), SyntheticMp4.Frame()]);
        var typeAt = content.AsSpan().LastIndexOf(Encoding.ASCII.GetBytes(type));
        var size = content[typeAt - 1];
        content[typeAt - 1] = 8;
        content.AsSpan(typeAt + 4, 3).Clear();
        content[typeAt + 7] = (byte)(size - 8);

        await Assert.ThrowsAsync<InvalidDataException>(() => Mp4SampleTable.ReadAsync(_directory.Write("clip.mp4", content)));
    }

    [Fact]
    public async Task Read_ChunkOffsetNearOverflow_ThrowsInvalidData()
    {
        var content = SyntheticMp4.Build([SyntheticMp4.Frame()], co64: true);
        var offsetAt = content.AsSpan().LastIndexOf("co64"u8) + 12;
        content[offsetAt] = 0x7F;
        content.AsSpan(offsetAt + 1, 7).Fill(0xFF);

        await Assert.ThrowsAsync<InvalidDataException>(() => Mp4SampleTable.ReadAsync(_directory.Write("clip.mp4", content)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Duration_ComesFromTheHeader_OrIsUnknown(bool moovFirst)
    {
        var content = SyntheticMp4.Build([new byte[70_000], new byte[70_000]], [300_000, 298_250], moovFirst: moovFirst);
        var path = _directory.Write("clip.mp4", content);

        Assert.Equal(TimeSpan.FromSeconds(59.825), await Mp4SampleTable.TryReadDurationAsync(path));
        Assert.Null(await Mp4SampleTable.TryReadDurationAsync(_directory.Write("cut.mp4", content[80_000..120_000])));
        Assert.Null(await Mp4SampleTable.TryReadDurationAsync(path + ".missing"));
    }
}

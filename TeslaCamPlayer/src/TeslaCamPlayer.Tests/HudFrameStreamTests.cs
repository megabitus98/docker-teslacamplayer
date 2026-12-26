using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using Xunit;

namespace TeslaCamPlayer.Tests;

// The renderer is played by a one-line shell script, so these do not run on Windows.
public class HudFrameStreamTests
{
    [Fact]
    public async Task StackedRegions_GiveTheFrameSize_AndFramesFollowTheHeaderUntouched()
    {
        if (OperatingSystem.IsWindows()) return;

        using var hud = await Start("printf '700,0,520,65 4,842,192,207\\nframes'");
        var output = new MemoryStream();
        await hud.CopyToAsync(output, 0, CancellationToken.None);

        Assert.Equal(new HudRegion(4, 842, 192, 207), hud.Regions[1]);
        Assert.Equal((520, 272), (hud.Width, hud.Height));
        Assert.Equal("frames", Encoding.ASCII.GetString(output.ToArray()));
    }

    [Theory]
    [InlineData("exit 3")]
    [InlineData("printf '0,0,2,2\\nhalf a frame'; exit 3")]
    public async Task RendererFailure_IsReported_BeforeAndAfterTheFirstFrame(string script)
    {
        if (OperatingSystem.IsWindows()) return;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using var hud = await Start(script);
            await hud.CopyToAsync(Stream.Null, 1, CancellationToken.None);
        });

        Assert.Contains("exit code 3", error.Message);
    }

    [Fact]
    public async Task RendererThatStopsEarly_IsReported_AlsoWhenItSaysThatAllWentWell()
    {
        if (OperatingSystem.IsWindows()) return;

        using var complete = await Start("echo 0,0,2,2; head -c 48 /dev/zero");
        await complete.CopyToAsync(Stream.Null, 3, CancellationToken.None);

        using var cut = await Start("echo 0,0,2,2; head -c 47 /dev/zero");
        await Assert.ThrowsAsync<InvalidOperationException>(() => cut.CopyToAsync(Stream.Null, 3, CancellationToken.None));
    }

    [Theory]
    [InlineData("sleep 30")]
    [InlineData("printf '0,0,2,2\\n'; sleep 30")]
    public async Task Cancel_StopsTheRenderer_BeforeAndAfterTheFirstFrame(string script)
    {
        if (OperatingSystem.IsWindows()) return;

        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var hud = await Start(script, cancel.Token);
            await hud.CopyToAsync(Stream.Null, 1, cancel.Token);
        });

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    private static Task<HudFrameStream> Start(string script, CancellationToken cancellationToken = default)
        => HudFrameStream.StartAsync(
            new ProcessStartInfo("/bin/sh", new[] { "-c", script })
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            },
            cancellationToken);
}

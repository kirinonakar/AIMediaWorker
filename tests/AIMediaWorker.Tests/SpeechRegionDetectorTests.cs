using AIMediaWorker.Asr;

namespace AIMediaWorker.Tests;

public sealed class SpeechRegionDetectorTests
{
    [Fact]
    public void DetectFindsSeparatedSpeechRegions()
    {
        var pcm = new byte[16_000 * 2 * 10];
        WriteSignal(pcm, 2, 2);
        WriteSignal(pcm, 6, 1);

        var regions = SpeechRegionDetector.Detect(pcm);

        Assert.Equal(2, regions.Count);
        Assert.InRange(regions[0].StartMicroseconds, 1_900_000, 2_100_000);
        Assert.InRange(regions[0].EndMicroseconds, 3_900_000, 4_100_000);
        Assert.InRange(regions[1].StartMicroseconds, 5_900_000, 6_100_000);
    }

    [Fact]
    public void DetectIgnoresDigitalSilence()
    {
        Assert.Empty(SpeechRegionDetector.Detect(new byte[16_000 * 2 * 5]));
    }

    private static void WriteSignal(byte[] pcm, int startSeconds, int seconds)
    {
        var start = startSeconds * 16_000;
        var end = (startSeconds + seconds) * 16_000;
        for (var index = start; index < end; index++)
        {
            var sample = (short)(index % 80 < 40 ? 4000 : -4000);
            pcm[index * 2] = (byte)sample;
            pcm[index * 2 + 1] = (byte)(sample >> 8);
        }
    }
}

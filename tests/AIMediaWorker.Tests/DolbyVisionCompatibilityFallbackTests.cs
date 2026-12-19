using AIMediaWorker.Playback;

namespace AIMediaWorker.Tests;

public sealed class DolbyVisionCompatibilityFallbackTests
{
    [Fact]
    public void Profile8FilterPreservesTheTaggedCompatibleBaseLayerMetadata()
    {
        var filter = DolbyVisionCompatibilityFallback.BuildFilter(8);

        Assert.Equal("@aimedia-dovi-compatible-base:format=dolbyvision=no", filter);
    }
}

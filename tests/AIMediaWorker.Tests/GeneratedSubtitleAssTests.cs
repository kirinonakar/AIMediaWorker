using AIMediaWorker.Subtitle.Writing;

namespace AIMediaWorker.Tests;

public sealed class GeneratedSubtitleAssTests
{
    [Fact]
    public void TextCannotInjectPositioningTagsOrAdditionalAssEvents()
    {
        var ass = GeneratedSubtitleAss.Write("{\\pos(0,0)}literal\\N\r\nnext\rlast", "Arial", 42,
            "#FFFFFFFF", "#80000000", 2, 45);
        Assert.DoesNotContain("\r", ass);
        Assert.DoesNotContain("\n", ass);
        Assert.Contains("\\{\\\uFEFFpos(0,0)\\}", ass);
        Assert.Contains("literal\\\uFEFFN\\Nnext\\Nlast", ass);
    }
}

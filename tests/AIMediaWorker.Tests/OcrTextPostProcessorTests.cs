using AIMediaWorker.Capture;

namespace AIMediaWorker.Tests;

public sealed class OcrTextPostProcessorTests
{
    [Fact]
    public void SelectBestAutomaticallySelectsJapaneseAndRemovesInsertedSpaces()
    {
        var result = OcrTextPostProcessor.SelectBest([
            new OcrTextCandidate("unreadable", OcrLanguageKind.Profile, true),
            new OcrTextCandidate("한글오인식", OcrLanguageKind.Korean, false),
            new OcrTextCandidate("これ は OCR です", OcrLanguageKind.Japanese, false)
        ]);

        Assert.Equal("これはOCRです", result);
    }

    [Fact]
    public void SelectBestUsesExplicitEnglishEngineInsteadOfKoreanProfileForLatinText()
    {
        const string noisyProfile = "ln terms Of equity, AI will either be the greatest equalizer ever invented or\r\n" +
                                    "the harms caused by artlficial intelligence, including those wh0 lose their";
        const string englishResult = "In terms of equity, AI will either be the greatest equalizer ever invented, or\r\n" +
                                     "the harms caused by artificial intelligence, including those who lose their";

        var result = OcrTextPostProcessor.SelectBest([
            new OcrTextCandidate(noisyProfile, OcrLanguageKind.Korean, true),
            new OcrTextCandidate(englishResult, OcrLanguageKind.English, false),
            new OcrTextCandidate("In terms of equity AI", OcrLanguageKind.Japanese, false)
        ]);

        Assert.Equal(englishResult, result);
    }
}

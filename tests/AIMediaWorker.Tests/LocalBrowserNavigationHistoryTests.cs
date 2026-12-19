using AIMediaWorker.Media;

namespace AIMediaWorker.Tests;

public sealed class LocalBrowserNavigationHistoryTests
{
    [Fact]
    public void RefreshAndEquivalentPathsPreserveForwardHistory()
    {
        var history = new LocalBrowserNavigationHistory();
        history.Record(@"C:\Media");
        history.Record(@"C:\Shows");
        Move(history, forward: false);

        history.Record(@"c:\media\");

        Assert.Null(history.GetTarget(false));
        Assert.Equal(@"C:\Shows", Move(history, forward: true));
    }

    [Fact]
    public void SupersededOrAlreadyCommittedRequestsCannotChangePosition()
    {
        var history = new LocalBrowserNavigationHistory();
        history.Record(@"C:\Media");
        history.Record(@"C:\Shows");
        var supersededTarget = Assert.IsType<LocalBrowserHistoryTarget>(history.GetTarget(false));
        history.Record(@"D:\Music");

        Assert.False(history.TryCommit(supersededTarget));
        var target = Assert.IsType<LocalBrowserHistoryTarget>(history.GetTarget(false));
        Assert.True(history.TryCommit(target));
        Assert.False(history.TryCommit(target));
        Assert.Equal(@"D:\Music", history.GetTarget(true)?.Directory);
        Assert.Equal(@"C:\Media", history.GetTarget(false)?.Directory);
    }

    private static string Move(LocalBrowserNavigationHistory history, bool forward)
    {
        var target = Assert.IsType<LocalBrowserHistoryTarget>(history.GetTarget(forward));
        Assert.True(history.TryCommit(target));
        return target.Directory;
    }
}

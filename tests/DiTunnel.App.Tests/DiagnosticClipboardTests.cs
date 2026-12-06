namespace DiTunnel.App.Tests;

public sealed class DiagnosticClipboardTests
{
    [Fact]
    public async Task RejectedFirstWriteDoesNotReportSuccessOrLeavePreviousImageAsFinalResult()
    {
        string? text = null; // Image-only clipboard has no text.
        var image = true;
        var writes = 0;
        var copied = await DiagnosticClipboard.CopyAsync("current operation", value =>
        {
            if (++writes == 2) { text = value; image = false; }
            return Task.CompletedTask;
        }, () => Task.FromResult(text));
        Assert.True(copied);
        Assert.Equal(2, writes);
        Assert.False(image);
        Assert.Equal("current operation", text);
    }

    [Fact]
    public async Task UnchangedClipboardIsFailureAndDoesNotSubstituteAnOldReport()
    {
        var writes = 0;
        Assert.False(await DiagnosticClipboard.CopyAsync("current failure", _ =>
        { writes++; return Task.CompletedTask; }, () => Task.FromResult<string?>("previous success")));
        Assert.Equal(2, writes);
    }
}

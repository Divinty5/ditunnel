using Avalonia.Controls;
using DiTunnel.App.Views;

namespace DiTunnel.App.Tests;

public sealed class WindowRestorationTests
{
    [Theory]
    [InlineData(true, false, false, WindowState.Normal)]
    [InlineData(true, true, false, WindowState.Maximized)]
    [InlineData(true, false, true, WindowState.Maximized)]
    [InlineData(true, true, true, WindowState.Maximized)]
    [InlineData(false, false, true, WindowState.FullScreen)]
    [InlineData(false, true, false, WindowState.Maximized)]
    public void RestoreStateKeepsWindowsCaptionReachable(bool windows, bool maximized, bool fullscreen, WindowState expected)
    {
        var saved = new WindowPlacement(20, 20, 640, 580, maximized) { FullScreen = fullscreen };
        Assert.Equal(expected, MainWindow.RestoreWindowState(saved, windows));
    }
}

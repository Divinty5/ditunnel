using Avalonia.Input.Platform;

namespace DiTunnel.App;

internal static class DiagnosticClipboard
{
    public static Task<bool> CopyAsync(IClipboard clipboard, string text) =>
        CopyAsync(text, value => clipboard.SetTextAsync(value), () => clipboard.TryGetTextAsync());

    internal static async Task<bool> CopyAsync(string text, Func<string, Task> write, Func<Task<string?>> read)
    {
        // Capture the report before any await. The next operation must not change
        // what this gesture copies. SetText replaces all old formats, including images.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await write(text);
                if (await read() == text) return true;
            }
            catch { /* A busy clipboard may reject the first request. */ }
        }
        return false;
    }
}

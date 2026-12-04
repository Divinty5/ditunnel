namespace DiTunnel.Platform.Android;

public static class AndroidNativeStartup
{
    private static readonly NativeRuntimeWarmup Warmup = new();

    // Called in every app process, including :probe2..:probe5, before Task.Run/probe dispatch.
    // Keep Go/AWG and libXray isolated: neither core is loaded by this common warm-up.
    public static void Prepare(Action? renderer = null) => Warmup.Run(
        AndroidPhysicalNetwork.PrepareSocketBinding, renderer,
        (stage, error) => global::Android.Util.Log.Warn("DiTunnel",
            $"NativeWarmup/{stage}: {error.GetType().Name}"));
}

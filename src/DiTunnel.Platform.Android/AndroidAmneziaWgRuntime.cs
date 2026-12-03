using System.Runtime.InteropServices;
using System.Net;
using System.Net.Sockets;
using DiTunnel.Core.Connection;

namespace DiTunnel.Platform.Android;

// Loaded exclusively in :awg. libXray must never be loaded into this process.
internal sealed class AndroidAmneziaWgRuntime : IDisposable
{
    private Socket transport;
    private readonly Func<int, bool> protectSocket;
    private bool started;
    public int Port { get; }

    public AndroidAmneziaWgRuntime(string configurationJson, string probeAddress, string endpoint, Func<int, bool> protectSocket)
    {
        this.protectSocket = protectSocket;
        var name = AndroidProcessIdentity.CurrentName;
        var package = global::Android.App.Application.Context.PackageName;
        if (name != package + ":awg" && name != package + ":awgprobe")
            throw new InvalidOperationException("AmneziaWG должен запускаться в отдельном служебном процессе.");
        var address = IPAddress.Parse(endpoint);
        transport = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            transport.Bind(new IPEndPoint(address.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
            var fd = checked((int)transport.SafeHandle.DangerousGetHandle());
            if (!protectSocket(fd)) throw new InvalidOperationException("AmneziaWG: Android не разрешил защитить UDP-сокет от маршрутизации в VPN.");
            var port = Start(configurationJson, probeAddress, fd);
            if (port < 1) throw new InvalidOperationException(port switch
            {
                -1 => "AmneziaWG: предыдущее ядро ещё запущено.",
                -2 => "AmneziaWG: некорректные параметры конфигурации.",
                -3 => "AmneziaWG: не удалось создать виртуальный сетевой стек.",
                -4 => "AmneziaWG: не удалось открыть защищённый UDP-транспорт.",
                -5 => "AmneziaWG: не удалось запустить локальный SOCKS-прокси.",
                -6 => "AmneziaWG: недоступен защищённый UDP-сокет.",
                -7 => "Ядро AmneziaWG отклонило конфигурацию. Проверьте параметры обфускации и версию протокола сервера.",
                _ => "AmneziaWG не запустил туннель. Проверьте параметры профиля."
            });
            started = true;
            Port = port;
        }
        catch { transport.Dispose(); throw; }
    }
    public bool HasHandshake => HasNativeHandshake() != 0;
    public ProbeAwgTransportDiagnostics? TransportDiagnostics
    {
        get
        {
            try { return new(TransportCounter(0), TransportCounter(1), TransportCounter(2), TransportCounter(3)); }
            catch (EntryPointNotFoundException) { return null; } // Older locally provisioned bridges remain compatible.
        }
    }
    public bool TryRenewTransport()
    {
        Socket? candidate = new(transport.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            candidate.Bind(new IPEndPoint(transport.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
            var fd = checked((int)candidate.SafeHandle.DangerousGetHandle());
            if (!protectSocket(fd)) throw new AndroidProbeException("Защита сокета", "Connection");
            int result;
            try { result = RenewTransport(fd); }
            catch (EntryPointNotFoundException) { return false; }
            if (result < 0) throw new AndroidProbeException("Транспорт AWG", "Connection");
            if (result == 0) return false;
            // Go owns a duplicate. Keep this descriptor for subsequent bind opens,
            // closing the previous socket only after the native switch succeeded.
            var previous = transport;
            transport = candidate;
            candidate = null;
            previous.Dispose();
            return true;
        }
        finally { candidate?.Dispose(); }
    }
    public void Dispose()
    {
        try { if (started) { Stop(); started = false; } }
        finally { transport.Dispose(); }
    }

    [DllImport("ditunnel-awg", EntryPoint = "DtAwgStart", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Start([MarshalAs(UnmanagedType.LPUTF8Str)] string configuration,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string probeAddress, int protectedFileDescriptor);
    [DllImport("ditunnel-awg", EntryPoint = "DtAwgHasHandshake", CallingConvention = CallingConvention.Cdecl)]
    private static extern int HasNativeHandshake();
    [DllImport("ditunnel-awg", EntryPoint = "DtAwgTransportCounter", CallingConvention = CallingConvention.Cdecl)]
    private static extern long TransportCounter(int kind);
    [DllImport("ditunnel-awg", EntryPoint = "DtAwgRenewTransport", CallingConvention = CallingConvention.Cdecl)]
    private static extern int RenewTransport(int protectedFileDescriptor);
    [DllImport("ditunnel-awg", EntryPoint = "DtAwgStop", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Stop();
}

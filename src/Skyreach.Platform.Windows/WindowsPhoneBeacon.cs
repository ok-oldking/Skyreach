using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Phone;

namespace Skyreach.Platform.Windows;

/// <summary>Uses the mDNS of Windows itself, which already owns the port and has its rule in the firewall.</summary>
internal sealed partial class WindowsPhoneBeacon : IPhoneBeacon
{
    private const int Pending = 9506;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private readonly Lock _gate = new();
    private Task _work = Task.CompletedTask;
    private PhoneNotice? _wanted;
    // Only for the task.
    private PhoneNotice? _shown;
    private nint _instance;

    public void Announce(PhoneNotice? notice)
    {
        lock (_gate)
        {
            if (notice == _wanted) return;
            _wanted = notice;
            _work = _work.ContinueWith(_ => ShowAsync(), TaskScheduler.Default).Unwrap();
        }
    }

    private async Task ShowAsync()
    {
        PhoneNotice? wanted;
        lock (_gate) wanted = _wanted;
        if (wanted == _shown) return;
        try
        {
            if (_instance != 0)
            {
                await CallAsync(_instance, register: false);
                Free(_instance);
                _instance = 0;
            }
            _shown = null;
            if (wanted == null) return;
            var instance = Create(wanted);
            if (instance == 0) { Log.Warning("Phone access: this PC could not be announced in its network."); return; }
            var status = await CallAsync(instance, register: true);
            if (status != 0)
            {
                Free(instance);
                Log.Warning($"Phone access: this PC could not be announced in its network (error {status}).");
                return;
            }
            (_instance, _shown) = (instance, wanted);
            Log.Info("Phone access: this PC is announced in its network");
        }
        catch (Exception error) when (error is TimeoutException or DllNotFoundException or EntryPointNotFoundException) { Log.Warning($"Phone access: this PC could not be announced in its network ({error.GetType().Name})."); }
    }

    private static unsafe nint Create(PhoneNotice notice)
    {
        var text = notice.Text;
        var keys = text.Select(t => Marshal.StringToHGlobalUni(t.Key)).ToArray();
        var values = text.Select(t => Marshal.StringToHGlobalUni(t.Value)).ToArray();
        try
        {
            fixed (nint* k = keys, v = values)
                return Construct($"{notice.Instance}.{PhoneNotice.Service}.local", $"{Environment.MachineName}.local", 0, 0, (ushort)notice.Port, 0, 0, (uint)text.Count, k, v);
        }
        finally { foreach (var memory in keys.Concat(values)) Marshal.FreeHGlobal(memory); }
    }

    /// <summary>Windows reads the request until it calls back, so it is only freed then. After a timeout it stays.</summary>
    private static async Task<uint> CallAsync(nint instance, bool register)
    {
        var done = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = GCHandle.Alloc(done);
        var (request, status) = Begin(instance, register, handle);
        if (status != Pending)
        {
            handle.Free();
            Marshal.FreeHGlobal(request);
            return status;
        }
        var result = await done.Task.WaitAsync(Patience);
        Marshal.FreeHGlobal(request);
        return result;
    }

    private static unsafe (nint Request, uint Status) Begin(nint instance, bool register, GCHandle handle)
    {
        var request = (Request*)Marshal.AllocHGlobal(sizeof(Request));
        *request = new() { Version = 1, Instance = instance, Callback = &Completed, Context = GCHandle.ToIntPtr(handle) };
        return ((nint)request, register ? DnsServiceRegister(request, 0) : DnsServiceDeRegister(request, 0));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void Completed(uint status, nint context, nint instance)
    {
        if (instance != 0) Free(instance);
        var handle = GCHandle.FromIntPtr(context);
        var done = (TaskCompletionSource<uint>)handle.Target!;
        handle.Free();
        done.TrySetResult(status);
    }

    public void Dispose()
    {
        Announce(null);
        Task work;
        lock (_gate) work = _work;
        // Otherwise phones would list this PC for minutes after Skyreach was closed.
        work.Wait(TimeSpan.FromSeconds(2));
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct Request
    {
        public uint Version, InterfaceIndex;
        public nint Instance;
        public delegate* unmanaged[Stdcall]<uint, nint, nint, void> Callback;
        public nint Context, Credentials;
        public int Unicast;
    }

    [LibraryImport("dnsapi.dll", EntryPoint = "DnsServiceConstructInstance", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial nint Construct(string name, string host, nint ip4, nint ip6, ushort port, ushort priority, ushort weight, uint count, nint* keys, nint* values);
    [LibraryImport("dnsapi.dll", EntryPoint = "DnsServiceFreeInstance")] private static partial void Free(nint instance);
    [LibraryImport("dnsapi.dll")] private static unsafe partial uint DnsServiceRegister(Request* request, nint cancel);
    [LibraryImport("dnsapi.dll")] private static unsafe partial uint DnsServiceDeRegister(Request* request, nint cancel);
}

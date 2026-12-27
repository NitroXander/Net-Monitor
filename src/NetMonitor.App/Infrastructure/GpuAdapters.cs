using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace NetMonitor.App.Infrastructure;

/// <summary>A graphics adapter. <see cref="Id"/> matches the LUID in Windows' GPU performance counters.</summary>
public sealed record GpuAdapter(string Id, string Name, ulong DedicatedMemory, ulong SharedMemory);

internal static partial class GpuAdapters
{
    [GeneratedRegex(@"luid_0x([0-9a-f]+)_0x([0-9a-f]+)(?:_phys_(\d+))?(?:_eng_(\d+))?", RegexOptions.IgnoreCase)]
    private static partial Regex CounterPattern();

    public static bool TryParse(string instance, out string adapter, out string engine)
    {
        adapter = engine = "";
        var match = CounterPattern().Match(instance);
        if (!match.Success)
            return false;
        adapter = Id(Convert.ToUInt32(match.Groups[1].Value, 16), Convert.ToUInt32(match.Groups[2].Value, 16));
        engine = $"{(match.Groups[3].Success ? match.Groups[3].Value : "0")}:{(match.Groups[4].Success ? match.Groups[4].Value : "0")}";
        return true;
    }

    private static string Id(uint high, uint low) => $"{high:x8}_{low:x8}";

    public static List<GpuAdapter> Enumerate()
    {
        var result = new List<GpuAdapter>();
        IDXGIFactory1? factory = null;
        try
        {
            var iid = typeof(IDXGIFactory1).GUID;
            if (CreateDXGIFactory1(ref iid, out factory) == 0 && factory is not null)
            {
                for (uint i = 0; i < 32; i++)
                {
                    if (factory.EnumAdapters1(i, out var adapter) != 0 || adapter is null)
                        break;
                    try
                    {
                        if (adapter.GetDesc1(out var desc) != 0)
                            continue;
                        // Skip Microsoft Basic Render Driver and other software adapters.
                        if ((desc.Flags & 2) != 0)
                            continue;
                        var id = Id(unchecked((uint)desc.LuidHigh), desc.LuidLow);
                        if (result.All(a => a.Id != id))
                            result.Add(new GpuAdapter(id, desc.Description.Trim(), (ulong)desc.DedicatedVideoMemory, (ulong)desc.SharedSystemMemory));
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(adapter);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException or InvalidCastException)
        {
        }
        finally
        {
            if (factory is not null)
                Marshal.ReleaseComObject(factory);
        }
        if (result.Count == 0)
            result.AddRange(FromRegistry());
        return result;
    }

    private static List<GpuAdapter> FromRegistry()
    {
        const string displayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        var result = new List<GpuAdapter>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(displayClass);
            foreach (var name in key?.GetSubKeyNames() ?? [])
            {
                try
                {
                    using var adapter = key!.OpenSubKey(name);
                    if (adapter?.GetValue("DriverDesc") is string desc &&
                        !desc.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase))
                        result.Add(new GpuAdapter("registry_" + name, desc, 0, 0));
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
        }
        return result;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        [PreserveSig] int SetPrivateData();
        [PreserveSig] int SetPrivateDataInterface();
        [PreserveSig] int GetPrivateData();
        [PreserveSig] int GetParent();
        [PreserveSig] int EnumAdapters();
        [PreserveSig] int MakeWindowAssociation();
        [PreserveSig] int GetWindowAssociation();
        [PreserveSig] int CreateSwapChain();
        [PreserveSig] int CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint index, [MarshalAs(UnmanagedType.Interface)] out IDXGIAdapter1? adapter);
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        [PreserveSig] int SetPrivateData();
        [PreserveSig] int SetPrivateDataInterface();
        [PreserveSig] int GetPrivateData();
        [PreserveSig] int GetParent();
        [PreserveSig] int EnumOutputs();
        [PreserveSig] int GetDesc();
        [PreserveSig] int CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out AdapterDesc1 desc);
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDXGIFactory1? factory);
}

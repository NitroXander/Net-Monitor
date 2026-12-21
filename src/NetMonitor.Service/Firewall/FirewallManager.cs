using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NetMonitor.Service.Firewall;

/// <summary>
/// Blocks applications with Windows Firewall rules (inbound and outbound) through the INetFwPolicy2 COM API.
/// Uses source-generated COM interop so it works under NativeAOT and needs no helper processes.
/// </summary>
internal static partial class FirewallManager
{
    private const string RulePrefix = "NetMonitor Block";
    private const int NET_FW_ACTION_BLOCK = 0;
    private const int NET_FW_RULE_DIR_IN = 1;
    private const int NET_FW_RULE_DIR_OUT = 2;
    private const int NET_FW_PROFILE2_ALL = 0x7FFFFFFF;
    private const uint COINIT_MULTITHREADED = 0x0;
    private const uint CLSCTX_INPROC_SERVER = 0x1;

    private static readonly Guid NetFwPolicy2Clsid = new("E2B3C97F-6AE1-41AC-817A-F6F92166D7DD");
    private static readonly Guid NetFwRuleClsid = new("2C5BC43E-3369-4C33-AB0C-BE9469677AF4");
    private static readonly StrategyBasedComWrappers ComWrappers = new();

    private const string CountryPrefix = "NetMonitor Country";
    private const int RangesPerRule = 1000;

    /// <summary>
    /// Public (internet) address space: everything except private, link-local, loopback and multicast ranges.
    /// Blocking these leaves an app able to reach only the local network.
    /// </summary>
    private const string InternetAddresses =
        "1.0.0.0-9.255.255.255,11.0.0.0-126.255.255.255,128.0.0.0-169.253.255.255,169.255.0.0-172.15.255.255," +
        "172.32.0.0-192.167.255.255,192.169.0.0-223.255.255.255,2000::-3fff:ffff:ffff:ffff:ffff:ffff:ffff:ffff";

    public static void SetBlocked(string programPath, bool blocked) =>
        SetMode(programPath, blocked ? Core.AppModes.Block : Core.AppModes.Allow);

    public static void SetMode(string programPath, int mode)
    {
        if (mode != Core.AppModes.Allow && !File.Exists(programPath))
            throw new FileNotFoundException("Application not found", programPath);

        var rules = GetRules();
        var outName = OutRuleName(programPath);
        var inName = InRuleName(programPath);
        RemoveAll(rules, outName);
        RemoveAll(rules, inName);
        switch (mode)
        {
            case Core.AppModes.Block:
                rules.Add(NewRule(outName, programPath, NET_FW_RULE_DIR_OUT));
                rules.Add(NewRule(inName, programPath, NET_FW_RULE_DIR_IN));
                break;
            case Core.AppModes.BlockInbound:
                rules.Add(NewRule(inName, programPath, NET_FW_RULE_DIR_IN));
                break;
            case Core.AppModes.BlockOutbound:
                rules.Add(NewRule(outName, programPath, NET_FW_RULE_DIR_OUT));
                break;
            case Core.AppModes.LocalOnly:
                rules.Add(NewRule(outName, programPath, NET_FW_RULE_DIR_OUT, InternetAddresses));
                rules.Add(NewRule(inName, programPath, NET_FW_RULE_DIR_IN, InternetAddresses));
                break;
        }
    }

    /// <summary>True when any NetMonitor rule for the program exists in Windows Firewall.</summary>
    public static bool HasRules(string programPath)
    {
        var rules = GetRules();
        return Exists(rules, OutRuleName(programPath)) || Exists(rules, InRuleName(programPath));
    }

    /// <summary>
    /// Replaces the block rules for a country (all apps, both directions) with rules covering
    /// <paramref name="ranges"/>, split into several rules because one rule holds a limited number of addresses.
    /// An empty list just removes the rules.
    /// </summary>
    public static void SetCountryRules(string country, IReadOnlyList<string> ranges)
    {
        var rules = GetRules();
        RemoveCountryRules(rules, country);
        for (var i = 0; i * RangesPerRule < ranges.Count; i++)
        {
            var addresses = string.Join(',', ranges.Skip(i * RangesPerRule).Take(RangesPerRule));
            rules.Add(NewRule(CountryRuleName(country, "out", i + 1), null, NET_FW_RULE_DIR_OUT, addresses));
            rules.Add(NewRule(CountryRuleName(country, "in", i + 1), null, NET_FW_RULE_DIR_IN, addresses));
        }
    }

    public static bool HasCountryRules(string country) => Exists(GetRules(), CountryRuleName(country, "out", 1));

    /// <summary>Blocks (or stops blocking) all traffic of every app in both directions. Loopback is not filtered by Windows Firewall.</summary>
    public static void SetBlockAll(bool blocked)
    {
        var rules = GetRules();
        RemoveAll(rules, BlockAllName("out"));
        RemoveAll(rules, BlockAllName("in"));
        if (!blocked)
            return;
        rules.Add(NewRule(BlockAllName("out"), null, NET_FW_RULE_DIR_OUT));
        rules.Add(NewRule(BlockAllName("in"), null, NET_FW_RULE_DIR_IN));
    }

    public static bool HasBlockAll() => Exists(GetRules(), BlockAllName("out"));

    private static string BlockAllName(string direction) => $"NetMonitor Block All ({direction})";

    private static void RemoveCountryRules(INetFwRules rules, string country)
    {
        for (var i = 1; i < 10_000; i++)
        {
            var outName = CountryRuleName(country, "out", i);
            if (!Exists(rules, outName))
                return;
            RemoveAll(rules, outName);
            RemoveAll(rules, CountryRuleName(country, "in", i));
        }
    }

    private static string CountryRuleName(string country, string direction, int part) => $"{CountryPrefix} {country} ({direction}) {part}";

    private static bool Exists(INetFwRules rules, string name)
    {
        try
        {
            rules.Item(name);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or COMException)
        {
            return false;
        }
    }

    private static INetFwRules GetRules()
    {
        CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
        return Create<INetFwPolicy2>(NetFwPolicy2Clsid, typeof(INetFwPolicy2).GUID).get_Rules();
    }

    private static string OutRuleName(string programPath) => $"{RulePrefix} (out) - {programPath}";

    private static string InRuleName(string programPath) => $"{RulePrefix} (in) - {programPath}";

    private static INetFwRule NewRule(string name, string? programPath, int direction, string? remoteAddresses = null)
    {
        var rule = Create<INetFwRule>(NetFwRuleClsid, typeof(INetFwRule).GUID);
        rule.put_Name(name);
        rule.put_Description("Created by NetMonitor");
        if (programPath is not null)
            rule.put_ApplicationName(programPath);
        if (remoteAddresses is not null)
            rule.put_RemoteAddresses(remoteAddresses);
        rule.put_Direction(direction);
        rule.put_Action(NET_FW_ACTION_BLOCK);
        rule.put_Profiles(NET_FW_PROFILE2_ALL);
        rule.put_Grouping("NetMonitor");
        rule.put_Enabled(-1);
        return rule;
    }

    private static void RemoveAll(INetFwRules rules, string name)
    {
        // Remove() deletes one matching rule per call and does not fail when none exists.
        for (var i = 0; i < 16; i++)
        {
            var before = rules.get_Count();
            rules.Remove(name);
            if (rules.get_Count() == before)
                return;
        }
    }

    private static T Create<T>(Guid clsid, Guid iid)
    {
        var hr = CoCreateInstance(clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, iid, out var pointer);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            return (T)ComWrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(pointer);
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(IntPtr reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, out IntPtr instance);
}

// The firewall interfaces derive from IDispatch; the four placeholder methods occupy its vtable slots.
// Only members that are called have real signatures, but every slot up to the last used one must be declared in order.

[GeneratedComInterface]
[Guid("98325047-C671-4174-8D81-DEFCD3F03186")]
internal partial interface INetFwPolicy2
{
    void GetTypeInfoCount();
    void GetTypeInfo();
    void GetIDsOfNames();
    void Invoke();
    void get_CurrentProfileTypes();
    void get_FirewallEnabled();
    void put_FirewallEnabled();
    void get_ExcludedInterfaces();
    void put_ExcludedInterfaces();
    void get_BlockAllInboundTraffic();
    void put_BlockAllInboundTraffic();
    void get_NotificationsDisabled();
    void put_NotificationsDisabled();
    void get_UnicastResponsesToMulticastBroadcastDisabled();
    void put_UnicastResponsesToMulticastBroadcastDisabled();
    INetFwRules get_Rules();
}

[GeneratedComInterface]
[Guid("9C4C6277-5027-441E-AFAE-CA1F542DA009")]
internal partial interface INetFwRules
{
    void GetTypeInfoCount();
    void GetTypeInfo();
    void GetIDsOfNames();
    void Invoke();
    int get_Count();
    void Add(INetFwRule rule);
    void Remove([MarshalAs(UnmanagedType.BStr)] string name);
    INetFwRule Item([MarshalAs(UnmanagedType.BStr)] string name);
}

[GeneratedComInterface]
[Guid("AF230D27-BABA-4E42-ACED-F524F22CFCE2")]
internal partial interface INetFwRule
{
    void GetTypeInfoCount();
    void GetTypeInfo();
    void GetIDsOfNames();
    void Invoke();
    void get_Name();
    void put_Name([MarshalAs(UnmanagedType.BStr)] string value);
    void get_Description();
    void put_Description([MarshalAs(UnmanagedType.BStr)] string value);
    void get_ApplicationName();
    void put_ApplicationName([MarshalAs(UnmanagedType.BStr)] string value);
    void get_ServiceName();
    void put_ServiceName();
    void get_Protocol();
    void put_Protocol();
    void get_LocalPorts();
    void put_LocalPorts();
    void get_RemotePorts();
    void put_RemotePorts();
    void get_LocalAddresses();
    void put_LocalAddresses();
    void get_RemoteAddresses();
    void put_RemoteAddresses([MarshalAs(UnmanagedType.BStr)] string value);
    void get_IcmpTypesAndCodes();
    void put_IcmpTypesAndCodes();
    void get_Direction();
    void put_Direction(int value);
    void get_Interfaces();
    void put_Interfaces();
    void get_InterfaceTypes();
    void put_InterfaceTypes();
    void get_Enabled();
    void put_Enabled(short value);
    void get_Grouping();
    void put_Grouping([MarshalAs(UnmanagedType.BStr)] string value);
    void get_Profiles();
    void put_Profiles(int value);
    void get_EdgeTraversal();
    void put_EdgeTraversal();
    void get_Action();
    void put_Action(int value);
}

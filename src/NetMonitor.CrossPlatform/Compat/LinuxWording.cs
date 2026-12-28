using System.Xml.Linq;

namespace System.Windows;

internal static class LinuxWording
{
    private static readonly (string From, string To)[] Replacements =
    [
        ("Connection attempts stopped by the Windows firewall, including NetMonitor's rules.",
         "Connection attempts stopped by the Linux firewall, including NetMonitor's rules."),
        ("Logging of blocked connections is off. Turning it on enables the Windows \"Filtering Platform Connection\" failure audit, which writes each blocked attempt to the Security event log (it can be busy on some networks). You can turn it off again in Settings > Protect.",
         "Logging of blocked connections is off. Turning it on records connection attempts blocked by the Linux firewall. You can turn it off again in Settings > Protect."),
        ("Turns on the Windows \"Filtering Platform Connection\" failure audit. Each blocked attempt is written to the Security event log, which can be busy on some networks. See the list with Blocked connections on the Firewall Protect tab.",
         "Records each connection attempt blocked by the Linux firewall. See the list with Blocked connections on the Firewall Protect tab."),
        ("Start NetMonitor in the tray when I sign in to Windows", "Start NetMonitor in the tray when I sign in to Linux"),
        ("Same as Windows", "Same as system"),
        ("Light glass is frosted over the Windows 11 acrylic backdrop.", "Light glass is a frosted translucent theme."),
        ("bypasses Windows (and the block lists)", "bypasses the system DNS settings (and the block lists)"),
        ("Windows hosts file, so they don't resolve for any app that uses Windows DNS.",
         "Linux hosts file (/etc/hosts), so they don't resolve for any app that uses system DNS."),
        ("with Windows Firewall rules", "with Linux nftables rules"),
        ("Windows' own files are skipped.", "Linux system files are skipped."),
        ("Windows firewall", "Linux firewall"),
        ("Windows Firewall", "Linux firewall"),
    ];

    private static string Replace(string text)
    {
        foreach (var (from, to) in Replacements)
            if (text.Contains(from, StringComparison.Ordinal)) text = text.Replace(from, to, StringComparison.Ordinal);
        return text;
    }

    public static void Apply(XDocument doc)
    {
        foreach (var e in doc.Descendants())
        {
            foreach (var a in e.Attributes())
            {
                if (a.Name.LocalName is "Text" or "Content" or "ToolTip" or "Header" or "Title")
                {
                    var value = Replace(a.Value);
                    if (value != a.Value) a.Value = value;
                }
            }
            foreach (var t in e.Nodes().OfType<XText>())
            {
                var value = Replace(t.Value);
                if (value != t.Value) t.Value = value;
            }
        }
    }
}

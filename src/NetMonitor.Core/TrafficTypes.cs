namespace NetMonitor.Core;

/// <summary>Names the kind of traffic from a connection's protocol and remote port.</summary>
public static class TrafficTypes
{
    public const string Other = "Other";

    private static readonly Dictionary<int, string> Tcp = new()
    {
        [20] = "FTP", [21] = "FTP", [22] = "Secure Shell (SSH)", [23] = "Telnet",
        [25] = "Mail (SMTP)", [465] = "Mail (SMTP)", [587] = "Mail (SMTP)",
        [53] = "Domain Name System (DNS)", [853] = "DNS over TLS",
        [80] = "Hypertext Transfer Protocol (HTTP)", [8080] = "Hypertext Transfer Protocol (HTTP)",
        [443] = "Secure web (HTTPS)", [8443] = "Secure web (HTTPS)",
        [110] = "Mail (POP3)", [995] = "Mail (POP3)", [143] = "Mail (IMAP)", [993] = "Mail (IMAP)",
        [135] = "Windows RPC", [139] = "Windows file sharing (SMB)", [445] = "Windows file sharing (SMB)",
        [389] = "Directory (LDAP)", [636] = "Directory (LDAP)", [1433] = "SQL Server",
        [3306] = "MySQL", [5432] = "PostgreSQL", [3389] = "Remote Desktop (RDP)",
        [5222] = "Messaging (XMPP)", [5228] = "Google services", [5223] = "Apple push notifications",
        [1935] = "Streaming (RTMP)", [6881] = "BitTorrent", [27017] = "MongoDB", [6379] = "Redis",
        [9418] = "Git", [7680] = "Windows Update delivery",
    };

    private static readonly Dictionary<int, string> Udp = new()
    {
        [53] = "Domain Name System (DNS)", [443] = "QUIC (HTTP/3)", [123] = "Network time (NTP)",
        [67] = "DHCP", [68] = "DHCP", [546] = "DHCPv6", [547] = "DHCPv6",
        [137] = "NetBIOS Name Service", [138] = "NetBIOS datagrams", [1900] = "Microsoft SSDP",
        [5353] = "Multicast DNS (mDNS)", [5355] = "Link-local name resolution (LLMNR)",
        [3478] = "Voice and video (STUN)", [3479] = "Voice and video (STUN)", [19302] = "Voice and video (STUN)",
        [500] = "VPN (IPsec)", [4500] = "VPN (IPsec)", [1194] = "VPN (OpenVPN)", [51820] = "VPN (WireGuard)",
        [3702] = "Device discovery (WS-Discovery)", [161] = "SNMP", [514] = "Syslog", [6881] = "BitTorrent",
        [7680] = "Windows Update delivery",
    };

    public static string Name(string protocol, int port)
    {
        var table = protocol == "TCP" ? Tcp : Udp;
        return table.TryGetValue(port, out var name) ? name : Other;
    }
}

using System.Net;

namespace Flu.SmtpForM365.Security;

/// <summary>
/// Liste der Absender-IPs, die Mails einliefern dürfen. Leere Liste = niemand.
/// </summary>
public sealed class IpAllowList
{
    private readonly IReadOnlyList<IPNetwork> _networks;

    public IpAllowList(IEnumerable<string> entries)
    {
        var list = new List<IPNetwork>();
        // /0 nie übernehmen, auch wenn es von Hand in config.json steht: Das wäre ein offenes Relay.
        foreach (var e in entries)
            if (e is not null && TryParseEntry(e.Trim(), out var net, out _) && net.PrefixLength > 0) list.Add(net);
        _networks = list;
    }

    public int Count => _networks.Count;

    public bool IsAllowed(IPAddress? address)
    {
        if (address is null) return false;
        var normalized = Normalize(address);
        foreach (var net in _networks)
            if (net.BaseAddress.AddressFamily == normalized.AddressFamily && net.Contains(normalized))
                return true;
        return false;
    }

    public static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    public static bool TryParseEntry(string entry, out IPNetwork network, out string error)
    {
        network = default;
        error = "";
        if (string.IsNullOrWhiteSpace(entry))
        {
            error = "Eintrag ist leer.";
            return false;
        }
        if (!entry.Contains('/'))
        {
            if (!IPAddress.TryParse(entry, out var ip))
            {
                error = "keine gültige IP-Adresse.";
                return false;
            }
            ip = Normalize(ip);
            network = new IPNetwork(ip, ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128);
            return true;
        }
        var slash = entry.IndexOf('/');
        if (!IPAddress.TryParse(entry[..slash], out var baseAddress) || !IPNetwork.TryParse(entry, out network))
        {
            error = "kein gültiges Netz. Beispiel: 192.168.10.0/24.";
            return false;
        }
        if (!network.BaseAddress.Equals(baseAddress))
        {
            // 192.168.1.5/24 ist mehrdeutig: gemeint war entweder eine Adresse oder das ganze Netz.
            error = $"Host-Bits sind gesetzt. Gemeint ist vermutlich {network} oder die einzelne Adresse {baseAddress}.";
            network = default;
            return false;
        }
        return true;
    }
}

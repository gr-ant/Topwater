// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Topwater.Cli;

/// <summary>
/// Gives a sandboxed program the public internet and nothing else: a network namespace made by pasta, with nftables
/// rules set inside it before the program starts that refuse every non-public address and every address of this host.
/// </summary>
/// <remarks>
/// pasta's namespace has its own loopback and abstract sockets, and pasta forwards nothing in or out. But a connection to
/// any address goes out through pasta's socket on the host, so without the rules the program would reach this host's
/// other addresses (docker0, VPNs) and the local network. The rules are loaded by <c>nft</c> in the namespace, as its
/// owner; bubblewrap then starts the program in a user namespace of its own, which has no power over the network
/// namespace, so the program can't remove them.
/// </remarks>
internal sealed class PublicNetwork : IDisposable
{
    private readonly string _pasta;
    private readonly string _nft;
    private readonly string _dir;
    private readonly IReadOnlyList<IPAddress> _nameservers;

    private PublicNetwork(string pasta, string nft, string dir, IReadOnlyList<IPAddress> nameservers)
    {
        (this._pasta, this._nft, this._dir, this._nameservers) = (pasta, nft, dir, nameservers);
    }

    /// <summary>
    /// The IPv4 ranges that are never reached: this network, private, shared (CGNAT), loopback, link-local (cloud
    /// metadata), the IETF and benchmarking ranges, multicast and reserved.
    /// </summary>
    internal static readonly string[] BlockedV4 =
        ["0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12", "192.0.0.0/24", "192.168.0.0/16", "198.18.0.0/15", "224.0.0.0/3"];

    /// <summary>
    /// The IPv6 ranges that are never reached: unspecified, loopback, IPv4-mapped (which would reach any IPv4 address),
    /// unique local, link-local, site-local and multicast.
    /// </summary>
    internal static readonly string[] BlockedV6 = ["::/128", "::1/128", "::ffff:0:0/96", "fc00::/7", "fe80::/10", "fec0::/10", "ff00::/8"];

    /// <summary>
    /// Finds pasta and nft and checks that the rules can be loaded in a namespace of pasta's.
    /// </summary>
    /// <exception cref="CliException">A tool is missing or the rules can't be enforced here.</exception>
    public static PublicNetwork Create()
    {
        const string Alternative = "; or see --host-network in topwater mount --help";
        var pasta = HostCommand.FindOnPath("pasta") ?? throw new CliException(
            "--network needs pasta (the passt package), which gives the program a network of its own that reaches the internet " +
            "but not your localhost services or desktop session; install it" + Alternative);
        var nft = HostCommand.FindOnPath("nft") ?? new[] { "/usr/sbin/nft", "/sbin/nft" }.FirstOrDefault(File.Exists) ?? throw new CliException(
            "--network needs nft (the nftables package) to keep the program off this computer's other addresses and your local network; install it" + Alternative);
        var dir = Directory.CreateTempSubdirectory("topwater-net-").FullName;
        // A name server that is one of this host's own addresses (dnsmasq on docker0) is not used: port 53 there is a
        // service on this computer. Without any other, names don't resolve in the sandbox, and the mount says so.
        var own = HostAddresses().Select(h => h.Address).ToHashSet();
        var servers = Nameservers(Read("/etc/resolv.conf"), Read("/run/systemd/resolve/resolv.conf")).Where(n => !own.Contains(n)).ToList();
        var network = new PublicNetwork(pasta, nft, dir, servers)
        {
            Warning = servers.Count > 0 ? null
                : "no DNS server outside this computer was found (in /etc/resolv.conf or systemd-resolved's), so names won't resolve in the sandbox; addresses still work",
        };
        File.WriteAllText(network.ResolvConf, string.Concat(network._nameservers.Select(n => $"nameserver {n}\n")));
        // The rules are enforced, not advisory: if they can't be loaded here, --network is refused.
        var start = new ProcessStartInfo(pasta) { RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in network.Wrap(["/bin/true"]).Skip(1))
        {
            start.ArgumentList.Add(a);
        }

        var probe = Process.Start(start)!;
        var why = probe.StandardError.ReadToEnd();
        probe.WaitForExit();
        if (probe.ExitCode != 0)
        {
            network.Dispose();
            throw new CliException($"--network: the firewall rules could not be loaded in pasta's network namespace ({why.Trim()})" + Alternative);
        }

        return network;
    }

    private static string Read(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>
    /// Gets a line for the user when the sandbox has no name server, or <see langword="null"/>.
    /// </summary>
    public string? Warning { get; private init; }

    /// <summary>
    /// Gets this host's addresses with their on-link prefix lengths, as they are now.
    /// </summary>
    internal static List<(IPAddress Address, int Prefix)> HostAddresses() =>
        [.. NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => (u.Address, u.PrefixLength))];

    /// <summary>
    /// Gets the private resolv.conf the sandbox gets in place of the host's.
    /// </summary>
    public string ResolvConf => Path.Combine(this._dir, "resolv.conf");

    /// <summary>
    /// Picks the name servers the sandbox asks: the host's, or, when the host asks a resolver on its own loopback
    /// (systemd-resolved's 127.0.0.53), the servers that resolver forwards to. Loopback servers are never used.
    /// </summary>
    internal static IReadOnlyList<IPAddress> Nameservers(string resolvConf, string systemdResolvConf)
    {
        static List<IPAddress> Parse(string text) =>
            [.. text.Split('\n').Select(l => l.Trim().Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                .Where(w => w is ["nameserver", _, ..]).Select(w => IPAddress.TryParse(w[1].Split('%')[0], out var a) ? a : null).OfType<IPAddress>()];
        var servers = Parse(resolvConf);
        if (servers.Count == 0 || servers.Any(IPAddress.IsLoopback))
        {
            servers = Parse(systemdResolvConf);
        }

        return [.. servers.Where(a => !IPAddress.IsLoopback(a) && !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any)).Distinct().Take(3)];
    }

    /// <summary>
    /// Builds the nftables rules, in this order: the namespace's own loopback is allowed; every address of this host is
    /// refused; DNS (port 53, UDP and TCP) to the chosen name servers is allowed; then every on-link prefix of this host
    /// (its local networks, IPv6 /64s included, so a rotated temporary address or a neighbour's global address is covered)
    /// and every non-public range is refused.
    /// </summary>
    /// <remarks>
    /// The host's own addresses come before DNS so a name server can never open a port on this computer; the prefixes come
    /// after it so the router on the local network can still answer name lookups, on port 53 only. A prefix shorter than
    /// /8 (IPv4) or /32 (IPv6), as some VPNs set, would cover much of the internet, so its address alone is refused.
    /// </remarks>
    internal static string Rules(IReadOnlyList<IPAddress> nameservers, IEnumerable<(IPAddress Address, int Prefix)> hostAddresses)
    {
        static string Family(IPAddress a) => a.AddressFamily == AddressFamily.InterNetworkV6 ? "ip6" : "ip";
        static string Plain(IPAddress a) => new IPAddress(a.GetAddressBytes()).ToString();   // Without a scope id.
        var hosts = hostAddresses.Select(h => h.Address.IsIPv4MappedToIPv6 ? (h.Address.MapToIPv4(), Math.Max(0, h.Prefix - 96)) : h).ToList();
        var sb = new StringBuilder("table inet topwater {\n  chain out {\n    type filter hook output priority 0; policy accept;\n    oifname \"lo\" accept\n");
        // Separate rules, since an address inside a range would make one anonymous interval set conflict.
        foreach (var (family, address) in hosts.Select(h => (Family(h.Item1), Plain(h.Item1))).Distinct())
        {
            sb.Append($"    {family} daddr {address} reject\n");
        }

        foreach (var n in nameservers)
        {
            sb.Append($"    {Family(n)} daddr {Plain(n)} udp dport 53 accept\n    {Family(n)} daddr {Plain(n)} tcp dport 53 accept\n");
        }

        foreach (var net in hosts.Select(h => Network(h.Item1, h.Item2)).OfType<string>().Distinct())
        {
            sb.Append($"    {net} reject\n");
        }

        sb.Append($"    ip daddr {{ {string.Join(", ", BlockedV4)} }} reject\n");
        sb.Append($"    ip6 daddr {{ {string.Join(", ", BlockedV6)} }} reject\n  }}\n}}\n");
        return sb.ToString();
    }

    /// <summary>
    /// Gets the <c>ip daddr NET/LEN</c> match for an address's on-link prefix, or <see langword="null"/> when the prefix is
    /// too short to refuse whole (or covers the address alone, which the exact rule already refuses).
    /// </summary>
    private static string? Network(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        int bits = bytes.Length * 8;
        if (prefix >= bits || prefix < (bits == 32 ? 8 : 32))
        {
            return null;
        }

        for (int i = 0; i < bytes.Length; i++)
        {
            int keep = Math.Clamp(prefix - i * 8, 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - keep));
        }

        return $"{(bits == 32 ? "ip" : "ip6")} daddr {new IPAddress(bytes)}/{prefix}";
    }

    /// <summary>
    /// Gets pasta's options: nothing forwarded in either direction, the host's loopback not mapped to the gateway, and
    /// the chosen name servers announced.
    /// </summary>
    private List<string> PastaOptions()
    {
        List<string> o = ["--config-net", "--quiet", "--no-map-gw", "-t", "none", "-u", "none", "-T", "none", "-U", "none"];
        foreach (var n in this._nameservers)
        {
            o.AddRange(["-D", n.ToString()]);
        }

        if (this._nameservers.Count == 0)
        {
            o.AddRange(["-D", "none"]);
        }

        return o;
    }

    /// <summary>
    /// Writes the rules for this host's current addresses and returns the command that loads them in the namespace, then
    /// runs <paramref name="command"/>.
    /// </summary>
    private List<string> LoadRules(IReadOnlyList<string> command)
    {
        var rules = Path.Combine(this._dir, "rules.nft");
        File.WriteAllText(rules, Rules(this._nameservers, HostAddresses()));
        return ["/bin/sh", "-c", "\"$0\" -f \"$1\" || exit 125; shift; exec \"$@\"", this._nft, rules, .. command];
    }

    /// <summary>
    /// Wraps a bubblewrap command line (which must share the network, <c>--share-net</c>) to run in the public network.
    /// </summary>
    public IReadOnlyList<string> Wrap(IReadOnlyList<string> bwrap) => [this._pasta, .. this.PastaOptions(), "--", .. this.LoadRules(bwrap)];

    /// <summary>
    /// Removes the folder with the rules and the resolv.conf.
    /// </summary>
    public void Dispose()
    {
        try
        {
            Directory.Delete(this._dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

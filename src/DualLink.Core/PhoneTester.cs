namespace DualLink.Core;

public sealed record PhoneTestResult(bool Ok, IReadOnlyList<string> Steps, PhoneInfo? Info, string? PublicIp);

/// <summary>
/// Checks a manually typed phone step by step (route, info port, SOCKS + pairing key, internet through the
/// phone) so the user sees exactly which part is wrong. Used by Settings > Pair manually.
/// </summary>
public static class PhoneTester
{
    public static async Task<PhoneTestResult> RunAsync(string host, int socksPort, int httpPort, string? key,
        string? phoneAdapterId, IReadOnlyList<AdapterInfo>? adapters = null, CancellationToken ct = default)
    {
        adapters ??= Adapters.List();
        var steps = new List<string>();
        host = host.Trim();
        if (host.Length == 0) return new PhoneTestResult(false, ["Type the phone's address first."], null, null);

        var via = Adapters.PickPhone(adapters, phoneAdapterId, host);
        steps.Add(via != null
            ? $"Route: through {via.Name} ({via.Address}, network {via.Network})"
            : "Route: no adapter of this PC is on the phone's network; leaving it to Windows routing");
        var note = Adapters.PhoneRouteNote(adapters, host, phoneAdapterId);
        if (note != null) steps.Add("Warning: " + note);

        var info = await PhoneDiscovery.ProbeAsync(host, httpPort, ct, via).ConfigureAwait(false);
        steps.Add(info != null
            ? $"Info port {httpPort}: ProxyApp answered (SOCKS {info.SocksPort}, pairing {(info.Auth ? "required" : "off")})"
            : $"Info port {httpPort}: no ProxyApp answer (not fatal if only SOCKS is reachable)");
        if (info != null && info.SocksPort != socksPort)
            steps.Add($"Note: the phone says its SOCKS port is {info.SocksPort}, not {socksPort}");
        if (info is { Auth: true } && string.IsNullOrWhiteSpace(key))
            steps.Add("Problem: \"Only paired devices\" is on in ProxyApp, so type its Password as the pairing key");

        var link = new PhoneLink("Phone")
        {
            Endpoint = new PhoneEndpoint(host, socksPort, string.IsNullOrWhiteSpace(key) ? null : key.Trim()),
            Via = via,
        };
        if (!await link.ProbeAsync(ct).ConfigureAwait(false))
        {
            steps.Add($"SOCKS port {socksPort}: cannot connect. Is the server started, and is this PC on the phone's hotspot or USB tether?");
            return new PhoneTestResult(false, steps, info, null);
        }
        steps.Add($"SOCKS port {socksPort}: connected");

        var test = await LinkTester.TestAsync(link, ct).ConfigureAwait(false);
        if (test.PublicIp == null)
        {
            steps.Add($"Internet through the phone: FAILED - {test.Error}");
            return new PhoneTestResult(false, steps, info, null);
        }
        steps.Add($"Internet through the phone: OK, public IP {test.PublicIp} ({test.Elapsed.TotalMilliseconds:0} ms)");
        return new PhoneTestResult(true, steps, info, test.PublicIp);
    }
}

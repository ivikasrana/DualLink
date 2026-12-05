namespace DualLink.Core;

/// <summary>
/// Proxy variables for command-line tools (curl, git, wget, pip, npm, Python, Go, Rust...). Most honour
/// HTTP(S)_PROXY / ALL_PROXY. Apps that spread a download over several connections (download managers,
/// aria2c -x, parallel chunked downloaders) get the most out of the balancer.
/// </summary>
public static class ProxyEnvironment
{
    public static string Url(int port) => $"http://127.0.0.1:{port}";

    public static IReadOnlyList<KeyValuePair<string, string>> Variables(int port)
    {
        var url = Url(port);
        return
        [
            new("HTTP_PROXY", url),
            new("HTTPS_PROXY", url),
            new("ALL_PROXY", url),
            new("NO_PROXY", "localhost,127.0.0.1,::1"),
        ];
    }

    public static string PowerShell(int port) =>
        string.Join(Environment.NewLine, Variables(port).Select(v => $"$env:{v.Key}='{v.Value}'"));

    public static string Cmd(int port) =>
        string.Join(Environment.NewLine, Variables(port).Select(v => $"set {v.Key}={v.Value}"));

    /// <summary>Git Bash / WSL / MSYS: Unix tools read the lower-case names.</summary>
    public static string Bash(int port) =>
        string.Join(Environment.NewLine, Variables(port).SelectMany(v => new[]
        {
            $"export {v.Key}='{v.Value}'",
            $"export {v.Key.ToLowerInvariant()}='{v.Value}'",
        }));
}

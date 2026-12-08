using System.Net.Http;

namespace JsonInsight.Vault;

/// <summary>
/// The connection pools every <see cref="VaultClient"/> shares: one that verifies certificates and
/// one that does not.
///
/// <para>
/// Shared rather than one per client, because a fresh handler is a fresh DNS lookup, TCP connect and
/// TLS handshake for every read — four tiers, a Test press, a preflight and its push each paid for
/// their own. A <see cref="SocketsHttpHandler"/> pools per origin, so one handler serves every Vault
/// address, and two tiers on the same host ride one connection.
/// </para>
///
/// <para>
/// Nothing that identifies a caller lives here. The token and namespace are headers on each
/// client's own <see cref="HttpClient"/>, so sharing a pool shares no credentials. The handlers are
/// never disposed: they live as long as the process, which is what a pool is for.
/// </para>
/// </summary>
internal static class VaultHttpHandlers
{
    private static readonly SocketsHttpHandler Verifying = Create(allowInsecureTls: false);

    private static readonly SocketsHttpHandler Insecure = Create(allowInsecureTls: true);

    /// <summary>The pool for a connection, chosen by whether it opted out of certificate checks.</summary>
    public static HttpMessageHandler For(bool allowInsecureTls) => allowInsecureTls ? Insecure : Verifying;

    private static SocketsHttpHandler Create(bool allowInsecureTls)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = VaultClient.ConnectTimeout,

            // Renewed now and then so a DNS change is not ignored for the life of the process.
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),

            // Under the 75 s keep-alive a typical reverse proxy in front of Vault uses, so an idle
            // connection is dropped here before the far end drops it under a request.
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),

            // Never followed. On a 301/302 HttpClient re-sends a POST as a GET, so a push to an
            // http:// address that redirects to https:// silently became a read of the secret,
            // which then looked like a write that "did not report a version". VaultClient turns
            // any 3xx into a message naming the address to configure instead.
            AllowAutoRedirect = false,
        };

        if (allowInsecureTls)
        {
            // Opt-in per connection, for an internal Vault behind a self-signed certificate.
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        }

        return handler;
    }
}

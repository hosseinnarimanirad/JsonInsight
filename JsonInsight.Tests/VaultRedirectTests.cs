using System.Net;
using System.Net.Sockets;
using System.Text;
using JsonInsight.Vault;

namespace JsonInsight.Tests;

/// <summary>
/// A Vault address that redirects (typically http:// → https://) must not be followed. HttpClient
/// re-sends a POST as a GET on a 301, so a followed push became a read of the secret and was
/// reported as "accepted the write but did not report a version" while nothing was written.
/// Loopback only: a one-shot listener answers 301 and records what it was sent.
/// </summary>
public sealed class VaultRedirectTests
{
    [Fact]
    public async Task A_push_to_a_redirecting_address_is_refused_and_not_resent_as_a_read()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var requests = new List<string>();

        var server = Task.Run(async () =>
        {
            // Answer every connection with a 301 until the test stops listening.
            while (true)
            {
                TcpClient socket;
                try { socket = await listener.AcceptTcpClientAsync(); }
                catch { return; }

                using (socket)
                {
                    var stream = socket.GetStream();
                    var buffer = new byte[16384];
                    var read = await stream.ReadAsync(buffer);
                    var text = Encoding.ASCII.GetString(buffer, 0, read);
                    lock (requests) { requests.Add(text.Split("\r\n")[0]); }

                    var answer = "HTTP/1.1 301 Moved Permanently\r\n" +
                                 $"Location: https://vault.example.invalid:8200{text.Split(' ')[1]}\r\n" +
                                 "Content-Length: 0\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(answer));
                }
            }
        });

        using var client = new VaultClient(new VaultConnection
        {
            Address = $"http://127.0.0.1:{port}",
            Token = "test-token",
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.WriteAsync("kv/app/stage", """{"A":1}""", 7));

        listener.Stop();
        await server;

        Assert.Contains("redirects to https://vault.example.invalid:8200", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was read or written", ex.Message, StringComparison.Ordinal);
        Assert.Equal(["POST /v1/kv/data/app/stage HTTP/1.1"], requests);
    }
}
